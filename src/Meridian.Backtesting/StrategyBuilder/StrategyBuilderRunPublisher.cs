using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Logging;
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
/// Before a run is written the backtest is run again on the definition and assumptions the record
/// kept. A result, or any figure the record states, that no longer matches, or that cannot be
/// checked, is refused. The run's figures come from that re-run, never from the stored file, and it
/// holds only what a record holds: anything else is named, never filled in. Its identifier is
/// derived from the evidence, so adding the same record twice gives the same run.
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
    private const string RecordAgain = "Record the backtest again, then add the new record.";

    private static readonly IReadOnlyList<string> NotRetained =
    [
        "The record kept the number of fills, not the fills themselves, and no daily equity curve.",
        "The largest drawdown is known as a percentage only. Sortino and Calmar ratios, profit factor, the number of losing trades, financing costs, positions, the ledger and the time the run took were not kept."
    ];

    // Held only while a run is written, never while a backtest runs.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>Whether the recorded backtest can be added, with the facts to weigh first. Writes nothing.</summary>
    public async Task<StrategyBuilderPublication> GetAsync(
        string tenantId, string companyId, string definitionId, string evidenceId, CancellationToken ct = default)
    {
        var (record, facts, refusal) = await ReadAsync(tenantId, companyId, definitionId, evidenceId, ct).ConfigureAwait(false);
        if (facts is null)
            return refusal!;
        if (await FindRunAsync(tenantId, companyId, record!, ct).ConfigureAwait(false) is { } run)
        {
            // The run stands on its own, but facts read from a record changed since are not its facts.
            return StatesRun(record!, run) && await evidence.IsUnchangedAsync(tenantId, companyId, record!, ct).ConfigureAwait(false) is not false
                ? new(StrategyBuilderPublicationStatus.Published, evidenceId, facts, run.RunId)
                : new(StrategyBuilderPublicationStatus.Published, evidenceId, RunId: run.RunId,
                    Error: "The record has changed since its backtest was added. The run in strategy history keeps the figures it was added with.");
        }

        return refusal ?? new(StrategyBuilderPublicationStatus.Ready, evidenceId, facts);
    }

    /// <summary>
    /// Runs the backtest again and, when it gives what the record states, adds it to strategy history.
    /// A record already there is returned as it is.
    /// </summary>
    public async Task<StrategyBuilderPublication> PublishAsync(
        string tenantId, string companyId, string actor, string definitionId, string evidenceId, CancellationToken ct = default)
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

        var (check, observed, warnings) = await research.RepeatAsync(tenantId, companyId, actor, definitionId, evidenceId, ct).ConfigureAwait(false);
        if (check.Check is not { Outcome: StrategyBuilderReproductionOutcome.Reproduced } || observed is null)
        {
            return current with
            {
                Status = StrategyBuilderPublicationStatus.Blocked,
                Error = check.Check is { Outcome: StrategyBuilderReproductionOutcome.Diverged } diverged
                    ? $"{diverged.Detail} {RecordAgain}"
                    : $"Whether the stored data still gives the recorded result could not be checked. {check.Check?.Detail ?? check.Error}"
            };
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Read again: the definition may have been saved, or the same record added, while the backtest ran.
            var (record, facts, refusal) = await ReadAsync(tenantId, companyId, definitionId, evidenceId, ct).ConfigureAwait(false);
            if (record is null || facts is null)
                return refusal ?? NotFound(evidenceId);
            if (await FindRunAsync(tenantId, companyId, record, ct).ConfigureAwait(false) is { } existing)
                return new(StrategyBuilderPublicationStatus.Published, evidenceId, facts, existing.RunId, AlreadyPublished: true);
            if (refusal is not null)
                return refusal;

            var artifactId = await artifacts.RetainAsync(
                StrategyArtifact.FromComposedResearch(tenantId, companyId, definitionId, record.Definition!), ct).ConfigureAwait(false);
            // A record that never kept its dataset's identity does not gain one from the re-run.
            var entry = BuildRun(tenantId, companyId, actor, record,
                observed with { DatasetIdentity = record.Backtest!.DatasetIdentity }, warnings, facts, artifactId);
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

            logger.LogInformation("Strategy Builder evidence {EvidenceId} is in strategy history as run {RunId}",
                LogSanitizer.Sanitize(evidenceId), LogSanitizer.Sanitize(entry.RunId));
            return new(StrategyBuilderPublicationStatus.Published, evidenceId, facts, entry.RunId, AlreadyPublished: alreadyThere);
        }
        finally
        {
            _writeGate.Release();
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
            await DescribeAgreementAsync(tenantId, companyId, record, records.Evidence, ct).ConfigureAwait(false),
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
        var error = await evidence.IsUnchangedAsync(tenantId, companyId, record, ct).ConfigureAwait(false) is false
            ? $"{StrategyBuilderEvidenceService.ChangedRecordReason} {RecordAgain}"
            : saved is null
            ? "The definition this backtest was run on is no longer saved."
            : !string.Equals(StrategyDefinitionStore.ComputeEconomicFingerprint(saved.Definition), record.EconomicFingerprint, StringComparison.Ordinal)
                ? "The saved definition has changed since this backtest was recorded. Record a backtest of the saved revision, then add that."
                : facts.Reproduction == StrategyBuilderReproductionState.Diverged
                    ? $"{latest!.Detail} {RecordAgain}"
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

    /// <summary>Only the publisher's exact scoped inputs and output establish a project history link.</summary>
    internal static async Task<StrategyRunEntry?> PublishedRunAsync(IStrategyRepository repository, string tenantId, string companyId,
        StrategyBuilderEvidenceRecord record, CancellationToken ct)
    {
        var id = RunId(tenantId, companyId, record);
        var run = await repository.GetRunByIdAsync(id, ct).ConfigureAwait(false);
        var artifact = StrategyArtifact.FromComposedResearch(tenantId, companyId, record.DefinitionId, record.Definition!);
        return run is { IsStrategyBuilderEvidence: true, ParameterSet: { } parameters, RunType: RunType.Backtest }
            && run.RunId == id && run.StrategyId == artifact.StrategyId && run.DatasetIdentity == record.Backtest?.DatasetIdentity
            && parameters.GetValueOrDefault(DesignerStrategyVersion.TenantKey) == tenantId
            && parameters.GetValueOrDefault(DesignerStrategyVersion.CompanyKey) == companyId
            && parameters.GetValueOrDefault(StrategyBuilderRunParameters.DefinitionId) == record.DefinitionId
            && parameters.GetValueOrDefault(StrategyBuilderRunParameters.DefinitionRevision) == record.DefinitionRevision
            && parameters.GetValueOrDefault(StrategyBuilderRunParameters.EvidenceId) == record.EvidenceId
            && parameters.GetValueOrDefault(StrategyBuilderRunParameters.AssumptionsSha256) == Sha256Digest.ComputeUtf8(Canonical(record.Assumptions))
            && run.StrategyArtifactId == artifact.ComputeId() && StatesRun(record, run) ? run : null;
    }

    /// <summary>Whether the record still states the result its run was added with.</summary>
    private static bool StatesRun(StrategyBuilderEvidenceRecord record, StrategyRunEntry run) =>
        record.Backtest is { Summary: { } summary } backtest
        && run.ParameterSet?.GetValueOrDefault(StrategyBuilderRunParameters.OutcomeFingerprint) == backtest.OutcomeFingerprint
        && run.Metrics?.Metrics is { } metrics
        && metrics.NetPnl == summary.NetPnl
        && metrics.InitialCapital == summary.InitialCapital
        && run.ObservedFillCount == summary.FillCount;

    private static string RunId(string tenantId, string companyId, StrategyBuilderEvidenceRecord record) =>
        "builder-" + Sha256Digest.ComputeUtf8(
            $"{StrategyDefinitionStore.ScopeKey(tenantId, companyId)}|{record.DefinitionId}|{record.EvidenceId}")[..32];

    private StrategyRunEntry BuildRun(
        string tenantId, string companyId, string actor, StrategyBuilderEvidenceRecord record,
        StrategyBuilderBacktestEvidence backtest, IReadOnlyList<string> warnings, StrategyBuilderPublicationFacts facts, string artifactId)
    {
        var definition = record.Definition!;
        var assumptions = record.Assumptions;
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

        return entry.Complete(BuildResult(record, backtest, warnings, request, facts)) with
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
        StrategyBuilderEvidenceRecord record, StrategyBuilderBacktestEvidence backtest, IReadOnlyList<string> warnings,
        BacktestRequest request, StrategyBuilderPublicationFacts facts)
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
            .. warnings,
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
    private async Task<string> DescribeAgreementAsync(
        string tenantId, string companyId, StrategyBuilderEvidenceRecord record, IReadOnlyList<StrategyBuilderEvidenceRecord> all, CancellationToken ct)
    {
        var settings = Canonical(record.Assumptions with { BarSources = null });
        var comparison = all.FirstOrDefault(candidate => candidate.SourceAgreement is not null
            && string.Equals(candidate.EconomicFingerprint, record.EconomicFingerprint, StringComparison.Ordinal)
            && string.Equals(Canonical(candidate.Assumptions with { BarSources = null }), settings, StringComparison.Ordinal));
        if (comparison?.SourceAgreement is not { } study)
            return "Not established: no comparison of data sources is recorded with these settings.";
        if (await evidence.IsUnchangedAsync(tenantId, companyId, comparison, ct).ConfigureAwait(false) is false)
            return "Not established: the recorded comparison of data sources has changed since it was recorded.";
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
