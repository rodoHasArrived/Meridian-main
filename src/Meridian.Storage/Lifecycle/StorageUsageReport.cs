using Meridian.Storage.Policies;

namespace Meridian.Storage.Lifecycle;

/// <summary>
/// What kind of information a stored file holds, decided by where it is stored. Different classes
/// have different owners and retention rules, so their space is reported separately.
/// </summary>
public enum StoredInformationClass : byte
{
    /// <summary>Market-data partitions (JSONL in any compression, or Parquet) that market-data retention governs.</summary>
    MarketData,

    /// <summary>Operational and financial records (ledgers, execution, reconciliation, portfolios, ...). Never market-data retention's to delete.</summary>
    FinancialAndOperationalRecords,

    /// <summary>Lifecycle evidence under <c>_lifecycle</c>: holds, receipts, research working-set manifests.</summary>
    LifecycleEvidence,

    /// <summary>Write-ahead logs that protect writes not yet committed to their partitions.</summary>
    WriteAheadLog,

    /// <summary>Other system directories (a leading underscore or dot), such as catalogs, dedup state and temporary files.</summary>
    SystemState,

    /// <summary>Files in the market-data area that are not partitions: checksum sidecars, staging and lock files, other formats.</summary>
    Unclassified
}

/// <summary>Bytes and files in one group.</summary>
public sealed record StorageUsageBucket(string Name, long Bytes, int Files);

/// <summary>Usage of one information class, with its largest contributors.</summary>
public sealed record StorageUsageClass(
    StoredInformationClass InformationClass,
    string Description,
    long Bytes,
    int Files,
    IReadOnlyList<StorageUsageBucket> Contributors);

/// <summary>Market-data usage by tier, event type and age, and partitions held in more than one tier.</summary>
/// <param name="LogicalPartitions">Distinct tier-independent partitions (<see cref="MarketDataStorageLocation.LogicalPath"/>).</param>
/// <param name="MultiTierPartitions">Logical partitions with a file in more than one place.</param>
/// <param name="AdditionalCopyBytes">Bytes of every copy beyond the largest per multi-tier partition. These copies are not shown to be equal; tier receipts and the archive integrity check say whether they are.</param>
public sealed record MarketDataUsage(
    int LogicalPartitions,
    int MultiTierPartitions,
    long AdditionalCopyBytes,
    IReadOnlyList<StorageUsageBucket> ByTier,
    IReadOnlyList<StorageUsageBucket> ByEventType,
    IReadOnlyList<StorageUsageBucket> ByAge,
    IReadOnlyList<string> MultiTierExamples);

/// <summary>Read-only measurement of stored information by class.</summary>
public sealed record StorageUsageReport(
    DateTimeOffset MeasuredAtUtc,
    long TotalBytes,
    int TotalFiles,
    bool Truncated,
    IReadOnlyList<StorageUsageClass> Classes,
    MarketDataUsage MarketData,
    IReadOnlyList<string> Limitations);

/// <summary>
/// Measures how much space each class of stored information uses under the storage root and every
/// configured tier. Read-only: it lists file sizes and changes nothing.
/// </summary>
public sealed class StorageUsageReporter
{
    /// <summary>Most files one measurement visits before it stops and reports itself truncated.</summary>
    public const int MaxFiles = 2_000_000;

    private const int MaxContributors = 12;
    private const int MaxExamples = 20;

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly (string Name, int MaxDays)[] AgeBands =
    [
        ("Under 7 days", 7),
        ("7 to 90 days", 90),
        ("90 days to 1 year", 365),
        ("Over 1 year", int.MaxValue)
    ];

    private readonly StorageOptions _options;
    private readonly TimeProvider _time;
    private readonly int _maxFiles;

    public StorageUsageReporter(StorageOptions options, TimeProvider? timeProvider = null)
        : this(options, timeProvider, MaxFiles)
    {
    }

