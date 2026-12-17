using Jellyfin.Plugin.GlideToolkit.Core;

static class BackgroundCleanupChecks
{
    public static async Task Run(string root, Action<bool, string> check, Func<Func<Task>, string, Task> reject)
    {
        var user = Guid.NewGuid();
        var owner = new FileActionBatch { Request = new(Guid.NewGuid(), "trash", []), State = "completed" };
        var store = new FileActionStore(Path.Combine(root, "async-trash"));
        var requests = new List<CleanupRequest>();
        for (var i = 0; i < 36; i++)
        {
            var group = Path.Combine(root, ".glide-trash", owner.Id.ToString("N"), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(group);
            var entry = new FileActionEntry { State = "completed", Root = root };
            owner.Entries.Add(entry);
            foreach (var name in new[] { $"clip{i}.mp4", $"clip{i}.zh.srt" })
            {
                var path = Path.Combine(group, name);
                File.WriteAllText(path, "data");
                entry.Files.Add(new FilePair { Source = Path.Combine(root, name), Target = path, State = "moved",
                    Version = ManagedMediaFiles.Version(path) });
            }
            var item = MediaCleanup.Trash(owner, entry)!.Item;
            if (i < 35) requests.Add(new(item.Id, item.Version));
        }
        string Video(int i) => owner.Entries[i].Files[0].Target;
        CleanupQueue Open() { var q = new CleanupQueue(Path.Combine(root, "async-queue")); q.Load(); return q; }
        var q = Open();
        var request = new CleanupBatchRequest(Guid.NewGuid(), requests.ToArray());
        var job = q.Submit(user, request);
        check(job.State == "queued" && File.Exists(Video(0)) && q.Submit(user, request) == job, "async_ack_idempotent_before_deletion");
        await reject(() => Task.FromResult(q.Get(Guid.NewGuid(), job.JobId)), "job_missing");
        await reject(() => Task.FromResult(q.Submit(user, request with { Items = [requests[0]] })), "request_conflict");
        await reject(() => Task.FromResult(q.Submit(user, request with { RequestId = Guid.NewGuid() })), "file_busy");
        await reject(() => Task.FromResult(q.Submit(user, request with { Items = [requests[0], requests[0]] })), "invalid_batch");
        await reject(() => Task.FromResult(q.Submit(user, request with { Items = [requests[0] with { Id = "../file" }] })), "invalid_request");
        int writes = 0;
        var gate = new object();
        Task<CleanupOutcome> Execute(Guid id, CleanupRequest[] items, CancellationToken ct) =>
            Task.FromResult(MediaCleanup.PurgeTrashGroup(owner, items, entry => MediaCleanup.Trash(owner, entry),
                () => { writes++; store.Save(owner); }, gate, ct));
        await q.RunNext(Execute, default);
        check(writes == 2 && owner.Entries.Take(32).All(e => e.Purged && e.Files.All(f => !File.Exists(f.Target))) &&
              File.Exists(Video(32)), "two_journal_writes_for_32_bundles");
        q = Open();
        check(q.Recent(user).Single().Processed == 32 && q.Recent(Guid.NewGuid()).Length == 0, "async_progress_after_restart");
        File.AppendAllText(Video(32), "modified");
        owner.Entries[33].RestoreOwner = Guid.NewGuid();
        await q.RunNext(Execute, default);
        var end = q.Get(user, job.JobId);
        check(end is { State: "finished", Processed: 35, Removed: 33, RemovedBytes: 264 } &&
              File.Exists(Video(32)) && File.Exists(Video(33)) && !File.Exists(Video(34)) && File.Exists(Video(35)),
              "async_protect_changed_restoring_and_unselected");
        q = Open();
        check(q.Submit(user, request) == end && !await q.RunNext(Execute, default), "async_never_replay_finished_job");
        var cancel = q.Submit(user, request with { RequestId = Guid.NewGuid() });
        check(q.Stop(user, cancel.JobId).State == "cancelled" && !await q.RunNext(Execute, default), "async_cancel_queued");
        var running = q.Submit(user, request with { RequestId = Guid.NewGuid() });
        await q.RunNext((_, _, _) =>
        {
            q.Stop(user, running.JobId);
            return Task.FromResult(new CleanupOutcome(0, 0));
        }, default);
        check(Open().Get(user, running.JobId) is { State: "cancelled", Processed: 32 }, "async_stop_between_groups");
        var waiting = q.Submit(user, request with { RequestId = Guid.NewGuid() });
        await q.RunNext((_, _, ct) =>
        {
            q.Stop(user, waiting.JobId);
            ct.ThrowIfCancellationRequested();
            throw new Exception("did_not_cancel");
        }, default);
        check(q.Get(user, waiting.JobId) is { State: "cancelled", Processed: 0 }, "async_stop_before_commit");
        var denied = q.Submit(user, request with { RequestId = Guid.NewGuid() });
        await q.RunNext((_, _, _) => throw new RotationException("permission_denied"), default);
        check(q.Get(user, denied.JobId).State == "failed" && !await q.RunNext(Execute, default), "async_stop_on_permission_revocation");
    }
}
