using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.GlideToolkit.Core;

namespace Jellyfin.Plugin.GlideToolkit;

[ApiController, Authorize, Route("GlideToolkit/Cleanup")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CleanupController(RotationLibrary library, FileManagementJobs jobs, CleanupQueue queue) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [HttpGet]
    public Task<IActionResult> Preview(CancellationToken token, [FromQuery] string? after = null, [FromQuery] int? limit = null) =>
        Guard(() => Task.FromResult(jobs.PreviewCleanup(library, token, after, limit)));

    [HttpPost, RequestSizeLimit(2048)]
    public Task<IActionResult> Purge([FromBody] CleanupRequest request, CancellationToken token) =>
        Guard(async () => await jobs.Purge(request, token).ConfigureAwait(false));

    [HttpPost("Jobs"), RequestSizeLimit(2 * 1024 * 1024)]
    public Task<IActionResult> Submit([FromBody] CleanupBatchRequest request) =>
        Guard(() => Task.FromResult<object>(queue.Submit(RotationLibrary.UserId(User), request)), 202);

    [HttpGet("Jobs")]
    public Task<IActionResult> Recent() =>
        Guard(() => Task.FromResult<object>(queue.Recent(RotationLibrary.UserId(User))));

    [HttpGet("Jobs/{id:guid}")]
    public Task<IActionResult> Status(Guid id) =>
        Guard(() => Task.FromResult<object>(queue.Get(RotationLibrary.UserId(User), id)));

    [HttpPost("Jobs/{id:guid}/Stop")]
    public Task<IActionResult> Stop(Guid id) =>
        Guard(() => Task.FromResult<object>(queue.Stop(RotationLibrary.UserId(User), id)));

    private async Task<IActionResult> Guard(Func<Task<object>> operation, int status = 200)
    {
        try
        {
            library.RequireAdministrator(User);
            if (!OperatingSystem.IsLinux()) throw new RotationException("platform_unsupported");
            return new JsonResult(await operation().ConfigureAwait(false), Json) { StatusCode = status };
        }
        catch (RotationException e) { return Failure(e.Code, e.Code == "permission_denied" ? 403 : 409); }
        catch (UnauthorizedAccessException) { return Failure("write_denied", 403); }
        catch (IOException) { return Failure("file_unavailable", 409); }
    }

    private static JsonResult Failure(string code, int status) =>
        new(new { errorCode = code }, Json) { StatusCode = status };
}

internal sealed class CleanupDispatcher(CleanupQueue queue, FileManagementJobs files, RotationJobs rotations,
    RotationLibrary library, ILogger<CleanupDispatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            queue.Load();
            while (!token.IsCancellationRequested)
            {
                if (!files.Ready || !rotations.Ready ||
                    !await queue.RunNext((user, group, ct) => files.PurgeGroup(library, user, group, ct), token).ConfigureAwait(false))
                    await Task.Delay(400, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            queue.Disable();
            log.LogError("Glide cleanup journal unavailable, background deletion suspended");
        }
    }
}

public sealed partial class FileManagementJobs
{
    internal async Task<CleanupOutcome> PurgeGroup(RotationLibrary admin, Guid user, CleanupRequest[] group, CancellationToken token)
    {
        var (rotation, id) = CleanupQueue.Parse(group[0]);
        await gate.Semaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            admin.RequireAdministrator(user);
            if (rotation)
            {
                var item = await rotations.PurgeRotation(id, group[0], token, () => admin.RequireAdministrator(user)).ConfigureAwait(false);
                return new(1, item.Bytes);
            }
            FileActionBatch batch;
            lock (_sync) batch = _batches.FirstOrDefault(b => b.Id == id && b.Request.Operation == "trash")
                ?? throw new RotationException("job_missing");
            return MediaCleanup.PurgeTrashGroup(batch, group, entry => TrashTarget(batch, entry), () => store.Save(batch), _sync, token);
        }
        finally { gate.Semaphore.Release(); }
    }
    private MediaCleanup? TrashTarget(FileActionBatch batch, FileActionEntry entry)
    {
        if (entry.Purged || entry.Files.Count == 0 || library.Root(entry.Files[0].Source) != entry.Root) return null;
        return MediaCleanup.Trash(batch, entry);
    }

    internal object PreviewCleanup(RotationLibrary rotationLibrary, CancellationToken token, string? after, int? limit)
    {
        if (!Ready || !rotations.Ready) throw new RotationException("server_preparing");
        if (limit is < 1 or > 500 || after?.Length > 128) throw new RotationException("invalid_request");
        var jobs = rotations.CleanupJobs();
        var lineage = MediaCleanup.Lineage(jobs);
        var candidates = new List<(string Id, Func<MediaCleanup?> Resolve)>();
        foreach (var job in jobs)
        {
            // Keep all verified publications in the digest chain above, but
            // avoid a network filesystem lookup for each auto-cleaned job.
            if (job.OriginalCopiesRemoved) continue;
            candidates.Add(("rotation-" + job.Id.ToString("N"), () =>
            {
                if (!File.Exists(job.BackupFile)) return null;
                rotationLibrary.ValidateRecovery(job);
                return MediaCleanup.Rotation(job, lineage.GetValueOrDefault(job.Id))
                    ?? throw new RotationException("file_changed");
            }));
        }
        lock (_sync)
        {
            foreach (var batch in _batches.Where(b => b.Request.Operation == "trash" && MediaCleanup.Terminal(b)))
                foreach (var entry in batch.Entries.Where(e => e.State == "completed" && !e.Purged &&
                    e.RestoreOwner is null && e.Files.Count > 0))
                    candidates.Add((MediaCleanup.TrashId(batch, entry), () => TrashTarget(batch, entry)));
        }
        var items = new List<CleanupItem>();
        var skipped = 0;
        string? last = null;
        var inspected = 0;
        foreach (var candidate in candidates.Where(c => string.CompareOrdinal(c.Id, after) > 0).OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (inspected++ == limit) return new { items, skipped, verifiedRotation = true, next = last };
            last = candidate.Id;
            try { if (candidate.Resolve() is { } item) items.Add(item.Item); }
            catch (Exception e) when (e is RotationException or IOException or UnauthorizedAccessException) { skipped++; }
        }
        return new { items, skipped, verifiedRotation = true };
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
                return await rotations.PurgeRotation(id, request, token).ConfigureAwait(false);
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
