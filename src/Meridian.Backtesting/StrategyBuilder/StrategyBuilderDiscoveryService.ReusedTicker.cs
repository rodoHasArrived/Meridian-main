namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Stored bars are filed by ticker, and a ticker can pass from one company to another. A figure that
/// spans the change would join two unrelated price histories, so it is refused.
/// </summary>
public sealed partial class StrategyBuilderDiscoveryService
{
    private async Task<History> RefuseReusedTickerAsync(
        string symbol, StrategyBuilderInstrumentCard? card, History history, IReadOnlyList<MetricKey> needed, DateOnly asOf, CancellationToken ct)
    {
        if (!_references.IsAvailable || history.Bars.Count == 0 || needed.Count == 0)
            return history;

        // The longest history first: when one security owned the ticker throughout, one lookup is enough.
        Dictionary<int, string>? reused = null;
        foreach (var bars in needed.Select(BarsRead).Distinct().OrderDescending())
        {
            var first = history.Bars[Math.Max(0, history.Bars.Count - bars)].Date;
            if (await ReusedTickerAsync(symbol, card, first, asOf, ct).ConfigureAwait(false) is not { } reason)
                break;
            (reused ??= [])[bars] = reason;
        }

        if (reused is null)
            return history;
        return history with
        {
            ReusedTicker = reused,
            // The latest close itself may belong to the earlier owner; then no figure can use it.
            PriceProblem = history.PriceProblem ?? await ReusedTickerAsync(symbol, card, history.Bars[^1].Date, asOf, ct).ConfigureAwait(false),
            Quality = history.Quality with { Findings = [.. history.Quality.Findings, reused.Values.First()] }
        };
    }

    /// <summary>Why bars from <paramref name="first"/> on are not one security's, or null when they are or it cannot be told.</summary>
    private async Task<string?> ReusedTickerAsync(
        string symbol, StrategyBuilderInstrumentCard? card, DateOnly first, DateOnly asOf, CancellationToken ct)
    {
        if (!_references.IsAvailable)
            return null;
        var owners = await _references.CountOwnersAsync(symbol, first, asOf, ct).ConfigureAwait(false);
        if (owners is null && card?.SecurityId is { } now)
        {
            // A point-only reader: compare the two ends, as the holdings studies do.
            owners = await ResolveAsync(symbol, first, ct).ConfigureAwait(false) is { SecurityId: { } then } && then != now ? 2 : 1;
        }

        return owners > 1
            ? $"The ticker named more than one security between {first:yyyy-MM-dd} and {asOf:yyyy-MM-dd}, so its stored bars are not one security's history."
            : null;
    }

    /// <summary>How many of the latest bars a metric reads.</summary>
    private static int BarsRead(MetricKey key) => key.Metric is StrategyBuilderDiscoveryMetric.TotalReturn
        or StrategyBuilderDiscoveryMetric.AnnualizedVolatility or StrategyBuilderDiscoveryMetric.MaxDrawdown
        ? (key.Window ?? 1) + 1
        : key.Window ?? 1;
}
