namespace Meridian.Storage.Policies;

/// <summary>
/// Decides which files under the shared data root market-data retention may delete.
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
}
