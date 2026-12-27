using Meridian.Storage.Lifecycle;

namespace Meridian.Storage.Policies;

/// <summary>
/// Excludes other owners' records from market-data maintenance and retention.
/// </summary>
/// <remarks>
/// The data root holds market data (laid out by symbol, date, type, source or asset class, so its
/// top-level directories cannot be enumerated in advance) alongside operational and financial
/// records: execution fills, ledgers, strategy promotion history, reconciliation audit, portfolio
/// snapshots and more. Those records are also <c>.jsonl</c>, so an extension filter alone let the
/// age and size sweeps delete them (data-pipeline-011). This scope keeps market-data retention out
/// of every system directory (a leading underscore or dot) and every known record store.
/// Files directly under the root remain eligible: that is where the flat naming convention writes.
/// </remarks>
public static class MarketDataRetentionScope
{
    /// <summary>
    /// Top-level directories under the data root that hold operational or financial records, not
    /// market data. Compared case-insensitively.
    /// </summary>
    public static readonly IReadOnlySet<string> ProtectedTopLevelDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "accounting",
        "artifacts",
        "bonds",
        "calibration",
        "compliance",
        "consolidated",
        "contractual-cashflow-runs",
        "envelopes",
        "execution",
        "exercise-notices",
        "explorers",
        "extensibility",
        "facts",
        "filers",
        "governance",
        "identity",
        "ledger",
        "ledgers",
        "logs",
        "operations",
        "operator-triage",
        "portfolios",
        "postgresql",
        "private-capital",
        "provider-results",
        "providers",
        "quality",
        "receipts",
        "reconciliation",
        "reference-data",
        "reporting",
        "runtime",
        "scripts",
        "security-data",
        "strategies",
        "tenants",
        "wal",
        "workstation",
        "wwwroot",
    };

    /// <summary>
    /// True when <paramref name="filePath"/> lies under <paramref name="rootPath"/> and outside
    /// every protected directory, so market-data retention may consider it.
    /// </summary>
    public static bool IsEligible(string rootPath, string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var relative = Path.GetRelativePath(Path.GetFullPath(rootPath), Path.GetFullPath(filePath));
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return false;

        var separator = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (separator < 0)
            return true;

        var topLevel = relative[..separator];
        return topLevel.Length > 0
            && topLevel[0] is not '_' and not '.'
            && !ProtectedTopLevelDirectories.Contains(topLevel);
    }

    /// <summary>
    /// Check both the physical path and the path inside the configured tier. A tier named
    /// "hot" must not turn hot/portfolios into market data, and configuring portfolios itself
    /// as a tier must not turn an owned snapshot into an unprotected file.
    /// </summary>
    public static bool IsEligible(StorageOptions options, string filePath)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsEligible(options.RootPath, filePath))
            return false;

        if (options.Tiering?.Tiers is not { Count: > 0 })
            return true;

        var location = MarketDataStorageLocation.Resolve(options, filePath);
        return location.TierName is null
            || IsEligible(options.RootPath, Path.Combine(options.RootPath, location.TierRelativePath));
    }

    /// <summary>Legacy and current event names used by the desktop retention guardrails.</summary>
    public static string? ClassifyMarketDataType(string? type) => type?.ToLowerInvariant() switch
    {
        "trade" or "trades" or "tick" or "ticks" or "historicaltrade" or "optiontrade" => "Tick",
        "bar" or "bars" or "ohlc" or "historicalbar" or "aggregatebar" => "Bar",
        "quote" or "quotes" or "bbo" or "bboquote" or "historicalquote" or "optionquote" => "Quote",
        "depth" or "l2" or "l2snapshot" => "Depth",
        _ => null
    };

    // Test a child to distinguish a protected directory from a flat file at the root.
    internal static bool IsEligibleDirectory(StorageOptions options, string directory)
        => IsEligible(options, Path.Combine(directory, "_"));
}
