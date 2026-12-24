using System.Globalization;
using Meridian.Contracts.Domain.Enums;
using Meridian.Storage.Policies;

namespace Meridian.Storage.Lifecycle;

/// <summary>Well-known locations of lifecycle state under the storage root.</summary>
public static class MarketDataLifecyclePaths
{
    /// <summary>
    /// System directory for lifecycle state. The leading underscore keeps it out of market-data
    /// retention and out of the disposition preview.
    /// </summary>
    public const string DirectoryName = "_lifecycle";

    /// <summary>Append-only disposition receipts written by the retention sweep.</summary>
    public static string DispositionReceiptsPath(string storageRoot) =>
        Path.Combine(Path.GetFullPath(storageRoot), DirectoryName, "market-data-disposition-receipts.jsonl");

    /// <summary>Append-only receipts for market-data files moved or copied between storage tiers.</summary>
    public static string TierTransitionReceiptsPath(string storageRoot) =>
        Path.Combine(Path.GetFullPath(storageRoot), DirectoryName, "market-data-tier-transitions.jsonl");

    /// <summary>Append-only receipts for archived partitions copied back to their original location.</summary>
    public static string ArchiveRetrievalReceiptsPath(string storageRoot) =>
        Path.Combine(Path.GetFullPath(storageRoot), DirectoryName, "market-data-archive-retrievals.jsonl");
}