    internal StorageUsageReporter(StorageOptions options, TimeProvider? timeProvider, int maxFiles)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.RootPath);
        _options = options;
        _time = timeProvider ?? TimeProvider.System;
        _maxFiles = maxFiles;
    }

    public Task<StorageUsageReport> MeasureAsync(CancellationToken ct = default) => Task.Run(() => Measure(ct), ct);

    private StorageUsageReport Measure(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.RootPath));
        var policy = new JsonlStoragePolicy(_options);

        var classes = Enum.GetValues<StoredInformationClass>().ToDictionary(static c => c, static _ => new Accumulator());
        var byTier = new Accumulator();
        var byEventType = new Accumulator();
        var byAge = new Accumulator();
        var partitions = new Dictionary<string, List<long>>(PathComparer);
        var visited = new HashSet<string>(PathComparer);
        var truncated = false;
        long total = 0;
        var files = 0;

        // The root first, then each configured tier that lies outside it.
        var roots = new List<string> { root };
        foreach (var tier in _options.Tiering?.Tiers ?? [])
        {
            if (string.IsNullOrWhiteSpace(tier.Path))
                continue;
            var tierRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tier.Path));
            if (!tierRoot.StartsWith(root + Path.DirectorySeparatorChar, PathComparison) && !PathComparer.Equals(tierRoot, root))
            {
                roots.Add(tierRoot);
            }
        }

        foreach (var scanRoot in roots)
        {
            if (!Directory.Exists(scanRoot))
                continue;
            foreach (var path in Directory.EnumerateFiles(scanRoot, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                ct.ThrowIfCancellationRequested();
                if (files >= _maxFiles)
                {
                    truncated = true;
                    break;
                }

                if (!visited.Add(path))
                    continue;

                FileInfo info;
                long length;
                try
                {
                    info = new FileInfo(path);
                    length = info.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                files++;
                total += length;
                var (informationClass, contributor) = Classify(root, scanRoot, path);
                classes[informationClass].Add(contributor, length);

                if (informationClass != StoredInformationClass.MarketData)
                    continue;

                var location = MarketDataStorageLocation.Resolve(_options, path);
                byTier.Add(location.TierName ?? "Not in a configured tier", length);
                var scope = MarketDataPartitionScope.FromPath(_options, policy, path);
                byEventType.Add(scope.EventType ?? "Event type not in path", length);
                var ageDays = (now.UtcDateTime - info.LastWriteTimeUtc).TotalDays;
                byAge.Add(AgeBands.First(band => ageDays < band.MaxDays).Name, length);

                if (!partitions.TryGetValue(location.LogicalPath, out var copies))
                    partitions[location.LogicalPath] = copies = new List<long>(1);
                copies.Add(length);
            }

            if (truncated)
                break;
        }

        var multiTier = partitions.Where(static pair => pair.Value.Count > 1).ToArray();
        var marketData = new MarketDataUsage(
            partitions.Count,
            multiTier.Length,
            multiTier.Sum(static pair => pair.Value.Sum() - pair.Value.Max()),
            byTier.Top(int.MaxValue),
            byEventType.Top(MaxContributors),
            AgeBands.Select(band => byAge.Get(band.Name)).ToArray(),
            multiTier.Select(static pair => pair.Key).Order(StringComparer.Ordinal).Take(MaxExamples).ToArray());

        var limitations = new List<string>
        {
            "Read-only: file sizes were listed; nothing was opened, moved or deleted.",
            "Sizes are file lengths on disk as stored (compressed where compressed), not allocated blocks or decompressed sizes.",
            "Information class is decided by where a file is stored (record-store and system directories, configured tiers), not by reading its contents.",
            "A partition in more than one tier is counted once in logical partitions; its other copies are reported as additional copy bytes. Whether those copies are equal is shown by tier receipts and the archive integrity check, not by this measurement.",
            "Age is the time since each file was last written, not the period its observations cover."
        };
        if (truncated)
            limitations.Add($"Measurement stopped after {_maxFiles:N0} files; totals are lower bounds.");

        return new StorageUsageReport(
            now,
            total,
            files,
            truncated,
            classes.Select(pair => new StorageUsageClass(pair.Key, Describe(pair.Key), pair.Value.Bytes, pair.Value.Files, pair.Value.Top(MaxContributors)))
                .OrderByDescending(static usage => usage.Bytes)
                .ThenBy(static usage => usage.InformationClass)
                .ToArray(),
            marketData,
            limitations);
    }

    private static (StoredInformationClass Class, string Contributor) Classify(string root, string scanRoot, string path)
    {
        var relative = Path.GetRelativePath(scanRoot, path);
        var separator = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        var top = separator < 0 ? null : relative[..separator];

        if (PathComparer.Equals(scanRoot, root) && top is not null)
        {
            if (string.Equals(top, MarketDataLifecyclePaths.DirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                var rest = relative[(separator + 1)..];
                var sub = rest.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
                return (StoredInformationClass.LifecycleEvidence, sub < 0 ? rest : rest[..sub]);
            }

            if (string.Equals(top, "_wal", StringComparison.OrdinalIgnoreCase) || string.Equals(top, "wal", StringComparison.OrdinalIgnoreCase))
                return (StoredInformationClass.WriteAheadLog, WriteAheadLogPart(top, relative));
            if (top[0] is '_' or '.')
                return (StoredInformationClass.SystemState, top);
            if (MarketDataRetentionScope.ProtectedTopLevelDirectories.Contains(top))
                return (StoredInformationClass.FinancialAndOperationalRecords, top);
        }

        if (IsMarketDataFile(path))
            return (StoredInformationClass.MarketData, top ?? "(root)");

        return (StoredInformationClass.Unclassified, ExtensionOf(path));
    }

    // Archived segments and events still owed to a sink have different owners' actions than live
    // segments: the first is bounded by a setting, the second needs a sink repaired.
    private static string WriteAheadLogPart(string top, string relative)
    {
        var directories = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1];
        if (directories.Contains("undelivered", StringComparer.OrdinalIgnoreCase))
            return $"{top} undelivered to a sink";
        return directories.Contains("archive", StringComparer.OrdinalIgnoreCase) ? $"{top} archive" : top;
    }

    private static bool IsMarketDataFile(string path) =>
        Meridian.Storage.Replay.JsonlArchiveFiles.IsCanonicalArchivePath(path) ||
        path.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase);

    private static string ExtensionOf(string path)
    {
        var name = Path.GetFileName(path);
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? "(no extension)" : name[dot..].ToLowerInvariant();
    }

    private static string Describe(StoredInformationClass informationClass) => informationClass switch
    {
        StoredInformationClass.MarketData => "Market-data partitions. Market-data retention governs these, subject to holds and retained dependents.",
        StoredInformationClass.FinancialAndOperationalRecords => "Ledgers, execution, reconciliation, portfolios and other records. Market-data retention never deletes these.",
        StoredInformationClass.LifecycleEvidence => "Preservation holds, disposition, tier-transition and retrieval receipts, and research working-set manifests.",
        StoredInformationClass.WriteAheadLog => "Write-ahead logs protecting writes not yet committed to their partitions, and archived segments kept under WAL archive retention.",
        StoredInformationClass.SystemState => "Catalogs, dedup state, temporary files and other system directories.",
        _ => "Files in the market-data area that are not partitions (checksum sidecars, staging, locks, other formats)."
    };

    private sealed class Accumulator
    {
        private readonly Dictionary<string, (long Bytes, int Files)> _buckets = new(StringComparer.Ordinal);

        public long Bytes { get; private set; }

        public int Files { get; private set; }

        public void Add(string name, long bytes)
        {
            Bytes += bytes;
            Files++;
            _buckets[name] = _buckets.TryGetValue(name, out var current) ? (current.Bytes + bytes, current.Files + 1) : (bytes, 1);
        }

        public StorageUsageBucket Get(string name) =>
            _buckets.TryGetValue(name, out var value) ? new StorageUsageBucket(name, value.Bytes, value.Files) : new StorageUsageBucket(name, 0, 0);

        public IReadOnlyList<StorageUsageBucket> Top(int count) => _buckets
            .OrderByDescending(static pair => pair.Value.Bytes)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Take(count)
            .Select(static pair => new StorageUsageBucket(pair.Key, pair.Value.Bytes, pair.Value.Files))
            .ToArray();
    }
}
