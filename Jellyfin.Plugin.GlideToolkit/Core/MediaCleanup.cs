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
    private readonly string? _current;
    private readonly string? _savedDigest;
    public CleanupItem Item { get; }

    private MediaCleanup(string id, string kind, string title, DateTime date, string[] files, string? digest = null, RotationJob? current = null)
    {
        _files = files;
        _digest = digest;
        _current = current?.Path;
        _savedDigest = current?.SavedDigest;
        var info = files.Select(path => new FileInfo(path)).ToArray();
        var stamp = id + (current is null ? "" : current.SavedDigest + RotationFiles.Version(current.Path)) + string.Concat(info.Select(f => $"\0{f.FullName}\0{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
        Item = new(id, kind, title, info.Length, info.Sum(f => f.Length),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))), date);
    }

    // Follow verified publications backwards, so multiple rotations of the
    // same file remain cleanable. Path reuse or a break in the chain stops it.
    public static Dictionary<Guid, RotationJob> Lineage(IEnumerable<RotationJob> completed)
    {
        var result = new Dictionary<Guid, RotationJob>();
        foreach (var group in completed.GroupBy(j => j.Path, StringComparer.Ordinal))
        {
            RotationJob? latest = null;
            string? expected = null;
            foreach (var job in group.OrderByDescending(j => j.CompletedAt ?? j.UpdatedAt))
            {
                if (job.SavedDigest?.Length != 64 || job.OriginalDigest?.Length != 64 ||
                    (latest is not null && job.SavedDigest != expected)) break;
                latest ??= job;
                result[job.Id] = latest;
                expected = job.OriginalDigest;
            }
        }
        return result;
    }

    public static MediaCleanup? Rotation(RotationJob job, RotationJob? latest)
    {
        if (job.State != "completed" || job.OriginalCopiesRemoved || latest is null) return null;
        return RotationSnapshot(job, latest);
    }

    internal static MediaCleanup? RotationSnapshot(RotationJob job, RotationJob latest)
    {
        if (latest.Path != job.Path ||
            latest.SavedDigest?.Length != 64 || !File.Exists(job.BackupFile) || !File.Exists(job.Path)) return null;
        RotationProcessor.ValidateRecoveryPaths(job);
        if (latest.SavedVersion is not null && RotationFiles.Version(job.Path) != latest.SavedVersion) return null;
        var files = job.PublicationMode == PublicationMode.Exchange && File.Exists(job.StageFile)
            ? new[] { job.StageFile, job.BackupFile } : [job.BackupFile];
        return new("rotation-" + job.Id.ToString("N"), "rotation", Path.GetFileName(job.Path),
            job.CompletedAt ?? job.UpdatedAt, files, job.OriginalDigest, latest);
    }

    public static bool Terminal(FileActionBatch batch) =>
        batch.State is "completed" or "finished" or "cancelled" && batch.RestoredBy is null;

    public static string TrashId(FileActionBatch batch, FileActionEntry entry) =>
        $"trash-{batch.Id:N}-{Path.GetFileName(Path.GetDirectoryName(entry.Files[0].Target))}";

    public static MediaCleanup? Trash(FileActionBatch batch, FileActionEntry entry)
    {
        if (entry.RestoreOwner.HasValue || !Terminal(batch) || batch.Request.Operation != "trash" || entry.State != "completed" ||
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

    // Reserve only verified entries, then write the large file-action journal
    // twice per group instead of twice per video. Each group has disjoint
    // per-entry directories; only the small status updates share a lock.
    internal static CleanupOutcome PurgeTrashGroup(FileActionBatch batch, CleanupRequest[] requests,
        Func<FileActionEntry, MediaCleanup?> resolve, Action save, object sync, CancellationToken token)
    {
        var entries = batch.Entries.Where(e => e.Files.Count > 0).ToDictionary(e => TrashId(batch, e));
        var ready = new List<(FileActionEntry Entry, MediaCleanup Target)>();
        string? failure = null;
        int removed = 0;
        long bytes = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token };
        void Failed(Exception error)
        {
            lock (sync) failure ??= error switch {
                RotationException re => re.Code, UnauthorizedAccessException => "write_denied", _ => "file_unavailable" };
        }
        Parallel.ForEach(requests, options, request =>
        {
            try
            {
                if (!entries.TryGetValue(request.Id, out var entry) || resolve(entry) is not { } target ||
                    target.Item.Id != request.Id || target.Item.Version != request.Version)
                    throw new RotationException("file_changed");
                lock (sync)
                {
                    if (entry.RestoreOwner.HasValue || entry.Purged || !Terminal(batch)) throw new RotationException("file_changed");
                    ready.Add((entry, target));
                }
            }
            catch (Exception e) when (e is RotationException or IOException or UnauthorizedAccessException) { Failed(e); }
        });
        token.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (ready.RemoveAll(x => x.Entry.RestoreOwner.HasValue || x.Entry.Purged || !Terminal(batch)) != 0)
                failure ??= "file_changed";
            if (ready.Count == 0) return new(0, 0, failure);
            foreach (var pair in ready) pair.Entry.PurgeStarted = true;
            save(); // A crash after this point must block restoration of partial bundles.
        }
        // Finish this bounded commit even if the service receives a stop request.
        Parallel.ForEach(ready, new ParallelOptions { MaxDegreeOfParallelism = 3 }, pair =>
        {
            try
            {
                pair.Target.Purge(resolve(pair.Entry), () => { });
                lock (sync)
                {
                    pair.Entry.Purged = true;
                    removed++;
                    bytes += pair.Target.Item.Bytes;
                }
            }
            catch (Exception e) when (e is RotationException or IOException or UnauthorizedAccessException) { Failed(e); }
        });
        lock (sync) save();
        return new(removed, bytes, failure);
    }

    public async Task Verify(CleanupRequest request, CancellationToken token)
    {
        if (Item.Id != request.Id || Item.Version != request.Version) throw new RotationException("file_changed");
        if (_current is null || _digest is null) return;
        // Limit simultaneous media reads even when an exchange kept two copies.
        await Parallel.ForEachAsync(_files.Prepend(_current),
            new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
            async (file, ct) =>
            {
                var expected = file == _current ? _savedDigest : _digest;
                if (await RotationFiles.DigestFile(file, ct).ConfigureAwait(false) != expected)
                    throw new RotationException(file == _current ? "file_changed" : "backup_invalid");
            }).ConfigureAwait(false);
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
