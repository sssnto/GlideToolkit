using System.Security.Cryptography;

namespace Jellyfin.Plugin.GlideToolkit.Core;

// Jellyfin stores both uploaded and auto-generated primary images as poster.jpg.
// A name alone cannot establish ownership. Keep the original file intact and
// only retire a Glide file whose name still matches its exact contents.
internal sealed record FolderCoverImage(string Path, string Hash)
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private const string Prefix = "glide-cover-";
    private static string Name(Guid job, string hash) => $"{Prefix}{job:N}-{hash}.jpg";

    internal bool IsCurrent(Guid job) => System.IO.Path.GetFileName(Path) == Name(job, Hash);
    internal bool Owned
    {
        get
        {
            var name = System.IO.Path.GetFileName(Path);
            return name.StartsWith(Prefix, StringComparison.Ordinal) && name.Length > Prefix.Length + 32 &&
                Guid.TryParseExact(name.AsSpan(Prefix.Length, 32), "N", out var id) && IsCurrent(id);
        }
    }

    internal static FolderCoverImage? Read(string directory, string? path)
    {
        if (string.IsNullOrEmpty(path) || !System.IO.Path.IsPathFullyQualified(path) ||
            System.IO.Path.GetDirectoryName(path) != directory || !File.Exists(path)) return null;
        RotationFiles.CheckLink(directory);
        RotationFiles.CheckLink(path);
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > MaxBytes) return null;
        return new(path, Convert.ToHexStringLower(SHA256.HashData(stream)));
    }

    internal static bool MayReplace(FolderCoverImage? original, bool confirmed, IEnumerable<string?> childImages)
        => original is null || original.Owned || confirmed || childImages.Any(hash => hash == original.Hash);

    internal static async Task<FolderCoverImage> Stage(string directory, Guid job, string preview, CancellationToken token)
    {
        RotationFiles.CheckLink(preview);
        if (new FileInfo(preview).Length is < 4 or > MaxBytes) throw new RotationException("preview_invalid");
        var data = await File.ReadAllBytesAsync(preview, token).ConfigureAwait(false);
        if (data.Length < 4 || data[0] != 0xff || data[1] != 0xd8 || data[^2] != 0xff || data[^1] != 0xd9)
            throw new RotationException("preview_invalid");
        Directory.CreateDirectory(directory);
        RotationFiles.CheckLink(directory);
        var hash = Convert.ToHexStringLower(SHA256.HashData(data));
        var path = System.IO.Path.Combine(directory, Name(job, hash));
        var image = new FolderCoverImage(path, hash);
        if (Read(directory, path) == image) return image;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await output.WriteAsync(data, token).ConfigureAwait(false);
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: false);
            Durability.SyncDirectory(directory);
            return image;
        }
        finally { File.Delete(temporary); }
    }

    internal void Retire(string directory)
    {
        if (Read(directory, Path) != this) return;
        if (Owned) File.Delete(Path);
        else
        {
            // Jellyfin's metadata refresh rediscovers poster.jpg, even after
            // the repository points to the new Primary. Preserve the original
            // under a non-image extension only after the database commit.
            File.Move(Path, Path + ".glide-original-" + Guid.NewGuid().ToString("N") + ".bak", overwrite: false);
        }
        Durability.SyncDirectory(directory);
    }
}
