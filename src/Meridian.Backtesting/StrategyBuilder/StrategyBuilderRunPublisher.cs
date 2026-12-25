using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;
using Microsoft.Extensions.Logging;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Adds a recorded Strategy Builder backtest to strategy history, so it can be read and compared
/// beside every other run.
/// </summary>
/// <remarks>
/// The run holds the figures the record kept and nothing else: what the record does not hold is
/// named, never filled in. Its identifier is derived from the evidence, so adding the same record
/// twice gives the same run. Before a run is written the backtest is run again on the definition and
/// assumptions it kept; a result that no longer matches, or that cannot be checked, is refused.
/// The run is research only. Its strategy identifier is one promotion always refuses, and its
/// artifact is of a kind no trading engine can load.
/// </remarks>
public sealed class StrategyBuilderRunPublisher(
    StrategyDefinitionStore definitions,
    StrategyBuilderEvidenceStore evidence,
    StrategyBuilderEvidenceService research,
    StrategyBuilderTrialLedger trials,
    StrategyArtifactRegistry artifacts,
    IStrategyRepository runs,
    ILogger<StrategyBuilderRunPublisher> logger)
{
    private const string Engine = "MeridianNative";

    private static readonly IReadOnlyList<string> NotRetained =
    [
        "The record kept the number of fills, not the fills themselves, and no daily equity curve.",
        "The largest drawdown is known as a percentage only. Sortino and Calmar ratios, profit factor, the number of losing trades, financing costs, positions, the ledger and the time the run took were not kept."
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Whether the recorded backtest can be added, with the facts to weigh first. Writes nothing.</summary>
    public async Task<StrategyBuilderPublication> GetAsync(
        string tenantId, string companyId, string definitionId, string evidenceId, CancellationToken ct = default)
    {
        var (record, facts, refusal) = await ReadAsync(tenantId, companyId, definitionId, evidenceId, ct).ConfigureAwait(false);
        if (facts is null)
            return refusal!;
        if (await FindRunAsync(tenantId, companyId, record!, ct).ConfigureAwait(false) is { } run)
            return new(StrategyBuilderPublicationStatus.Published, evidenceId, facts, run.RunId);
        return refusal ?? new(StrategyBuilderPublicationStatus.Ready, evidenceId, facts);
    }

    /// <summary>
    /// Runs the backtest again and, when the result is the one recorded, adds it to strategy history.
    /// A record already there is returned as it is.
    /// </summary>
    public async Task<StrategyBuilderPublication> PublishAsync(
        string tenantId, string companyId, string actor, string definitionId, string evidenceId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await GetAsync(tenantId, companyId, definitionId, evidenceId, ct).ConfigureAwait(false);
            if (current.Status == StrategyBuilderPublicationStatus.Published)
                return current with { AlreadyPublished = true };
            if (current.Status == StrategyBuilderPublicationStatus.NotFound || current.Facts is null)
                return current;
            // A re-run is allowed to clear an earlier difference, so only the other refusals stop here.
            if (current.Status == StrategyBuilderPublicationStatus.Blocked
                && current.Facts.Reproduction != StrategyBuilderReproductionState.Diverged)
                return current;

            var check = await research.ReproduceAsync(tenantId, companyId, actor, definitionId, evidenceId, ct).ConfigureAwait(false);
            if (check.Check is not { Outcome: StrategyBuilderReproductionOutcome.Reproduced })
            {
                return current with
                {
                    Status = StrategyBuilderPublicationStatus.Blocked,
                    Error = check.Check is { Outcome: StrategyBuilderReproductionOutcome.Diverged }
                        ? "The backtest gives a different result now, so the stored data or something else it reads has changed. Record it again, then add the new record."
                        : $"Whether the stored data still gives the recorded result could not be checked. {check.Check?.Detail ?? check.Error}"
                };
            }

            // Read again: the definition may have been saved while the backtest ran.
            var (record, facts, refusal) = await ReadAsync(tenantId, companyId, definitionId, evidenceId, ct).ConfigureAwait(false);
            if (refusal is not null || record is null || facts is null)
                return refusal ?? NotFound(evidenceId);

            var artifactId = await artifacts.RetainAsync(
                StrategyArtifact.FromComposedResearch(tenantId, companyId, definitionId, record.Definition!), ct).ConfigureAwait(false);
            var entry = BuildRun(tenantId, companyId, actor, record, facts, artifactId);
            var alreadyThere = false;
            try
            {
                await runs.RecordRunAsync(entry, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (!ct.IsCancellationRequested)
            {
                // Another process may have added the same record first. Its run stands; anything else is a failure.
                if (await FindRunAsync(tenantId, companyId, record, ct).ConfigureAwait(false) is null)
                    throw;
                alreadyThere = true;
            }

            logger.LogInformation("Strategy Builder evidence {EvidenceId} is in strategy history as run {RunId}", evidenceId, entry.RunId);
            return new(StrategyBuilderPublicationStatus.Published, evidenceId, facts, entry.RunId, AlreadyPublished: alreadyThere);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The record and its facts, or a refusal. A blocked record still carries its facts.</summary>
    private async Task<(StrategyBuilderEvidenceRecord? Record, StrategyBuilderPublicationFacts? Facts, StrategyBuilderPublication? Refusal)> ReadAsync(
        string tenantId, string companyId, string definitionId, string evidenceId, CancellationToken ct)
    {
        if (!StrategyDefinitionStore.IsValidId(definitionId) || !StrategyBuilderEvidenceStore.IsValidRecordId(evidenceId))
            return (null, null, NotFound(evidenceId));
        var records = await evidence.ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
        if (records.Evidence.FirstOrDefault(candidate => string.Equals(candidate.EvidenceId, evidenceId, StringComparison.Ordinal)) is not { } record)
            return (null, null, NotFound(evidenceId));
        if (record is not { Kind: StrategyBuilderEvidenceKind.Backtest, Backtest: { } backtest, Definition: { } definition })
        {
            return (record, null, new(StrategyBuilderPublicationStatus.Blocked, evidenceId,
                Error: "Only a recorded backtest can be added to strategy history."));
        }

        var latest = records.Checks.FirstOrDefault(check => string.Equals(check.EvidenceId, evidenceId, StringComparison.Ordinal)
            && check.Outcome is StrategyBuilderReproductionOutcome.Reproduced or StrategyBuilderReproductionOutcome.Diverged);
        var assumptions = record.Assumptions;
        var counted = await trials.ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
        var facts = new StrategyBuilderPublicationFacts(
            DescribeDataset(assumptions, backtest.DatasetIdentity),
            backtest.DatasetIdentity,
            assumptions.From,
            assumptions.To,
            StrategyBuilderTrialUse.Of(assumptions with { Definition = definition })!.Symbols,
            backtest.Summary.InitialCapital,
            assumptions.SlippageBasisPoints,
            assumptions.CommissionPerShare,
            assumptions.CommissionMinimum,
            assumptions.CorporateActions,
            backtest.Summary.FillCount,
            counted.DistinctTrials,
            DescribeAgreement(record, records.Evidence),
            latest?.Outcome switch
            {
                StrategyBuilderReproductionOutcome.Reproduced => StrategyBuilderReproductionState.Reproduced,
                StrategyBuilderReproductionOutcome.Diverged => StrategyBuilderReproductionState.Diverged,
                _ => StrategyBuilderReproductionState.NotRunAgain
            },
            latest?.CheckedAt,
            NotRetained,
            StrategyRunEntry.ResearchOnlyReason);

        var saved = await definitions.GetAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false);
        var error = saved is null
            ? "The definition this backtest was run on is no longer saved."
            : !string.Equals(StrategyDefinitionStore.ComputeEconomicFingerprint(saved.Definition), record.EconomicFingerprint, StringComparison.Ordinal)
                ? "The saved definition has changed since this backtest was recorded. Record a backtest of the saved revision, then add that."
                : facts.Reproduction == StrategyBuilderReproductionState.Diverged
                    ? "The latest re-run gave a different result, so the stored data or something else it reads has changed. Record the backtest again, then add the new record."
                    : null;
        return (record, facts, error is null
            ? null
            : new(StrategyBuilderPublicationStatus.Blocked, evidenceId, facts, Error: error));
    }

    private async Task<StrategyRunEntry?> FindRunAsync(
        string tenantId, string companyId, StrategyBuilderEvidenceRecord record, CancellationToken ct)
    {
        var run = await runs.GetRunByIdAsync(RunId(tenantId, companyId, record), ct).ConfigureAwait(false);
        return run?.ParameterSet is { } parameters
            && parameters.GetValueOrDefault(DesignerStrategyVersion.TenantKey) == tenantId
            && parameters.GetValueOrDefault(DesignerStrategyVersion.CompanyKey) == companyId
            && parameters.GetValueOrDefault(StrategyBuilderRunParameters.EvidenceId) == record.EvidenceId
                ? run : null;
    }

    private static string RunId(string tenantId, string companyId, StrategyBuilderEvidenceRecord record) =>
        "builder-" + Sha256Digest.ComputeUtf8(
            $"{StrategyDefinitionStore.ScopeKey(tenantId, companyId)}|{record.DefinitionId}|{record.EvidenceId}")[..32];

    private StrategyRunEntry BuildRun(
        string tenantId, string companyId, string actor, StrategyBuilderEvidenceRecord record,
        StrategyBuilderPublicationFacts facts, string artifactId)
    {
        var definition = record.Definition!;
        var assumptions = record.Assumptions;
        var backtest = record.Backtest!;
        var request = StrategyBuilderBacktestService.EngineRequest(assumptions, facts.Symbols, evidence.StorageRoot, [], []);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DesignerStrategyVersion.TenantKey] = tenantId,
            [DesignerStrategyVersion.CompanyKey] = companyId,
            [StrategyBuilderRunParameters.DefinitionId] = record.DefinitionId,
            [StrategyBuilderRunParameters.DefinitionRevision] = record.DefinitionRevision,
            [StrategyBuilderRunParameters.EconomicFingerprint] = record.EconomicFingerprint,
            [StrategyBuilderRunParameters.EvidenceId] = record.EvidenceId,
            [StrategyBuilderRunParameters.OutcomeFingerprint] = backtest.OutcomeFingerprint,
            [StrategyBuilderRunParameters.AssumptionsSha256] = Sha256Digest.ComputeUtf8(Canonical(assumptions)),
            ["from"] = assumptions.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["to"] = assumptions.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["symbols"] = string.Join(',', facts.Symbols),
            ["initialCash"] = assumptions.InitialCash.ToString(CultureInfo.InvariantCulture)
        };
        foreach (var (name, value) in definition.Parameters)
            parameters[$"parameter.{name}"] = value.ToString("R", CultureInfo.InvariantCulture);

        var entry = StrategyRunEntry.Start(
            StrategyArtifact.FromComposedResearch(tenantId, companyId, record.DefinitionId, definition).StrategyId,
            string.IsNullOrWhiteSpace(definition.Name) ? record.DefinitionId : definition.Name,
            RunType.Backtest,
            RunId(tenantId, companyId, record),
            datasetReference: facts.Dataset,
            engine: Engine,
            parameterSet: parameters) with
        {
            StartedAt = record.RecordedAt,
            // The record keeps no positions or journal, so the run does not claim either.
            PortfolioId = null,
            LedgerReference = null,
            ActorId = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
            CorrelationId = record.EvidenceId,
            ExecutionRealism = request.ToRealismDescriptor(),
            DatasetIdentity = Sha256Digest.IsCanonical(backtest.DatasetIdentity) ? backtest.DatasetIdentity : null
        };
        entry = entry.WithStrategyArtifact(artifactId);

        return entry.Complete(BuildResult(record, backtest, request, facts)) with
        {
            EndedAt = record.RecordedAt,
            Reason = "Recorded Strategy Builder backtest added to strategy history.",
            OutputMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["retainedDetail"] = "summary",
                [StrategyRunEntry.RetainedFillCountMetadataKey] = backtest.Summary.FillCount.ToString(CultureInfo.InvariantCulture),
                ["strategyBuilderTrialCount"] = facts.TrialCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                ["strategyBuilderProviderAgreement"] = facts.ProviderAgreement,
                ["strategyBuilderReproduction"] = facts.Reproduction.ToString(),
                ["strategyBuilderReproductionCheckedAt"] = facts.ReproductionCheckedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "never"
            }
        };
    }

    private static BacktestResult BuildResult(
        StrategyBuilderEvidenceRecord record, StrategyBuilderBacktestEvidence backtest, BacktestRequest request, StrategyBuilderPublicationFacts facts)
    {
        var summary = backtest.Summary;
        // Values the record does not hold keep the result type's own placeholders. The read models
        // withhold them for this kind of run, and the coverage notes name them.
        var metrics = new BacktestMetrics(
            summary.InitialCapital, summary.FinalEquity, GrossPnl: summary.NetPnl + summary.TotalCommissions, summary.NetPnl,
            summary.TotalReturn, summary.AnnualizedReturn, summary.SharpeRatio ?? 0d, SortinoRatio: double.NaN, CalmarRatio: 0d,
            MaxDrawdown: 0m, summary.MaxDrawdownPercent, MaxDrawdownRecoveryDays: 0, ProfitFactor: double.NaN,
            summary.WinRate ?? double.NaN, summary.TotalTrades,
            WinningTrades: summary.WinRate is { } rate ? (int)Math.Round(rate * summary.TotalTrades, MidpointRounding.AwayFromZero) : 0,
            LosingTrades: 0, summary.TotalCommissions, TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: double.NaN,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        IEnumerable<string> notes =
        [
            "This run is a copy of a recorded Strategy Builder backtest.",
            .. facts.NotRetained,
            .. record.Warnings,
            .. (backtest.BiasWarnings ?? []).Select(static item => item.Title)
        ];
        return new BacktestResult(
            request, facts.Symbols.ToHashSet(StringComparer.OrdinalIgnoreCase), [], [], [], metrics, new Meridian.Ledger.Ledger(),
            TimeSpan.Zero, TotalEventsProcessed: 0,
            EngineMetadata: new BacktestEngineMetadata(Engine, record.EvidenceId, BacktestResultKinds.SummaryOnly,
                [.. notes.Distinct(StringComparer.Ordinal)])
            {
                ImportedMetrics = new ImportedMetricCoverage(true, true, summary.SharpeRatio is not null),
                FinancingCoverageStatus = BacktestFinancingCoverageStatuses.Unavailable
            })
        {
            ProviderProvenance = ResearchProviderProvenance.Create(
                request, record.RecordedAt, record.RecordedAt, datasetIdentity: backtest.DatasetIdentity)
        };
    }

    private static string DescribeDataset(StrategyBuilderBacktestRequest assumptions, string? datasetIdentity)
    {
        if (!string.IsNullOrWhiteSpace(assumptions.WorkingSetId))
        {
            return datasetIdentity is null
                ? $"Sealed working set {assumptions.WorkingSetId.Trim()} (its content identity was not kept with the record)"
                : $"Sealed working set {assumptions.WorkingSetId.Trim()}";
        }

        return assumptions.BarSources is { Count: > 0 } sources
            ? $"Stored daily bars from {string.Join(", ", sources)}, not sealed"
            : "Stored daily bars from every source, not sealed";
    }

    /// <summary>The newest source comparison of the same rules with the same settings, in words.</summary>
    private static string DescribeAgreement(StrategyBuilderEvidenceRecord record, IReadOnlyList<StrategyBuilderEvidenceRecord> all)
    {
        var settings = Canonical(record.Assumptions with { BarSources = null });
        var study = all.FirstOrDefault(candidate => candidate.SourceAgreement is not null
            && string.Equals(candidate.EconomicFingerprint, record.EconomicFingerprint, StringComparison.Ordinal)
            && string.Equals(Canonical(candidate.Assumptions with { BarSources = null }), settings, StringComparison.Ordinal))?.SourceAgreement;
        if (study is null)
            return "Not established: no comparison of data sources is recorded with these settings.";
        if (study.Comparisons.Count == 0)
            return "Not established: fewer than two data sources could be compared.";

        var differing = study.Comparisons.Where(static pair => pair.Agreement != StrategyBuilderProviderAgreement.Identical)
            .Select(static pair => $"{pair.First} and {pair.Second}").ToArray();
        var left = study.UncomparedSources() is { Count: > 0 } uncompared ? $" Not compared: {string.Join(", ", uncompared)}." : "";
        return (differing.Length == 0
            ? $"The compared sources give the same trades and result: {string.Join(", ", study.Sources.Select(static source => source.Source))}."
            : $"The result depends on the source: {string.Join("; ", differing)} differ.") + left;
    }

    private static string Canonical(StrategyBuilderBacktestRequest assumptions) => JsonSerializer.Serialize(
        assumptions with { Definition = null, IncludeDailySeries = false, RegimeSeries = null },
        StrategyBuilderJsonContext.Default.StrategyBuilderBacktestRequest);

    private static StrategyBuilderPublication NotFound(string evidenceId) =>
        new(StrategyBuilderPublicationStatus.NotFound, evidenceId, Error: "The recorded backtest was not found.");
}
