using System.Text.Json;
using Jellyfin.Plugin.GlideToolkit.Core;

internal static class CleanupChecks
{
    public static async Task Run(string root, RotationJob job, Action<bool,string> check, Func<Func<Task>,string,Task> reject)
    {
        var original = File.ReadAllBytes(job.Path);
        var stage = job.StageFile;
        var unrelated = Path.Combine(Path.GetDirectoryName(job.BackupFile)!, "untracked.bak");
        File.WriteAllText(unrelated, "must stay");
        var target = MediaCleanup.Rotation(job, job)!;
        check(target.Item.FileCount == (job.PublicationMode == PublicationMode.Exchange ? 2 : 1), "rotation_group");
        check(!JsonSerializer.Serialize(target.Item).Contains(root), "cleanup_never_returns_paths");
        var request = new CleanupRequest(target.Item.Id, target.Item.Version);
        await reject(() => target.Verify(request with { Version = "stale" }, default), "file_changed");
        job.State = "needs_verification";
        check(MediaCleanup.Rotation(job, job) is null, "protect_interrupted_rotation");
        job.State = "completed";
        File.Move(job.Path, job.Path + ".held");
        check(MediaCleanup.Rotation(job, job) is null, "protect_missing_original");
        var namesake = new FileActionBatch { Request = new(Guid.NewGuid(), "trash", []), State = "completed" };
        namesake.Entries.Add(new() { State = "completed", Files = [new() { Source = job.Path }] });
        new FileActionStore(Path.Combine(root, "old-recycle")).Save(namesake);
        check(MediaCleanup.Rotation(job, MediaCleanup.Lineage([job])[job.Id]) is null, "journal_resave_never_proves_relocation");
        File.Move(job.Path + ".held", job.Path);
        var savedTime = File.GetLastWriteTimeUtc(job.Path);
        File.SetLastWriteTimeUtc(job.Path, savedTime.AddSeconds(4));
        check(MediaCleanup.Rotation(job, job) is null, "changed_publication_is_protected");
        File.SetLastWriteTimeUtc(job.Path, savedTime);
        var unrelatedRotation = new RotationJob { Id = Guid.NewGuid(), Path = job.Path, State = "completed",
            CompletedAt = DateTime.UtcNow.AddDays(-1), OriginalDigest = new string('a', 64), SavedDigest = new string('b', 64) };
        check(!MediaCleanup.Lineage([job, unrelatedRotation]).ContainsKey(unrelatedRotation.Id), "same_path_different_media_not_linked");
        unrelatedRotation.SavedDigest = job.OriginalDigest;
        check(MediaCleanup.Lineage([job, unrelatedRotation])[unrelatedRotation.Id] == job, "consecutive_rotations_trace_to_latest");
        var backup = File.ReadAllBytes(job.BackupFile);
        File.WriteAllText(job.BackupFile, "changed");
        await reject(() => target.Verify(request, default), "backup_invalid");
        File.WriteAllBytes(job.BackupFile, backup);
        target = MediaCleanup.Rotation(job, job)!;
        await target.Verify(new(target.Item.Id, target.Item.Version), default);
        target.Purge(MediaCleanup.Rotation(job, job), () => { });
        check(File.ReadAllBytes(job.Path).SequenceEqual(original) && File.Exists(unrelated), "protect_current_and_untracked");
        check(!job.Status().CanRestore && !File.Exists(job.BackupFile) && !File.Exists(stage), "remove_rotation_copies");

        var batch = new FileActionBatch { Request = new(Guid.NewGuid(), "trash", []), State = "completed" };
        var entry = new FileActionEntry { State = "completed", Root = root };
        batch.Entries.Add(entry);
        var group = Path.Combine(root, ".glide-trash", batch.Id.ToString("N"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(group);
        foreach (var name in new[] { "movie.mp4", "movie.zh.srt" })
        {
            var file = Path.Combine(group, name);
            File.WriteAllText(file, "test");
            entry.Files.Add(new FilePair { Source = Path.Combine(root, name), Target = file, State = "moved", Version = ManagedMediaFiles.Version(file) });
        }
        var trash = MediaCleanup.Trash(batch, entry)!;
        check(trash.Item.FileCount == 2 && trash.Item.Bytes == 8, "subtitle_included");
        batch.RestoredBy = Guid.NewGuid();
        check(MediaCleanup.Trash(batch, entry) is null, "protect_restore_in_progress");
        batch.RestoredBy = null;
        entry.ItemId = "first";
        var restore = new FileActionBatch { Request = new(Guid.NewGuid(), "restore", [], RestoreBatchId: batch.Id),
            Entries = [new() { ItemId = entry.ItemId, Files = [new() { State = "pending" }] }] };
        batch.RestoredBy = restore.Id;
        check(batch.ReconcileRestore(restore) && MediaCleanup.Trash(batch, entry) is null, "active_restore_reserves_entry");
        restore.Change("cancel");
        batch.ReconcileRestore(restore);
        check(MediaCleanup.Trash(batch, entry) is not null && JsonSerializer.SerializeToElement(batch.Status()).GetProperty("canRestore").GetBoolean(), "cancel_before_restore_reopens_both_actions");
        var other = new FileActionEntry { ItemId = "second", State = "completed" };
        batch.Entries.Add(other);
        restore.Entries.Add(new() { ItemId = other.ItemId, State = "completed" });
        batch.RestoredBy = restore.Id;
        batch.ReconcileRestore(restore);
        check(!batch.ReconcileRestore(restore) && entry.RestoreOwner is null && other.Restored && other.RestoreOwner == restore.Id,
            "restart_releases_only_unexecuted_restore_entries");
        batch.Entries.Remove(other);
        var pair = entry.Files[0];
        var oldPath = pair.Target;
        pair.Target = job.Path;
        await reject(() => Task.FromResult(MediaCleanup.Trash(batch, entry)), "outside_library");
        pair.Target = oldPath;
        File.Move(oldPath, oldPath + ".keep");
        File.CreateSymbolicLink(oldPath, job.Path);
        await reject(() => Task.FromResult(MediaCleanup.Trash(batch, entry)), "symbolic_link");
        File.Delete(oldPath);
        File.Move(oldPath + ".keep", oldPath);
        File.AppendAllText(oldPath, "changed");
        await reject(() => Task.FromResult(MediaCleanup.Trash(batch, entry)), "file_changed");
        pair.Version = ManagedMediaFiles.Version(oldPath);
        await reject(() => Task.Run(() => trash.Purge(MediaCleanup.Trash(batch, entry), () => { })), "file_changed");
        var extra = Path.Combine(group, "untracked.mov");
        File.WriteAllText(extra, "keep");
        var current = MediaCleanup.Trash(batch, entry)!;
        var journal = new FileActionStore(Path.Combine(root, "cleanup-journal"));
        entry.PurgeStarted = true;
        journal.Save(batch);
        File.Delete(entry.Files[1].Target);
        var interrupted = journal.Load().Single();
        var partial = JsonSerializer.SerializeToElement(interrupted.Status());
        check(!partial.GetProperty("canRestore").GetBoolean() && partial.GetProperty("items")[0].GetProperty("state").GetString() == "cleanup_pending", "partial_group_disables_restore");
        var remaining = MediaCleanup.Trash(interrupted, interrupted.Entries.Single())!;
        check(remaining.Item.FileCount == 1 && remaining.Item.Version != current.Item.Version, "partial_group_can_be_rescanned");
        await reject(() => current.Verify(new(remaining.Item.Id, remaining.Item.Version), default), "file_changed");
        current = remaining;
        await current.Verify(new(current.Item.Id, current.Item.Version), default);
        current.Purge(MediaCleanup.Trash(batch, entry), () => entry.PurgeStarted = true);
        entry.Purged = true;
        check(entry.Files.All(p => !File.Exists(p.Target)) && File.Exists(extra), "purge_recorded_files_only");
        check(MediaCleanup.Trash(batch, entry) is null, "purge_idempotent");
        var result = JsonSerializer.SerializeToElement(batch.Status());
        check(!result.GetProperty("canRestore").GetBoolean() && result.GetProperty("items")[0].GetProperty("state").GetString() == "purged", "cannot_restore_purged");
    }
}
