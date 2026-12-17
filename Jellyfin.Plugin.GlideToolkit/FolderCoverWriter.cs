using Jellyfin.Data.Enums;
using Jellyfin.Plugin.GlideToolkit.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.GlideToolkit;

// A separate consumer keeps FFmpeg and library updates out of rotation commits,
// directory reads and mobile sessions. The journal is also the restart worklist.
public sealed class FolderCoverWriter(RotationJobs jobs, RotationLibrary rotations, RotationPreviews previews,
    ILibraryManager library, IUserManager users, MediaMutationGate gate, ILogger<FolderCoverWriter> logger) : BackgroundService
{
    public sealed record Progress(string State, int Total = 0, int Updated = 0, int Current = 0, int Skipped = 0, int Failed = 0);
    private volatile Progress _status = new("waiting");
    public Progress Status => jobs.CoverChanges.Reader.TryPeek(out _) ? new("queued") : _status;
    private static bool Enabled => OperatingSystem.IsLinux() && Plugin.Instance?.Configuration is { Enabled: true, SyncFolderCovers: true };

    public Progress Schedule(Guid administrator, bool includeUnmatched)
    {
        rotations.RequireAdministrator(administrator);
        if (!Enabled) throw new RotationException("sync_disabled");
        if (!jobs.Ready) throw new RotationException("server_preparing");
        jobs.CoverChanges.Writer.TryWrite(new(IncludeUnmatchedBy: includeUnmatched ? administrator : null));
        return new("queued");
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        var requests = jobs.CoverChanges;
        while (!jobs.Ready) await Task.Delay(1000, token).ConfigureAwait(false);
        requests.Writer.TryWrite(new());
        while (await requests.Reader.WaitToReadAsync(token).ConfigureAwait(false))
        {
            await Task.Delay(1500, token).ConfigureAwait(false);
            var paths = new HashSet<string>(StringComparer.Ordinal);
            var all = false;
            Guid? confirmedBy = null;
            while (requests.Reader.TryRead(out var request))
            {
                if (request.Job is null) all = true;
                else if (!all) paths.UnionWith(FolderRotationIndex.Parents(request.Job));
                confirmedBy ??= request.IncludeUnmatchedBy;
            }
            if (!Enabled) { _status = new("disabled"); continue; }
            var index = jobs.FolderIndex();
            if (all) paths.UnionWith(index.Directories);
            paths.RemoveWhere(path => !index.Candidates(path).Any(job => job.Root != path));
            _status = new("running", paths.Count);
            // Inspect the old thumbnails of subfolders before updating them.
            foreach (var path in paths.OrderBy(p => p.Length))
            {
                token.ThrowIfCancellationRequested();
                if (!Enabled) break;
                try
                {
                    var result = await Sync(index, path, confirmedBy, token).ConfigureAwait(false);
                    _status = result switch
                    {
                        Result.Updated => _status with { Updated = _status.Updated + 1 },
                        Result.Current => _status with { Current = _status.Current + 1 },
                        _ => _status with { Skipped = _status.Skipped + 1 }
                    };
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    _status = _status with { Failed = _status.Failed + 1 };
                    logger.LogWarning("Glide folder cover sync failed ({Reason})",
                        error is RotationException failure ? failure.Code : error.GetType().Name);
                }
            }
            _status = _status with { State = Enabled ? "completed" : "disabled" };
        }
    }

    private enum Result { Skipped, Current, Updated }

    private Folder? Eligible(string directory)
    {
        if (!Enabled || library.FindByPath(directory, true) is not Folder folder ||
            folder.GetType() != typeof(Folder) || folder.IsLocked || folder.Path != directory) return null;
        var roots = Plugin.Instance!.Configuration.AllowedRoots ?? [];
        if (roots.Length > 0 && !roots.Any(root => ManagedMediaFiles.Within(root, directory, equal: true))) return null;
        var collections = library.GetCollectionFolders(folder).ToArray();
        if (collections.Length == 0 || collections.Any(c => c is not CollectionFolder { CollectionType: CollectionType.homevideos })) return null;
        return folder;
    }

    private ResolvedVideo? Resolve(Folder folder, RotationJob job)
    {
        if (jobs.BusyPath(job.Path) || job.Root == folder.Path ||
            library.GetItemById<Folder>(folder.Id, job.UserId) is null) return null;
        var video = rotations.Resolve(job.UserId, job.Request.ItemId, job.Request.MediaSourceId);
        if (video.Item.GetType() != typeof(Video) || video.Item.Path != job.Path || video.Path != job.Path ||
            video.Root != job.Root || video.Item.Id != Guid.Parse(job.Request.ItemId)) return null;
        // A Jellyfin primary is shared. Never project a restricted descendant
        // onto a folder visible to an account that cannot see that video.
        foreach (var id in users.GetUsersIds())
            if (id != job.UserId && library.GetItemById<Folder>(folder.Id, id) != null &&
                library.GetItemById<Video>(video.Item.Id, id) == null) return null;
        return video;
    }

    private IEnumerable<string?> ChildHashes(string path, IEnumerable<RotationJob> candidates)
    {
        var checkedItems = new HashSet<Guid>();
        foreach (var job in candidates)
        {
            var child = library.GetItemById<Video>(Guid.Parse(job.Request.ItemId));
            if (child?.Path != job.Path) continue;
            if (checkedItems.Add(child.Id))
                yield return FolderCoverImage.Read(child.GetInternalMetadataPath(), child.PrimaryImagePath)?.Hash;
            var next = Path.GetRelativePath(path, job.Path).Split(Path.DirectorySeparatorChar, 2);
            if (next.Length == 2 && library.FindByPath(Path.Combine(path, next[0]), true) is Folder sub && checkedItems.Add(sub.Id))
                yield return FolderCoverImage.Read(sub.GetInternalMetadataPath(), sub.PrimaryImagePath)?.Hash;
        }
    }

    private async Task<Result> Sync(FolderRotationIndex index, string directory, Guid? confirmedBy, CancellationToken token)
    {
        var folder = Eligible(directory);
        if (folder is null) return Result.Skipped;
        var metadata = folder.GetInternalMetadataPath();
        var original = FolderCoverImage.Read(metadata, folder.PrimaryImagePath);
        if (folder.HasImage(ImageType.Primary) && original is null) return Result.Skipped;
        if (original is { Owned: false } && !IsInternalPoster(original.Path)) return Result.Skipped;
        var candidates = index.Candidates(directory);
        if (!FolderCoverImage.MayReplace(original, confirmedBy.HasValue, ChildHashes(directory, candidates))) return Result.Skipped;
        foreach (var job in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (original?.IsCurrent(job.Id) == true) return Result.Current;
            ResolvedVideo? video;
            string version;
            try
            {
                video = Resolve(folder, job);
                if (video is null) continue;
                version = RotationFiles.Version(video.Path);
                if (job.SavedVersion is not null ? version != job.SavedVersion :
                    await RotationFiles.DigestFile(video.Path, token).ConfigureAwait(false) != job.SavedDigest) continue;
            }
            catch (Exception e) when (e is RotationException or IOException or UnauthorizedAccessException) { continue; }
            var frame = await previews.Image(video, job.SavedDigest!, token).ConfigureAwait(false);
            await gate.Semaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Permissions, the video, locks and the poster can all change
                // while FFmpeg is running. Recheck before publishing.
                if (confirmedBy is Guid admin) rotations.RequireAdministrator(admin);
                var current = Eligible(directory);
                if (current is null || current.Id != folder.Id || current.GetInternalMetadataPath() != metadata ||
                    current.PrimaryImagePath != original?.Path || FolderCoverImage.Read(metadata, current.PrimaryImagePath) != original ||
                    Resolve(current, job) is null || RotationFiles.Version(video.Path) != version) return Result.Skipped;
                var image = await FolderCoverImage.Stage(metadata, job.Id, frame, token).ConfigureAwait(false);
                var prior = current.ImageInfos;
                current.ImageInfos = [.. prior.Where(i => i.Type != ImageType.Primary),
                    new ItemImageInfo { Type = ImageType.Primary, Path = image.Path, DateModified = File.GetLastWriteTimeUtc(image.Path) }];
                try { await current.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None).ConfigureAwait(false); }
                catch
                {
                    if (current.PrimaryImagePath == image.Path) current.ImageInfos = prior;
                    throw;
                }
                if (original is not null && original.Path != image.Path && current.PrimaryImagePath == image.Path)
                    original.Retire(metadata);
                return Result.Updated;
            }
            finally { gate.Semaphore.Release(); }
        }
        return Result.Skipped;
    }

    private static bool IsInternalPoster(string path) =>
        Path.GetFileNameWithoutExtension(path).ToLowerInvariant() is "poster" or "folder" &&
        Path.GetExtension(path).ToLowerInvariant() is ".jpeg" or ".jpg" or ".webp" or ".png";
}