/// <summary>
/// What a stored market-data partition covers: the symbol, event type and the calendar period of
/// its observations, as identified from its storage path. Any part may be unknown.
/// </summary>
public sealed record MarketDataPartitionScope(
    string? Symbol,
    string? EventType,
    DateOnly? PeriodStart,
    DateOnly? PeriodEnd)
{
    /// <summary>True when the symbol and the full observation period are known.</summary>
    public bool IsIdentified => Symbol is not null && PeriodStart is not null && PeriodEnd is not null;

    /// <summary>
    /// Identifies a partition from its path using the configured naming convention and date
    /// partitioning. Returns an unidentified scope when the path does not carry the information.
    /// </summary>
    public static MarketDataPartitionScope FromPath(StorageOptions options, JsonlStoragePolicy policy, string fullPath)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policy);

        if (fullPath.EndsWith(ParquetDayFileExtension, StringComparison.OrdinalIgnoreCase))
            return FromParquetDayPath(options, policy, fullPath);

        // A partition moved into a storage tier (root/warm/AAPL/...) keeps the identity it had in the
        // root layout: parse the path inside the tier, not the tier folder as if it were a symbol.
        var location = MarketDataStorageLocation.Resolve(options, fullPath);
        // The parser recognizes the configured root verbatim. A discovery walk returns
        // absolute paths even for a relative root. Validate the layout before extracting
        // symbols so a parent directory or old tier cannot masquerade as the instrument.
        var parts = location.TierRelativePath.Split('/');
        var expected = options.NamingConvention switch
        {
            FileNamingConvention.Flat => 1,
            FileNamingConvention.ByDate when options.DatePartition == DatePartition.None => 2,
            FileNamingConvention.BySymbol or FileNamingConvention.ByDate or FileNamingConvention.ByType => 3,
            FileNamingConvention.BySource or FileNamingConvention.ByAssetClass => 4,
            FileNamingConvention.Hierarchical => 5,
            FileNamingConvention.Canonical => 6,
            _ => 0
        };
        if (parts.Length != expected || parts.Any(part => part is "" or "." or ".."))
            return new MarketDataPartitionScope(null, null, null, null);
        var parseRoot = string.IsNullOrWhiteSpace(options.RootPath) ? "data" : options.RootPath;
        var parsePath = Path.Combine(parseRoot, Path.Combine(parts));

        ParsedPathMetadata? parsed;
        try
        {
            parsed = policy.TryParsePath(parsePath);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            parsed = null;
        }

        if (parsed is null || !policy.MatchesRetentionLayout(parts, parsed))
            return new MarketDataPartitionScope(null, null, null, null);

        var symbol = string.IsNullOrWhiteSpace(parsed.Symbol) || string.Equals(parsed.Symbol, "Unknown", StringComparison.Ordinal)
            ? null
            : parsed.Symbol.Trim().ToUpperInvariant();
        var eventType = string.IsNullOrWhiteSpace(parsed.EventType) || string.Equals(parsed.EventType, "Unknown", StringComparison.Ordinal)
            ? null
            : parsed.EventType.Trim();

        if (parsed.Date is not { } stamp)
            return new MarketDataPartitionScope(symbol, eventType, null, null);

        var day = DateOnly.FromDateTime(stamp.UtcDateTime);
        return options.DatePartition switch
        {
            DatePartition.Daily or DatePartition.Hourly => new MarketDataPartitionScope(symbol, eventType, day, day),
            DatePartition.Monthly => new MarketDataPartitionScope(
                symbol,
                eventType,
                new DateOnly(day.Year, day.Month, 1),
                new DateOnly(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month))),
            // An unpartitioned file can hold any period, so its date range is unknown.
            _ => new MarketDataPartitionScope(symbol, eventType, null, null)
        };
    }

    private const string ParquetDayFileExtension = ".parquet";

    /// <summary>
    /// Identifies a Parquet day file, <c>{symbol}_{type}[_vN]_{yyyyMMdd}.parquet</c>, which the
    /// Parquet sink writes in the directory the storage layout chose for that partition. The name
    /// alone does not prove the file is market data in its layout position, so the directory is
    /// checked by parsing the JSONL file the layout would write beside it: its symbol and event
    /// type must match the name, and its period must include the day. A Parquet file always holds
    /// one day, whatever the JSONL date partitioning.
    /// </summary>
    private static MarketDataPartitionScope FromParquetDayPath(StorageOptions options, JsonlStoragePolicy policy, string fullPath)
    {
        var unidentified = new MarketDataPartitionScope(null, null, null, null);
        var directory = Path.GetDirectoryName(fullPath);
        // A sealed day file's late rows go to a ".revision-NNNNNN" sibling of the same partition.
        var name = JsonlStoragePolicy.StripRevision(Path.GetFileNameWithoutExtension(fullPath));
        if (string.IsNullOrEmpty(directory) || !TryParseParquetDayName(name, out var symbolSegment, out var eventType, out var day))
            return unidentified;

        var layout = FromPath(options, policy, policy.RetentionEquivalentJsonlPath(directory, symbolSegment, eventType.ToString(), day));
        var symbol = StoragePathSegmentCodec.Decode(symbolSegment).Trim().ToUpperInvariant();
        if (layout.Symbol is null || !string.Equals(layout.Symbol, symbol, StringComparison.Ordinal)
            || !string.Equals(layout.EventType, eventType.ToString(), StringComparison.OrdinalIgnoreCase)
            || (layout.PeriodStart is { } start && day < start)
            || (layout.PeriodEnd is { } end && day > end))
        {
            return unidentified;
        }

        return new MarketDataPartitionScope(symbol, layout.EventType, day, day);
    }

    // Symbol segments are encoded, so they never contain the '_' delimiter.
    private static bool TryParseParquetDayName(string name, out string symbolSegment, out MarketEventType eventType, out DateOnly day)
    {
        symbolSegment = string.Empty;
        eventType = MarketEventType.Unknown;
        day = default;
        var tokens = name.Split('_');
        if (tokens.Length is not (3 or 4) || tokens[0].Length == 0
            || (tokens.Length == 4 && !IsSchemaVersion(tokens[2]))
            || !DateOnly.TryParseExact(tokens[^1], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)
            || !Enum.TryParse(tokens[1], ignoreCase: true, out eventType)
            || eventType == MarketEventType.Unknown || !Enum.IsDefined(eventType)
            || !string.Equals(eventType.ToString(), tokens[1], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        symbolSegment = tokens[0];
        return true;
    }

    private static bool IsSchemaVersion(string token) =>
        token.Length > 1 && token[0] == 'v' && token.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    /// <summary>
    /// True when a partition period may intersect a requested range. Unknown partition bounds are
    /// treated as unbounded so an unidentified period is never reported as outside a range.
    /// </summary>
    public static bool Overlaps(DateOnly? partitionStart, DateOnly? partitionEnd, DateOnly? rangeFrom, DateOnly? rangeTo)
    {
        var startsBeforeRangeEnds = rangeTo is null || partitionStart is null || partitionStart.Value <= rangeTo.Value;
        var endsAfterRangeStarts = rangeFrom is null || partitionEnd is null || partitionEnd.Value >= rangeFrom.Value;
        return startsBeforeRangeEnds && endsAfterRangeStarts;
    }
}

/// <summary>
/// Where a stored market-data file sits: the configured storage tier that contains it (if any), its
/// path inside that tier, and the tier-independent logical path that names the same partition in
/// every tier.
/// </summary>
/// <remarks>
/// Tier migration copies <c>{tier}/AAPL/Trade/2024-01-02.jsonl</c> to
/// <c>{next tier}/AAPL/Trade/2024-01-02.jsonl.gz</c>. Both are one logical partition,
/// <c>AAPL/Trade/2024-01-02.jsonl</c>. Every configured tier path counts, whether or not tiering is
/// currently enabled, because files a past migration moved stay in their tier folders.
/// </remarks>
public sealed record MarketDataStorageLocation(string? TierName, string TierRelativePath, string LogicalPath)
{
    private static readonly string[] CompressionSuffixes = [".gzip", ".gz", ".zst", ".lz4", ".br"];

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Resolves the tier that most specifically contains <paramref name="fullPath"/>. A file in no
    /// configured tier is located relative to the storage root with a null tier name.
    /// </summary>
    public static MarketDataStorageLocation Resolve(StorageOptions options, string fullPath)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

        var file = Path.GetFullPath(fullPath);
        string? tierName = null;
        string? tierRoot = null;
        foreach (var tier in options.Tiering?.Tiers ?? [])
        {
            if (string.IsNullOrWhiteSpace(tier.Path))
                continue;

            string candidate;
            try
            {
                candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tier.Path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (file.StartsWith(candidate + Path.DirectorySeparatorChar, PathComparison) &&
                (tierRoot is null || candidate.Length > tierRoot.Length))
            {
                tierRoot = candidate;
                tierName = tier.Name;
            }
        }

        // The storage root wins over a tier folder configured above it, so a tier path that is a
        // parent of the root never shifts the layout of files written directly under the root.
        var storageRoot = string.IsNullOrWhiteSpace(options.RootPath)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootPath));
        if (tierRoot is not null && storageRoot is not null && storageRoot.Length > tierRoot.Length &&
            file.StartsWith(storageRoot + Path.DirectorySeparatorChar, PathComparison))
        {
            tierRoot = null;
            tierName = null;
        }

        var baseRoot = tierRoot ?? storageRoot;
        var relative = (baseRoot is null ? file : Path.GetRelativePath(baseRoot, file)).Replace('\\', '/');
        return new MarketDataStorageLocation(tierName, relative, StripCompression(relative));
    }

    /// <summary>The path without a trailing compression suffix, so the plain and compressed copies match.</summary>
    public static string StripCompression(string path)
    {
        foreach (var suffix in CompressionSuffixes)
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return path[..^suffix.Length];
        }

        return path;
    }
}

