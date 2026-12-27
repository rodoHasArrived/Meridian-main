using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Runs a backtest or a parameter sweep against a saved definition and keeps count of the distinct
/// variants tried, so the sweep's selection evidence discounts for them without a typed-in number.
/// </summary>
/// <remarks>
/// The research itself is unchanged: runs go through the same services as the uncounted routes.
/// The tally in <see cref="StrategyBuilderTrialLedger"/> is written only after a run produced a
/// result. When an experiment store is configured, a sweep that ran is also kept, cell by cell, in
/// <see cref="StrategyBuilderSweepExperimentStore"/> so it can be reopened; a sweep that cannot be
/// kept still returns its result, with a warning saying it was not kept. When the count cannot be
/// read the research still runs, on the runs that are known, and the response and its selection
/// evidence both say the earlier count is missing. Nothing here approves a strategy or grants
/// authority to trade.
/// </remarks>
public sealed class StrategyBuilderTrialService(
    StrategyDefinitionStore definitions,
    StrategyBuilderTrialLedger ledger,
    StrategyBuilderBacktestService backtests,
    StrategyBuilderResearchService research,
    StrategyBuilderSweepExperimentStore? experiments = null,
    TimeProvider? clock = null,
    ILogger<StrategyBuilderTrialService>? logger = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<StrategyBuilderTrialService>.Instance;

    /// <summary>Warning carried by a sweep whose earlier count could not be read.</summary>
    public const string UnreadableCountWarning =
        "The count of variants tried earlier on this definition could not be read, so the selection evidence allows only for this study's runs and the runs you declared. It understates how many were tried.";

    /// <summary>Warning carried by a sweep that ran but could not be kept as an experiment.</summary>
    public const string ExperimentNotKeptWarning =
        "The sweep ran, but it could not be kept as an experiment, so it cannot be reopened later. Its result above is complete.";

    /// <summary>Warning carried by a sweep that ran but was not kept because the definition already holds the most experiments allowed.</summary>
    public static readonly string ExperimentLimitWarning = FormattableString.Invariant(
        $"The sweep ran, but this definition already keeps {StrategyBuilderSweepExperimentStore.MaxExperimentsPerDefinition} sweep experiments, so this one was not kept and cannot be reopened later.");

    /// <summary>True when sweeps run here are kept as experiments.</summary>
    public bool RetainsExperiments => experiments is not null;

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
        if (StrategyBuilderBacktestService.ForStudy(request.Backtest) is not { Error: null } studied)
            return await research.SweepAsync(request, ct).ConfigureAwait(false);
        // The sweep measures no benchmark, so the experiment kept for it names none either.
        request = request with { Backtest = studied.Request };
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
        var withCount = counted is null || !recorded
            ? response with
            {
                Warnings = [.. response.Warnings ?? [], UnreadableCountWarning],
                Selection = response.Selection is { } selection ? selection with { EarlierCountUnreadable = true } : null
            }
            : response;

        var trials = new StrategyBuilderSweepTrialScope(
            definitionId,
            scored.Length,
            counted,
            request.PriorTrials,
            recorded,
            counted is { } earlier && recorded
                ? (int)Math.Min((long)earlier + scored.Distinct(StringComparer.Ordinal).Count(), int.MaxValue)
                : null);
        return await RetainAsync(tenantId, companyId, definitionId, request, withCount, trials, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The sweeps kept for a saved definition, newest first. Null when the scope has neither the
    /// definition nor any sweep kept for it, or when no experiment store is configured.
    /// </summary>
    public async Task<StrategyBuilderSweepExperimentList?> ListExperimentsAsync(
        string tenantId, string companyId, string definitionId, CancellationToken ct = default)
    {
        if (experiments is null || !StrategyDefinitionStore.IsValidId(definitionId))
            return null;

        var records = await experiments.ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
        if (records.IsEmpty && !await ExistsAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false))
            return null;
        return new StrategyBuilderSweepExperimentList(
            definitionId, [.. records.Experiments.Select(static experiment => experiment.Summarize())], records.Unreadable);
    }

    /// <summary>One kept sweep with every cell, or null when there is none by that identifier in the scope.</summary>
    public Task<StrategyBuilderSweepExperiment?> GetExperimentAsync(
        string tenantId, string companyId, string definitionId, string experimentId, CancellationToken ct = default) =>
        experiments is null
            ? Task.FromResult<StrategyBuilderSweepExperiment?>(null)
            : experiments.GetAsync(tenantId, companyId, definitionId, experimentId, ct);

    /// <summary>
    /// Keeps a sweep that ran. Failing to keep it never fails the sweep: the failure is logged and
    /// the response says, in a warning, that it was not kept.
    /// </summary>
    private async Task<StrategyBuilderSweepResponse> RetainAsync(
        string tenantId,
        string companyId,
        string definitionId,
        StrategyBuilderSweepRequest request,
        StrategyBuilderSweepResponse response,
        StrategyBuilderSweepTrialScope trials,
        CancellationToken ct)
    {
        if (experiments is null)
            return response;

        var createdAt = _clock.GetUtcNow();
        var experimentId = StrategyBuilderEvidenceStore.NewId(createdAt);
        try
        {
            var experiment = StrategyBuilderSweepExperimentStore.Seal(
                StrategyBuilderSweepExperiment.FromSweep(experimentId, definitionId, createdAt, request, response, trials));
            if (await experiments.AppendAsync(tenantId, companyId, experiment, ct).ConfigureAwait(false))
                return response with { ExperimentId = experimentId };

            _logger.LogWarning(
                "Sweep of strategy definition {DefinitionId} was not kept: the definition already keeps {MaxExperiments} sweep experiments",
                definitionId, StrategyBuilderSweepExperimentStore.MaxExperimentsPerDefinition);
            return response with { Warnings = [.. response.Warnings ?? [], ExperimentLimitWarning] };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Sweep of strategy definition {DefinitionId} ran but could not be kept as experiment {ExperimentId}",
                definitionId, experimentId);
            return response with { Warnings = [.. response.Warnings ?? [], ExperimentNotKeptWarning] };
        }
    }

    private async Task<bool> ExistsAsync(string tenantId, string companyId, string definitionId, CancellationToken ct) =>
        StrategyDefinitionStore.IsValidId(definitionId)
        && await definitions.GetAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false) is not null;
}
