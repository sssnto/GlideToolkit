using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Jellyfin.Plugin.GlideToolkit.Core;

namespace Jellyfin.Plugin.GlideToolkit;

[ApiController, Authorize, Route("GlideToolkit/Cleanup")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CleanupController(RotationLibrary library, FileManagementJobs jobs) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [HttpGet]
    public Task<IActionResult> Preview(CancellationToken token) =>
        Guard(() => Task.FromResult(jobs.PreviewCleanup(library, token)));

    [HttpPost, RequestSizeLimit(2048)]
    public Task<IActionResult> Purge([FromBody] CleanupRequest request, CancellationToken token) =>
        Guard(async () => await jobs.Purge(request, token).ConfigureAwait(false));

    private async Task<IActionResult> Guard(Func<Task<object>> operation)
    {
        try
        {
            library.RequireAdministrator(User);
            if (!OperatingSystem.IsLinux()) throw new RotationException("platform_unsupported");
            return new JsonResult(await operation().ConfigureAwait(false), Json);
        }
        catch (RotationException e) { return Failure(e.Code, e.Code == "permission_denied" ? 403 : 409); }
        catch (UnauthorizedAccessException) { return Failure("write_denied", 403); }
        catch (IOException) { return Failure("file_unavailable", 409); }
    }

    private static JsonResult Failure(string code, int status) =>
        new(new { errorCode = code }, Json) { StatusCode = status };
}

public sealed partial class FileManagementJobs
{
    private (FileActionBatch[] Batches, Dictionary<string, DateTime> Moved) CleanupSnapshot()
    {
        if (!Ready || !rotations.Ready) throw new RotationException("server_preparing");
        lock (_sync)
        {
            var batches = _batches.Where(MediaCleanup.Terminal).ToArray();
            var moved = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (var batch in batches.Where(b => b.Request.Operation is "trash" or "move"))
                foreach (var e in batch.Entries.Where(e => e.State == "completed" && e.Files.Count > 0))
                    if (!moved.TryGetValue(e.Files[0].Source, out var time) || time < batch.UpdatedAt)
                        moved[e.Files[0].Source] = batch.UpdatedAt;
            return (batches, moved);
        }
    }

    private MediaCleanup? TrashTarget(FileActionBatch batch, FileActionEntry entry)
    {
        if (entry.Purged || entry.Files.Count == 0 || library.Root(entry.Files[0].Source) != entry.Root) return null;
        return MediaCleanup.Trash(batch, entry);
    }

    internal object PreviewCleanup(RotationLibrary rotationLibrary, CancellationToken token)
    {
        var (batches, moved) = CleanupSnapshot();
        var items = new List<CleanupItem>();
        var skipped = 0;
        void Inspect(Func<MediaCleanup?> resolve)
        {
            token.ThrowIfCancellationRequested();
            try { if (resolve() is { } candidate) items.Add(candidate.Item); }
            catch (Exception e) when (e is RotationException or IOException or UnauthorizedAccessException) { skipped++; }
        }
        foreach (var job in rotations.CleanupJobs())
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(job.BackupFile)) continue;
            Inspect(() =>
            {
                rotationLibrary.ValidateRecovery(job);
                return MediaCleanup.Rotation(job, moved.GetValueOrDefault(job.Path) >= (job.CompletedAt ?? job.UpdatedAt));
            });
        }
        foreach (var batch in batches.Where(b => b.Request.Operation == "trash"))
            foreach (var entry in batch.Entries.Where(e => e.State == "completed"))
                Inspect(() => TrashTarget(batch, entry));
        return new { items, skipped };
    }

    internal async Task<CleanupItem> Purge(CleanupRequest request, CancellationToken token)
    {
        if (request.Id is null || request.Version?.Length != 64) throw new RotationException("invalid_request");
        var parts = request.Id.Split('-');
        if (parts.Length < 2 || !Guid.TryParseExact(parts[1], "N", out var id)) throw new RotationException("invalid_request");
        if (!await gate.Semaphore.WaitAsync(0, token).ConfigureAwait(false)) throw new RotationException("file_busy");
        try
        {
            if (!Ready || !rotations.Ready) throw new RotationException("server_preparing");
            if (parts[0] == "rotation" && parts.Length == 2)
                return await rotations.PurgeRotation(id, request, j => CleanupSnapshot().Moved.GetValueOrDefault(j.Path) >= (j.CompletedAt ?? j.UpdatedAt), token).ConfigureAwait(false);
            if (parts[0] != "trash" || parts.Length != 3) throw new RotationException("invalid_request");
            FileActionBatch batch;
            lock (_sync) batch = _batches.FirstOrDefault(b => b.Id == id && b.Request.Operation == "trash")
                ?? throw new RotationException("job_missing");
            var entry = batch.Entries.FirstOrDefault(e => e.Files.Count > 0 && MediaCleanup.TrashId(batch, e) == request.Id)
                ?? throw new RotationException("file_changed");
            var target = TrashTarget(batch, entry) ?? throw new RotationException("file_changed");
            await target.Verify(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                target.Purge(TrashTarget(batch, entry), () =>
                {
                    // Persist before the first unlink. A partial group must never be offered for restore.
                    entry.PurgeStarted = true;
                    store.Save(batch);
                });
                entry.Purged = true;
                store.Save(batch);
            }
            return target.Item;
        }
        finally { gate.Semaphore.Release(); }
    }
}
