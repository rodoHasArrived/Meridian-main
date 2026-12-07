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

        ParsedPathMetadata? parsed;
        try
        {
            parsed = policy.TryParsePath(fullPath);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            parsed = null;
        }

        if (parsed is null)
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
