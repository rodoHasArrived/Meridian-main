namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Runs a backtest or a parameter sweep against a saved definition and keeps count of the distinct
/// variants tried, so the sweep's selection evidence discounts for them without a typed-in number.
/// </summary>
/// <remarks>
/// The research itself is unchanged: runs go through the same services as the uncounted routes and
/// no result is stored. Only the tally in <see cref="StrategyBuilderTrialLedger"/> is written, and
/// only after a run produced a result. When the count cannot be read the research still runs, on
/// the runs that are known, and the response and its selection evidence both say the earlier count
/// is missing. Nothing here approves a strategy or grants authority to trade.
/// </remarks>
public sealed class StrategyBuilderTrialService(
    StrategyDefinitionStore definitions,
    StrategyBuilderTrialLedger ledger,
    StrategyBuilderBacktestService backtests,
    StrategyBuilderResearchService research)
{
    /// <summary>Warning carried by a sweep whose earlier count could not be read.</summary>
    public const string UnreadableCountWarning =
        "The count of variants tried earlier on this definition could not be read, so the selection evidence allows only for this study's runs and the runs you declared. It understates how many were tried.";

    /// <summary>What has been counted for a saved definition, or null when the scope has no such definition.</summary>
    public async Task<StrategyBuilderTrialSummary?> GetAsync(
        string tenantId, string companyId, string definitionId, CancellationToken ct = default)
    {
        if (!await ExistsAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false))
            return null;
        return await ledger.ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one backtest and counts its variant when it produced a result. Null when the scope has
    /// no such definition.
    /// </summary>
    public async Task<StrategyBuilderBacktestResponse?> BacktestAsync(
        string tenantId, string companyId, string definitionId, StrategyBuilderBacktestRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await ExistsAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false))
            return null;

        var response = await backtests.RunAsync(request, ct).ConfigureAwait(false);
        if (response.Summary is not null && request.Definition is not null)
        {
            await ledger.RecordAsync(
                tenantId, companyId, definitionId, StrategyBuilderTrialSource.Backtest,
                [StrategyBuilderTrialLedger.TrialKey(request)], ct, StrategyBuilderTrialUse.Of(request)).ConfigureAwait(false);
            response = response with
            {
                WindowUse = await ledger.ReadWindowUseAsync(
                    tenantId, companyId, definitionId, StrategyBuilderTrialUse.Of(request)!, ct).ConfigureAwait(false)
            };
        }

        return response;
    }

    /// <summary>
    /// Runs a sweep whose selection evidence allows for the variants already counted for the
    /// definition, then counts the combinations that produced a result. Null when the scope has no
    /// such definition.
    /// </summary>
    public async Task<StrategyBuilderSweepResponse?> SweepAsync(
        string tenantId, string companyId, string definitionId, StrategyBuilderSweepRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await ExistsAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false))
            return null;

        // A request the sweep will refuse is passed straight through for its own error text.
        if (StrategyBuilderResearchService.VariantRequests(request) is not { } variants)
            return await research.SweepAsync(request, ct).ConfigureAwait(false);

        var keys = variants.Select(StrategyBuilderTrialLedger.TrialKey).ToArray();
        var counted = await ledger.CountOtherTrialsAsync(
            tenantId, companyId, definitionId, new HashSet<string>(keys, StringComparer.Ordinal), ct).ConfigureAwait(false);
        var response = await research.SweepAsync(request, counted ?? 0, ct).ConfigureAwait(false);
        if (response.Runs is not { } runs)
            return response;

        // Runs come back in grid order, the order the keys were built in. A combination that
        // failed is not a trial, here or in the selection evidence.
        var scored = keys.Where((_, index) => index < runs.Count && runs[index].Summary is not null).ToArray();
        var recorded = await ledger.RecordAsync(
            tenantId, companyId, definitionId, StrategyBuilderTrialSource.Sweep, scored, ct, StrategyBuilderTrialUse.Of(request.Backtest)).ConfigureAwait(false);
        if (StrategyBuilderTrialUse.Of(request.Backtest) is { } use)
        {
            response = response with
            {
                WindowUse = await ledger.ReadWindowUseAsync(tenantId, companyId, definitionId, use, ct).ConfigureAwait(false)
            };
        }

        // The figures are still computed, from the runs that are known. The response says, in a
        // warning and on the selection evidence itself, that the earlier count was not among them,
        // so retained evidence cannot later be read as a complete allowance.
        return counted is null || !recorded
            ? response with
            {
                Warnings = [.. response.Warnings ?? [], UnreadableCountWarning],
                Selection = response.Selection is { } selection ? selection with { EarlierCountUnreadable = true } : null
            }
            : response;
    }

    private async Task<bool> ExistsAsync(string tenantId, string companyId, string definitionId, CancellationToken ct) =>
        StrategyDefinitionStore.IsValidId(definitionId)
        && await definitions.GetAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false) is not null;
}
