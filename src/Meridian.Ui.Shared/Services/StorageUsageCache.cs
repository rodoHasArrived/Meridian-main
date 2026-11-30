using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Caches the recursive size and file count of a storage root for the storage health endpoint.
/// </summary>
/// <remarks>
/// <para>
/// <c>/api/health/storage</c> used to run <c>GetFiles("*", AllDirectories)</c> on every request,
/// materializing a <see cref="FileInfo"/> per file, and the WPF System Health page polls it every
/// five seconds. On a data root with hundreds of thousands of files that is seconds of blocking
/// I/O and tens of megabytes of allocation per call. Usage changes slowly, so one scan per root
/// is shared by concurrent callers and reused until it is older than <see cref="MaxAge"/>.
/// </para>
/// <para>
/// The scan streams entry lengths without allocating per-file objects, keeps the old behaviour of
/// counting hidden and system files, and skips entries it cannot read instead of reporting zero
/// for the whole root. When a refresh fails, the last good snapshot is returned.
/// </para>
/// </remarks>
internal sealed class StorageUsageCache
{
    /// <summary>How long a scan is reused before the next request triggers a new one.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    /// <summary>Process-wide instance used by the health endpoint.</summary>
    public static StorageUsageCache Shared { get; } = new(TimeProvider.System);

    private static readonly EnumerationOptions ScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false
    };

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    internal StorageUsageCache(TimeProvider time)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>Number of scans performed; exposed for tests.</summary>
    internal int ScanCount;

    /// <summary>
    /// Returns the usage of <paramref name="rootPath"/>, scanning only when no snapshot exists or
    /// the cached one is older than <see cref="MaxAge"/>.
    /// </summary>
    public async Task<StorageUsageSnapshot> GetAsync(string rootPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var key = Path.GetFullPath(rootPath);
        var entry = _entries.GetOrAdd(key, static _ => new Entry());

        if (IsFresh(entry.Snapshot))
            return entry.Snapshot!;

        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another caller may have refreshed while this one waited.
            if (IsFresh(entry.Snapshot))
                return entry.Snapshot!;

            try
            {
                var (bytes, files) = await Task.Run(() => Scan(key), ct).ConfigureAwait(false);
                Interlocked.Increment(ref ScanCount);
                entry.Snapshot = new StorageUsageSnapshot(bytes, files, _time.GetUtcNow());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Root removed or unreadable mid-scan: keep serving the last good snapshot.
                entry.Snapshot ??= new StorageUsageSnapshot(0, 0, _time.GetUtcNow());
            }

            return entry.Snapshot;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private bool IsFresh(StorageUsageSnapshot? snapshot)
        => snapshot is not null && _time.GetUtcNow() - snapshot.ScannedAt < MaxAge;

    private static (long Bytes, int Files) Scan(string root)
    {
        var lengths = new FileSystemEnumerable<long>(
            root,
            static (ref FileSystemEntry entry) => entry.Length,
            ScanOptions)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory
        };

        long bytes = 0;
        var files = 0;
        foreach (var length in lengths)
        {
            bytes += length;
            files++;
        }

        return (bytes, files);
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public volatile StorageUsageSnapshot? Snapshot;
    }
}

/// <summary>Recursive size and file count of a storage root at <see cref="ScannedAt"/>.</summary>
internal sealed record StorageUsageSnapshot(long TotalBytes, int FileCount, DateTimeOffset ScannedAt);
