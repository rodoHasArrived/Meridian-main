using Meridian.Storage.Lifecycle;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Reports retained Strategy Builder research (backtests, walk-forward, cost, sweep and source
/// studies) as dependents of the stored market data it read, so retention does not dispose of data
/// a recorded result can be re-run against.
/// </summary>
/// <remarks>
/// Strategy Builder runs read <c>{root}/{SYMBOL}</c> through the backtest engine but write no
/// strategy-run history entry, so the retained-backtest source does not see them. A record's scope is
/// its definition's instrument symbols over its assumptions' <c>From</c>..<c>To</c>; a record that
/// does not name every instrument is reported as depending on every stored symbol. If any record
/// cannot be read or fails its integrity check, or the folders cannot be listed, the scan is
/// unavailable: retention then preserves every candidate rather than read unknown as absent.
/// </remarks>
public sealed class StrategyBuilderResearchMarketDataDependencySource(StrategyBuilderEvidenceStore store) : IMarketDataDependencySource
{
    public const string SourceName = "strategy-builder-research";
    public const string DependencyKind = "StrategyBuilderResearch";

    public string Name => SourceName;

    public async Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default)
    {
        StrategyBuilderRetainedEvidenceScan scan;
        try
        {
            scan = await store.ScanRetainedScopesAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return MarketDataDependencyScan.Unavailable(SourceName, $"Strategy Builder research could not be listed: {ex.Message}");
        }

        if (scan.Unreadable > 0)
        {
            return MarketDataDependencyScan.Unavailable(SourceName,
                $"{scan.Unreadable} Strategy Builder research record(s) cannot be read or fail their integrity check, so the data they read is unknown.");
        }

        var dependencies = scan.Records
            .Select(static record => new MarketDataDependency(
                $"strategy-builder-research:{record.DefinitionId}/{record.EvidenceId}",
                DependencyKind,
                $"Strategy Builder {record.Kind} research recorded {record.RecordedAt:yyyy-MM-dd} " +
                $"({(record.Symbols is null ? "all stored symbols" : string.Join(", ", record.Symbols))}, {record.From:yyyy-MM-dd} to {record.To:yyyy-MM-dd})",
                record.Symbols,
                record.From,
                record.To))
            .ToArray();
        return new MarketDataDependencyScan(SourceName, MarketDataDependencyCoverageStatus.Complete, dependencies);
    }
}