/// <summary>
/// A retained record or artifact that relies on stored market data. A null symbol list means the
/// dependent read the whole stored universe; a null date bound leaves that side open.
/// </summary>
public sealed record MarketDataDependency(
    string DependencyId,
    string Kind,
    string Description,
    IReadOnlyList<string>? Symbols,
    DateOnly? From,
    DateOnly? To)
{
    /// <summary>True when the dependent may read the given partition.</summary>
    public bool Covers(MarketDataPartitionScope partition)
    {
        if (Symbols is { Count: > 0 } symbols && partition.Symbol is not null &&
            !symbols.Any(symbol => string.Equals(symbol, partition.Symbol, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return MarketDataPartitionScope.Overlaps(partition.PeriodStart, partition.PeriodEnd, From, To);
    }
}

/// <summary>Whether a dependency source could establish every dependent it is responsible for.</summary>
public enum MarketDataDependencyCoverageStatus : byte
{
    /// <summary>The source read its authoritative records completely.</summary>
    Complete,

    /// <summary>
    /// The source could not read its records. Absence of dependencies from this source is unknown,
    /// not established.
    /// </summary>
    Unavailable
}

/// <summary>What one dependency source found, and how completely.</summary>
public sealed record MarketDataDependencyScan(
    string SourceName,
    MarketDataDependencyCoverageStatus Status,
    IReadOnlyList<MarketDataDependency> Dependencies,
    string? Detail = null)
{
    public static MarketDataDependencyScan Unavailable(string sourceName, string detail) =>
        new(sourceName, MarketDataDependencyCoverageStatus.Unavailable, [], detail);
}

/// <summary>
/// Reports retained records that depend on stored market data, from the store that owns them.
/// Implementations must return <see cref="MarketDataDependencyCoverageStatus.Unavailable"/> rather
/// than an empty list when their records cannot be read.
/// </summary>
public interface IMarketDataDependencySource
{
    /// <summary>Stable name shown in coverage reports.</summary>
    string Name { get; }

    Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default);
}
