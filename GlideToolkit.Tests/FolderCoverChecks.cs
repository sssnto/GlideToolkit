using Jellyfin.Plugin.GlideToolkit.Core;

static class FolderCoverChecks
{
    internal static async Task Run(string root, Action<bool,string> check)
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid().ToString("N");
        var album = Path.Combine(root, "album");
        var child = Path.Combine(album, "nested");
        var now = DateTime.UtcNow;
        var journal = new RotationStore(Path.Combine(root, "folder-history"));
        RotationJob Entry(string directory, string name, int order) => new()
        {
            Id = Guid.NewGuid(), UserId = user, Root = root, Path = Path.Combine(directory, name + ".mp4"),
            Request = new(Guid.NewGuid(), item, Guid.Parse(item).ToString("D"), "prior", 1),
            State = "completed", CompletedAt = now.AddSeconds(order), SavedDigest = new string('c',64)
        };
        var old = Entry(child, "old", 1);
        var restored = Entry(child, "old", 2);
        restored.Request = restored.Request with { RestoreJobId = old.Id, QuarterTurns = 0 };
        restored.SavedDigest = new string('b',64);
        var partial = Entry(child, "other", 3);
        partial.State = "needs_verification";
        var alternate = Entry(child, "alternate", 4);
        alternate.Request = alternate.Request with { MediaSourceId = Guid.NewGuid().ToString("N") };
        foreach (var job in new[] { restored, alternate, partial, old }) journal.Save(job);
        var history = journal.Load();
        var index = new FolderRotationIndex(history);
        check(index.Candidates(user, child).Single().Id == restored.Id, "cover_latest_verified_restore_after_restart");
        check(index.Candidates(user, album).Single().Id == restored.Id, "cover_inherits_nested_history");
        check(!index.Candidates(Guid.NewGuid(), album).Any(), "cover_isolate_users");
        check(!index.Candidates(user, Path.GetDirectoryName(root)!).Any() &&
              !index.Candidates(user, album + "-other").Any(), "cover_respects_root_and_component_boundaries");
        var direct = Entry(album, "direct", 0);
        direct.OriginalCopiesRemoved = true;
        history.Add(direct);
        var revised = new FolderRotationIndex(history);
        check(revised.Candidates(user, album + Path.DirectorySeparatorChar).First() == direct, "cover_direct_child_without_backup");
        check(revised.Candidates(user, child).All(job => job.Id != direct.Id), "cover_never_inherits_upwards_from_parent");
        var malformed = Entry(root + "-sibling", "unrelated", 10);
        check(!new FolderRotationIndex([malformed]).Candidates(user, root + "-sibling").Any(), "cover_reject_foreign_paths");
        var other = Entry(child, "another", 9);
        other.UserId = Guid.NewGuid();
        var combined = new FolderRotationIndex([direct, restored, old, other]);
        check(combined.Candidates(album).SequenceEqual([direct, other, restored]) &&
              combined.Candidates(user, child).SequenceEqual([restored]), "cover_shared_order_and_account_scope");
        check(combined.Directories.Count() == 3, "cover_coalesce_ancestors");

        var metadata = Path.Combine(root, "metadata");
        Directory.CreateDirectory(metadata);
        var poster = Path.Combine(metadata, "poster.jpg");
        var frame = Path.Combine(root, "preview.jpg");
        byte[] initial = [0xff, 0xd8, 1, 0xff, 0xd9];
        File.WriteAllBytes(poster, initial);
        File.WriteAllBytes(frame, [0xff, 0xd8, 2, 0xff, 0xd9]);
        var primary = FolderCoverImage.Read(metadata, poster)!;
        check(FolderCoverImage.Read(metadata, frame) is null, "cover_media_sidecar_protected");
        check(!FolderCoverImage.MayReplace(primary, false, ["unrelated", null]) &&
              FolderCoverImage.MayReplace(primary, false, [primary.Hash]) &&
              FolderCoverImage.MayReplace(primary, true, []), "cover_protect_manual_internal_art");
        var staged = await FolderCoverImage.Stage(metadata, direct.Id, frame, CancellationToken.None);
        check(staged.Owned && staged.IsCurrent(direct.Id) && !staged.IsCurrent(restored.Id) &&
              File.ReadAllBytes(poster).SequenceEqual(initial), "cover_stage_preserves_old_image_until_commit");
        check(await FolderCoverImage.Stage(metadata, direct.Id, frame, CancellationToken.None) == staged,
            "cover_stage_restart_idempotent");
        primary.Retire(metadata);
        check(!File.Exists(poster) && File.ReadAllBytes(Directory.GetFiles(metadata, "poster.jpg.*.bak").Single()).SequenceEqual(initial),
            "cover_backup_not_rediscovered_on_refresh");
        var next = await FolderCoverImage.Stage(metadata, restored.Id, frame, CancellationToken.None);
        staged.Retire(metadata);
        check(!File.Exists(staged.Path) && File.Exists(next.Path), "cover_retire_only_prior_owned_revision");
        File.WriteAllBytes(next.Path, initial);
        next.Retire(metadata);
        check(File.Exists(next.Path) && !FolderCoverImage.Read(metadata, next.Path)!.Owned,
            "cover_concurrent_manual_edit_survives");
        File.WriteAllBytes(frame, [0, 1, 2, 3]);
        try
        {
            await FolderCoverImage.Stage(metadata, Guid.NewGuid(), frame, CancellationToken.None);
            throw new Exception("invalid cover accepted");
        }
        catch (RotationException e) when (e.Code == "preview_invalid") { check(true, "cover_reject_bad_preview"); }
        check(!Directory.EnumerateFiles(metadata, "*.tmp").Any(), "cover_no_staging_residue");
    }
}
