namespace Jellyfin.Plugin.GlideToolkit.Core;

// A read-only projection of the rotation journal. Never walk the NAS or use
// backup files: old completions and auto-cleaned originals work identically.
internal sealed class FolderRotationIndex
{
    private readonly Dictionary<string, List<RotationJob>> _byFolder = new(StringComparer.Ordinal);
    internal IEnumerable<string> Directories => _byFolder.Keys;

    internal FolderRotationIndex(IEnumerable<RotationJob> history)
    {
        var latest = history.Where(j => j.State == "completed")
            .OrderByDescending(j => j.CompletedAt ?? j.UpdatedAt)
            .DistinctBy(j => j.Path, StringComparer.Ordinal);
        foreach (var job in latest)
        {
            if (job.SavedDigest is not { Length: 64 } || !job.SavedDigest.All(Uri.IsHexDigit) ||
                !Guid.TryParse(job.Request.ItemId, out var item) ||
                !Guid.TryParse(job.Request.MediaSourceId, out var source) || item != source ||
                !Path.IsPathFullyQualified(job.Root) || !Path.IsPathFullyQualified(job.Path)) continue;
            foreach (var parent in Parents(job))
            {
                if (!_byFolder.TryGetValue(parent, out var list)) _byFolder[parent] = list = [];
                list.Add(job);
            }
        }
    }

    internal static IEnumerable<string> Parents(RotationJob job)
    {
        var root = Path.TrimEndingDirectorySeparator(job.Root);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!job.Path.StartsWith(prefix, StringComparison.Ordinal) || Path.GetFullPath(job.Path) != job.Path) yield break;
        for (var parent = Path.GetDirectoryName(job.Path); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            yield return parent;
            if (parent == root) break;
        }
    }

    internal IEnumerable<RotationJob> Candidates(Guid user, string path) => Candidates(path).Where(j => j.UserId == user);

    internal IEnumerable<RotationJob> Candidates(string path)
    {
        var directory = Path.TrimEndingDirectorySeparator(path);
        if (!_byFolder.TryGetValue(directory, out var entries)) return [];
        // Prefer a direct child, then the newest descendant of a container folder.
        return entries.Where(j => Path.GetDirectoryName(j.Path) == directory)
            .Concat(entries.Where(j => Path.GetDirectoryName(j.Path) != directory));
    }
}
