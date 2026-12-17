using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.GlideToolkit.Core;

public sealed record CleanupBatchRequest(Guid RequestId, CleanupRequest[] Items);
public sealed record CleanupStatus(Guid JobId, Guid RequestId, string State, int Total, int Processed,
    int Removed, long RemovedBytes, string? ErrorCode, DateTime UpdatedAt)
{
    public bool Active => State is "queued" or "running" or "stopping";
}

internal sealed record CleanupOutcome(int Removed, long Bytes, string? ErrorCode = null);

// One immutable, path-free selection and a small atomic checkpoint per job.
// Restarting a checkpoint rechecks the original versions, never rescans for
// additional files. In-flight deletions without a checkpoint are not counted.
public sealed class CleanupQueue(string directory)
{
    private sealed record Record(Guid User, string Fingerprint, CleanupStatus Status);
    private readonly object _sync = new();
    private readonly Dictionary<Guid, Record> _records = [];
    private readonly Dictionary<Guid, CleanupRequest[]> _pending = [];
    private (Guid Id, CancellationTokenSource Stop)? _executing;
    private bool _ready;
    public const int MaxItems = 10000;
    private static string Hash(CleanupBatchRequest request) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));

    internal static (bool Rotation, Guid Batch) Parse(CleanupRequest request)
    {
        if (request is null || request.Id is null || request.Id.Length > 80 ||
            request.Version?.Length != 64 || !request.Version.All(Uri.IsHexDigit))
            throw new RotationException("invalid_request");
        var parts = request.Id.Split('-');
        if (parts.Length is not (2 or 3) || !Guid.TryParseExact(parts[1], "N", out var id) ||
            !(parts is ["rotation", _] || (parts is ["trash", _, _] && Guid.TryParseExact(parts[2], "N", out _))))
            throw new RotationException("invalid_request");
        return (parts[0] == "rotation", id);
    }
    private static void Validate(CleanupBatchRequest request)
    {
        if (request.RequestId == Guid.Empty || request.Items is null || request.Items.Length is < 1 or > MaxItems)
            throw new RotationException("invalid_batch");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in request.Items)
        {
            Parse(item);
            if (!ids.Add(item.Id)) throw new RotationException("invalid_batch");
        }
    }
    private string FileName(Guid id, string extension) => Path.Combine(directory, id.ToString("N") + extension);
    private void Write<T>(string file, T value)
    {
        try
        {
            using (var stream = new FileStream(file + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, value); stream.Flush(true); }
            File.Move(file + ".tmp", file, true);
            Durability.SyncDirectory(directory);
        }
        catch
        {
            // A rename may have succeeded even if the directory flush failed.
            // Do not accept more work against an uncertain checkpoint.
            _ready = false;
            throw;
        }
    }
    private CleanupStatus Save(Record record)
    {
        var id = record.Status.JobId;
        Write(FileName(id, ".json"), record);
        _records[id] = record;
        if (!record.Status.Active)
        {
            _pending.Remove(id);
            try { File.Delete(FileName(id, ".items")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return record.Status;
    }
    internal void Load()
    {
        lock (_sync)
        {
            Directory.CreateDirectory(directory);
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                var record = JsonSerializer.Deserialize<Record>(File.ReadAllBytes(file)) ?? throw new RotationException("journal_invalid");
                var status = record.Status;
                if (file != FileName(status.JobId, ".json") || record.User == Guid.Empty || status.Processed < 0 ||
                    status.Total is < 1 or > MaxItems || status.Processed > status.Total || status.Removed < 0 ||
                    status.Removed > status.Processed || status.RemovedBytes < 0 || (status.Active && status.Processed == status.Total))
                    throw new RotationException("journal_invalid");
                if (status.Active)
                {
                    var request = JsonSerializer.Deserialize<CleanupBatchRequest>(File.ReadAllBytes(FileName(status.JobId, ".items")))
                        ?? throw new RotationException("journal_invalid");
                    Validate(request);
                    if (request.RequestId != status.RequestId || request.Items.Length != status.Total || Hash(request) != record.Fingerprint)
                        throw new RotationException("journal_invalid");
                    _pending.Add(status.JobId, request.Items);
                }
                _records.Add(status.JobId, record);
            }
            _ready = true;
        }
    }
    internal CleanupStatus Submit(Guid user, CleanupBatchRequest request)
    {
        Validate(request);
        var fingerprint = Hash(request);
        lock (_sync)
        {
            RequireReady();
            var prior = _records.Values.FirstOrDefault(r => r.User == user && r.Status.RequestId == request.RequestId);
            if (prior is not null)
            {
                if (prior.Fingerprint != fingerprint) throw new RotationException("request_conflict");
                return prior.Status;
            }
            if (_pending.Count >= 8) throw new RotationException("queue_full");
            if (_pending.Keys.Any(id => _records[id].User == user)) throw new RotationException("file_busy");
            var status = new CleanupStatus(Guid.NewGuid(), request.RequestId, "queued", request.Items.Length, 0, 0, 0, null, DateTime.UtcNow);
            Write(FileName(status.JobId, ".items"), request);
            Save(new(user, fingerprint, status));
            _pending.Add(status.JobId, request.Items.ToArray());
            return status;
        }
    }
    private void RequireReady() { if (!_ready) throw new RotationException("server_preparing"); }
    internal void Disable() { lock (_sync) _ready = false; }
    private Record Find(Guid user, Guid id)
    {
        RequireReady();
        return _records.TryGetValue(id, out var value) && value.User == user ? value : throw new RotationException("job_missing");
    }
    internal CleanupStatus Get(Guid user, Guid id) { lock (_sync) return Find(user, id).Status; }
    internal CleanupStatus[] Recent(Guid user)
    {
        lock (_sync)
        {
            RequireReady();
            return _records.Values.Where(r => r.User == user).Select(r => r.Status)
                .OrderByDescending(s => s.Active).ThenByDescending(s => s.UpdatedAt).Take(10).ToArray();
        }
    }
    internal CleanupStatus Stop(Guid user, Guid id)
    {
        lock (_sync)
        {
            var record = Find(user, id);
            if (!record.Status.Active) return record.Status;
            var status = Save(record with { Status = record.Status with {
                State = record.Status.State == "queued" ? "cancelled" : "stopping", UpdatedAt = DateTime.UtcNow } });
            // Interrupt waiting on another writer or verifying a large digest.
            // Once actual deletion begins, the bounded group finishes atomically
            // with respect to cancellation.
            if (_executing is { } current && current.Id == id) current.Stop.Cancel();
            return status;
        }
    }

    // One hosted consumer. Yield the shared media mutation gate between groups.
    internal async Task<bool> RunNext(Func<Guid, CleanupRequest[], CancellationToken, Task<CleanupOutcome>> execute, CancellationToken token)
    {
        Record work;
        CleanupRequest[] group;
        CancellationTokenSource stop;
        lock (_sync)
        {
            RequireReady();
            if (_pending.Count == 0) return false;
            var id = _pending.Keys.MinBy(key => _records[key].Status.UpdatedAt);
            work = _records[id];
            var status = work.Status;
            if (status.State == "stopping")
            {
                Save(work with { Status = status with { State = "cancelled", UpdatedAt = DateTime.UtcNow } });
                return true;
            }
            var items = _pending[id];
            var start = status.Processed;
            var owner = Parse(items[start]);
            var end = start + 1;
            while (!owner.Rotation && end < items.Length && end - start < 32 && Parse(items[end]) == owner) end++;
            group = items[start..end];
            if (status.State == "queued") Save(work with { Status = status with { State = "running" } });
            stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            _executing = (id, stop);
        }
        CleanupOutcome outcome;
        try { outcome = await execute(work.User, group, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            lock (_sync)
            {
                var record = Find(work.User, work.Status.JobId);
                Save(record with { Status = record.Status with { State = "cancelled", UpdatedAt = DateTime.UtcNow } });
            }
            return true;
        }
        catch (Exception e)
        {
            var code = e switch { RotationException re => re.Code, UnauthorizedAccessException => "write_denied", _ => "file_unavailable" };
            outcome = new(0, 0, code);
        }
        finally
        {
            lock (_sync) _executing = null;
            stop.Dispose();
        }
        lock (_sync)
        {
            var record = Find(work.User, work.Status.JobId);
            var s = record.Status;
            var denied = outcome.ErrorCode == "permission_denied";
            var processed = s.Processed + (denied ? 0 : group.Length);
            var removed = s.Removed + outcome.Removed;
            var state = denied ? "failed"
                : processed == s.Total ? removed == s.Total ? "completed" : "finished"
                : s.State == "stopping" ? "cancelled" : "running";
            Save(record with { Status = s with { State = state, Processed = processed, Removed = removed,
                RemovedBytes = checked(s.RemovedBytes + outcome.Bytes), ErrorCode = outcome.ErrorCode ?? s.ErrorCode, UpdatedAt = DateTime.UtcNow } });
        }
        return true;
    }
}
