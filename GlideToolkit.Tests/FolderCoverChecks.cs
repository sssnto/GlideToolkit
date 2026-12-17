using Jellyfin.Plugin.GlideToolkit.Core;

static class FolderCoverChecks
{
    internal static void Run(string root, Action<bool,string> check)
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
    }
}
