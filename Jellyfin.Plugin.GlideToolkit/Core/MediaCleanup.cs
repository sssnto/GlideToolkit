using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.GlideToolkit.Core;

// Only this projection crosses the API boundary. Paths always come from a local journal.
public sealed record CleanupItem(string Id, string Kind, string Title, int FileCount, long Bytes, string Version, DateTime CreatedAt);
public sealed record CleanupRequest(string Id, string Version);

internal sealed class MediaCleanup
{
    private readonly string[] _files;
    private readonly string? _digest;
    public CleanupItem Item { get; }

    private MediaCleanup(string id, string kind, string title, DateTime date, string[] files, string? digest = null)
    {
        _files = files;
        _digest = digest;
        var info = files.Select(path => new FileInfo(path)).ToArray();
        var stamp = id + string.Concat(info.Select(f => $"\0{f.FullName}\0{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
        Item = new(id, kind, title, info.Length, info.Sum(f => f.Length),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))), date);
    }

    public static MediaCleanup? Rotation(RotationJob job, bool knownRelocation)
    {
        if (job.State != "completed" || !File.Exists(job.BackupFile)
            || (!File.Exists(job.Path) && !knownRelocation)) return null;
        RotationProcessor.ValidateRecoveryPaths(job);
        var files = job.PublicationMode == PublicationMode.Exchange && File.Exists(job.StageFile)
            ? new[] { job.StageFile, job.BackupFile } : [job.BackupFile];
        return new("rotation-" + job.Id.ToString("N"), "rotation", Path.GetFileName(job.Path),
            job.CompletedAt ?? job.UpdatedAt, files, job.OriginalDigest);
    }

    public static bool Terminal(FileActionBatch batch) =>
        batch.State is "completed" or "finished" or "cancelled" && batch.RestoredBy is null;

    public static string TrashId(FileActionBatch batch, FileActionEntry entry) =>
        $"trash-{batch.Id:N}-{Path.GetFileName(Path.GetDirectoryName(entry.Files[0].Target))}";

    public static MediaCleanup? Trash(FileActionBatch batch, FileActionEntry entry)
    {
        if (!Terminal(batch) || batch.Request.Operation != "trash" || entry.State != "completed" ||
            entry.Purged || entry.Files.Count == 0 || !batch.Entries.Contains(entry)) return null;
        var video = entry.Files[0];
        var group = Path.GetFileName(Path.GetDirectoryName(video.Target));
        if (!ManagedMediaFiles.IsVideo(video.Source) || !Guid.TryParseExact(group, "N", out _)) throw new RotationException("outside_library");
        var parent = Path.GetDirectoryName(video.Source)!;
        ManagedMediaFiles.Validate(entry.Root, parent, directory: true);
        var directory = Path.Combine(parent, ".glide-trash", batch.Id.ToString("N"), group);
        var files = new List<string>();
        foreach (var pair in entry.Files)
        {
            if (Path.GetDirectoryName(pair.Source) != parent || pair.State is not ("moved" or "moving")
                || pair.Target != Path.Combine(directory, Path.GetFileName(pair.Source)))
                throw new RotationException("outside_library");
            if (entry.PurgeStarted && !File.Exists(pair.Target)) continue;
            ManagedMediaFiles.Validate(entry.Root, pair.Target, recycle: true);
            if (ManagedMediaFiles.Version(pair.Target) != pair.Version) throw new RotationException("file_changed");
            files.Add(pair.Target);
        }
        // Remove the primary video last. Interrupted groups can be scanned again.
        files.Reverse();
        return files.Count == 0 ? null : new(TrashId(batch, entry), "trash", Path.GetFileName(video.Source),
            batch.UpdatedAt, files.ToArray());
    }

    public async Task Verify(CleanupRequest request, CancellationToken token)
    {
        if (Item.Id != request.Id || Item.Version != request.Version) throw new RotationException("file_changed");
        if (_digest is not null)
            foreach (var file in _files)
                if (await RotationFiles.DigestFile(file, token).ConfigureAwait(false) != _digest)
                    throw new RotationException("backup_invalid");
    }

    // Caller re-resolves the journal and roots under the mutation lock immediately before commit.
    public void Purge(MediaCleanup? current, Action markIrreversible)
    {
        if (current?.Item.Version != Item.Version || current.Item.Id != Item.Id) throw new RotationException("file_changed");
        markIrreversible();
        foreach (var file in _files)
        {
            RotationFiles.CheckLink(Path.GetDirectoryName(file)!);
            RotationFiles.CheckLink(file);
            File.Delete(file);
        }
        // Empty directories only. Never recursively delete anything in a media library.
        var directory = Path.GetDirectoryName(_files[0])!;
        TryRemoveEmpty(directory);
        if (Item.Kind == "trash") TryRemoveEmpty(Path.GetDirectoryName(directory)!);
    }

    private static void TryRemoveEmpty(string directory)
    {
        try { Directory.Delete(directory, recursive: false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
