using Meridian.Core.IO;
using Meridian.Storage.Policies;

namespace Meridian.Storage.Services;

/// <summary>
/// Discover market data without descending into fixed-path record stores. Following a link
/// would make the same records visible again under an apparently eligible directory name.
/// </summary>
internal static class MarketDataMaintenanceFiles
{
    internal static IEnumerable<string> Enumerate(
        StorageOptions options, string directory, Func<string, bool>? migrationFilter = null, bool includeTemporary = false,
        bool includeOpenMerges = false)
    {
        var guard = new RootedPathGuard(options.RootPath);
        // Compressing or moving a file of an unfinished merge would stop the next defragmentation
        // from finding and retiring it, leaving its events stored twice. Read-only checks still see it.
        var openMerges = includeOpenMerges ? null : DefragMergePlans.OpenPaths(guard.RootPath);
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(directory));
        while (pending.TryPop(out var current))
        {
            // Only orphan discovery inspects the root's temporary work area.
            if (!MarketDataRetentionScope.IsEligibleDirectory(options, current)
                && !(includeTemporary && IsTemporary(guard.RootPath, current)))
                continue;

            guard.EnsurePath(current);
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (migrationFilter is not null && MarketDataRetentionScope.IsEligibleDirectory(options, entry))
                        yield return entry; // Migration reports a per-file refusal, preserving safe siblings.
                }
                else if (attributes.HasFlag(FileAttributes.Directory))
                    pending.Push(entry);
                else if (openMerges?.Contains(Path.GetFullPath(entry)) == true)
                    continue;
                else if (migrationFilter is null || migrationFilter(entry))
                    yield return entry;
            }
        }
    }

    private static bool IsTemporary(string root, string directory)
    {
        var relative = Path.GetRelativePath(root, directory);
        return relative.Equals("_temp", StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith("_temp" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
