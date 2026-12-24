using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

public sealed partial class StrategyRunReadService
{
    /// <summary>
    /// The mode of a run visible in <paramref name="scope"/>, or null when the run does not exist
    /// there. A cheap visibility check for drill-ins that compose other read models.
    /// </summary>
    public async Task<StrategyRunMode?> GetRunModeAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        return run is null ? null : MapMode(run.RunType);
    }

    /// <summary>
    /// The fill rows a run visible in <paramref name="scope"/> retained, oldest first, or null when
    /// the run does not exist there.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="GetFillsAsync(string, StrategyRunReadScope, CancellationToken)"/>, this does
    /// not withhold a paper or live run's rows because its result is summary-only: summary-only
    /// describes the run's closed-trade metrics, while each row is the run's record of one
    /// execution report. A drill-in that joins one order to its fills needs the rows, not a fill
    /// summary; an empty list means no row is retained, not that nothing filled.
    /// </remarks>
    public async Task<IReadOnlyList<RunFillEntry>?> GetRetainedFillRowsAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        return (run.Metrics?.Fills ?? [])
            .OrderBy(static fill => fill.FilledAt)
            .Select(static fill => new RunFillEntry(
                FillId: fill.FillId,
                OrderId: fill.OrderId,
                Symbol: fill.Symbol,
                FilledQuantity: fill.FilledQuantity,
                FillPrice: fill.FillPrice,
                Commission: fill.Commission,
                FilledAt: fill.FilledAt,
                AccountId: fill.AccountId))
            .ToArray();
    }
}
