using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using DataGranularityExtensions = Meridian.Infrastructure.Adapters.Core.DataGranularityExtensions;

namespace Meridian.Strategies.Services;

/// <summary>
/// Authoritative tenant and company scope for workstation strategy-run reads.
/// </summary>
public sealed record StrategyRunReadScope(string? TenantId, string? CompanyId);

/// <summary>
/// Provides the shared Phase 12 run browser/read model for backtest, paper, and live history.
/// </summary>
public sealed partial class StrategyRunReadService
{
    private const string ContinuityStatusHealthy = "Healthy";
    private const string ContinuityStatusWarning = "Warning";
    private const string ContinuityStatusMissing = "Missing";
    private const string ContinuityStatusUnknown = "Unknown";
    private const string LedgerCoverageStatusCovered = "Covered";
    private const string LedgerCoverageStatusMissing = "Missing";
    private const string CashFlowHealthHealthy = "Healthy";
    private const string CashFlowHealthMissing = "Missing";

    private static readonly IReadOnlyDictionary<string, string> EmptyParameters = new Dictionary<string, string>();
    private static readonly IReadOnlyDictionary<string, StrategyPromotionRecord> EmptyPromotionLookup =
        new Dictionary<string, StrategyPromotionRecord>(StringComparer.Ordinal);

    private readonly IStrategyRepository _repository;
    private readonly PortfolioReadService _portfolioReadService;
    private readonly LedgerReadService _ledgerReadService;
    private readonly IPromotionRecordStore? _promotionRecordStore;
    private readonly CashFlowProjectionService? _cashFlowProjectionService;
    private readonly IStrategyRunLedgerSource? _postedLedgerSource;

    internal PortfolioReadService PortfolioReadService => _portfolioReadService;
    internal LedgerReadService LedgerReadService => _ledgerReadService;

    public StrategyRunReadService(
        IStrategyRepository repository,
        PortfolioReadService portfolioReadService,
        LedgerReadService ledgerReadService,
        IPromotionRecordStore? promotionRecordStore = null,
        CashFlowProjectionService? cashFlowProjectionService = null,
        IStrategyRunLedgerSource? postedLedgerSource = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _portfolioReadService = portfolioReadService ?? throw new ArgumentNullException(nameof(portfolioReadService));
        _ledgerReadService = ledgerReadService ?? throw new ArgumentNullException(nameof(ledgerReadService));
        _promotionRecordStore = promotionRecordStore;
        _cashFlowProjectionService = cashFlowProjectionService;
        _postedLedgerSource = postedLedgerSource;
    }

    public Task<IReadOnlyList<StrategyRunSummary>> GetRunsAsync(
        string? strategyId = null,
        RunType? runType = null,
        CancellationToken ct = default) =>
        GetRunsCoreAsync(strategyId, runType, scope: null, ct);

    public Task<IReadOnlyList<StrategyRunSummary>> GetRunsAsync(
        string? strategyId,
        RunType? runType,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetRunsCoreAsync(strategyId, runType, scope, ct);
    }

    private async Task<IReadOnlyList<StrategyRunSummary>> GetRunsCoreAsync(
        string? strategyId,
        RunType? runType,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var repositoryQuery = new StrategyRunRepositoryQuery(
            StrategyId: string.IsNullOrWhiteSpace(strategyId) ? null : strategyId,
            RunTypes: runType.HasValue ? [runType.Value] : null,
            Limit: int.MaxValue);
        var runs = await _repository.QueryVisibleRunsAsync(
                repositoryQuery,
                ToRepositoryScope(scope),
                ct)
            .ConfigureAwait(false);
        var promotionLookup = await LoadPromotionLookupAsync(ct).ConfigureAwait(false);

        return runs
            .Where(run => scope is null ? IsVisibleWithoutScope(run) : IsVisibleToScope(run, scope))
            .Select(run => ToSummary(run, promotionLookup))
            .OrderByDescending(static run => run.StartedAt)
            .ThenBy(static run => run.RunId, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<IReadOnlyList<StrategyRunSummary>> GetRunsAsync(
        StrategyRunHistoryQuery query,
        CancellationToken ct = default) =>
        GetRunsCoreAsync(query, scope: null, ct);

    public Task<IReadOnlyList<StrategyRunSummary>> GetRunsAsync(
        StrategyRunHistoryQuery query,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetRunsCoreAsync(query, scope, ct);
    }

    private async Task<IReadOnlyList<StrategyRunSummary>> GetRunsCoreAsync(
        StrategyRunHistoryQuery query,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var requestedLimit = Math.Clamp(query.Limit, 1, 500);

        var repositoryQuery = new StrategyRunRepositoryQuery(
            StrategyId: string.IsNullOrWhiteSpace(query.StrategyId) ? null : query.StrategyId,
            RunTypes: MapModesToRunTypes(query.Modes),
            Status: query.Status,
            Limit: requestedLimit);
        var runs = await _repository.QueryVisibleRunsAsync(
                repositoryQuery,
                ToRepositoryScope(scope),
                ct)
            .ConfigureAwait(false);
        var promotionLookup = await LoadPromotionLookupAsync(ct).ConfigureAwait(false);

        return runs
            .Where(run => scope is null ? IsVisibleWithoutScope(run) : IsVisibleToScope(run, scope))
            .Take(requestedLimit)
            .Select(run => ToSummary(run, promotionLookup))
            .ToArray();
    }

    public async Task<IReadOnlyList<StrategyRunTimelineEntry>> GetMergedTimelineAsync(
        StrategyRunHistoryQuery query,
        CancellationToken ct = default)
    {
        var runs = await GetRunsAsync(query, ct).ConfigureAwait(false);
        return runs
            .Select(static run => new StrategyRunTimelineEntry(
                RunId: run.RunId,
                StrategyId: run.StrategyId,
                StrategyName: run.StrategyName,
                Mode: run.Mode,
                Status: run.Status,
                StartedAt: run.StartedAt,
                CompletedAt: run.CompletedAt,
                LastUpdatedAt: run.LastUpdatedAt,
                NetPnl: run.NetPnl,
                TotalReturn: run.TotalReturn,
                FillCount: run.FillCount))
            .ToArray();
    }

    public async Task<IReadOnlyList<StrategyRunTimelineEntry>> GetMergedTimelineAsync(
        StrategyRunHistoryQuery query,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var runs = await GetRunsAsync(query, scope, ct).ConfigureAwait(false);
        return runs
            .Select(static run => new StrategyRunTimelineEntry(
                RunId: run.RunId,
                StrategyId: run.StrategyId,
                StrategyName: run.StrategyName,
                Mode: run.Mode,
                Status: run.Status,
                StartedAt: run.StartedAt,
                CompletedAt: run.CompletedAt,
                LastUpdatedAt: run.LastUpdatedAt,
                NetPnl: run.NetPnl,
                TotalReturn: run.TotalReturn,
                FillCount: run.FillCount))
            .ToArray();
    }

    public async Task<IReadOnlyList<StrategyRunLineageTimelineEntry>> GetLineageTimelineAsync(
        StrategyRunHistoryQuery query,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var runs = await GetRunsAsync(query, ct).ConfigureAwait(false);

        return runs
            .GroupBy(static run => run.Identity?.CanonicalRunKey ?? run.RunId, StringComparer.Ordinal)
            .SelectMany(BuildLineageTimelineEntries)
            .OrderBy(static entry => entry.EventTimestamp ?? DateTimeOffset.MinValue)
            .ThenBy(static entry => entry.CanonicalRunKey, StringComparer.Ordinal)
            .ThenBy(static entry => entry.RunId, StringComparer.Ordinal)
            .ThenBy(static entry => entry.EventType)
            .ToArray();
    }

    public async Task<IReadOnlyList<StrategyRunLineageTimelineEntry>> GetLineageTimelineAsync(
        StrategyRunHistoryQuery query,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(scope);

        var runs = await GetRunsAsync(query, scope, ct).ConfigureAwait(false);

        return runs
            .GroupBy(static run => run.Identity?.CanonicalRunKey ?? run.RunId, StringComparer.Ordinal)
            .SelectMany(BuildLineageTimelineEntries)
            .OrderBy(static entry => entry.EventTimestamp ?? DateTimeOffset.MinValue)
            .ThenBy(static entry => entry.CanonicalRunKey, StringComparer.Ordinal)
            .ThenBy(static entry => entry.RunId, StringComparer.Ordinal)
            .ThenBy(static entry => entry.EventType)
            .ToArray();
    }

    public Task<StrategyRunDetail?> GetRunDetailAsync(string runId, CancellationToken ct = default) =>
        GetRunDetailCoreAsync(runId, scope: null, ct);

    public Task<StrategyRunDetail?> GetRunDetailAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetRunDetailCoreAsync(runId, scope, ct);
    }

    public async Task<bool> IsRunAccessibleAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false) is not null;
    }

    private async Task<StrategyRunDetail?> GetRunDetailCoreAsync(
        string runId,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
        {
            return null;
        }

        var promotionLookup = await LoadPromotionLookupAsync(ct).ConfigureAwait(false);
        StrategyRunEntry? promotionTargetRun = null;
        if (promotionLookup.TryGetValue(run.RunId, out var promotionDecision) &&
            !string.IsNullOrWhiteSpace(promotionDecision.TargetRunId))
        {
            promotionTargetRun = await _repository
                .GetRunByIdAsync(promotionDecision.TargetRunId, ct)
                .ConfigureAwait(false);
        }
        var portfolioTask = _portfolioReadService.BuildSummaryAsync(run, ct);
        var ledgerTask = CaptureLedgerDetailAsync();

        await Task.WhenAll(portfolioTask, ledgerTask).ConfigureAwait(false);
        var ledgerDetail = await ledgerTask.ConfigureAwait(false);

        return new StrategyRunDetail(
            Summary: ToSummary(run, promotionLookup),
            Parameters: run.ParameterSet ?? EmptyParameters,
            Portfolio: await portfolioTask.ConfigureAwait(false),
            Ledger: ledgerDetail.Summary,
            Execution: BuildExecutionSummary(run),
            Promotion: BuildPromotionSummary(run, promotionLookup),
            Governance: BuildGovernanceSummary(run),
            // PR-02: governance hooks for approval/audit/compliance seams
            GovernanceHooks: BuildGovernanceHooks(run, promotionLookup),
            BiasDisclosure: MapBiasDisclosure(run.Metrics?.BiasDisclosure))
        {
            HasSummaryOnlyResult = run.HasSummaryOnlyResult,
            ObservedFillCount = run.ObservedFillCount,
            ReplayProvenance = BuildReplayProvenance(run,
                ledgerDetail.Selection.HasAuthoritativeRunAttribution ? ledgerDetail.Selection.Ledger?.Journal ?? [] : []),
            StrategyArtifactId = run.StrategyArtifactId,
            EvidenceLoop = BuildEvidenceLoop(run),
            ProviderProvenance = run.RunType == RunType.Backtest ? run.ProviderProvenance : null,
            ExecutionAssumptions = BuildExecutionAssumptions(run),
            AcceptanceChecklist = BuildAcceptanceChecklist(run, promotionLookup, promotionTargetRun, scope)
        };

        async Task<(RunLedgerSelection Selection, LedgerSummary? Summary)> CaptureLedgerDetailAsync()
        {
            var selected = await ReadRunLedgerAsync(run, scope, ct).ConfigureAwait(false);
            var summary = await BuildRunLedgerSummaryAsync(run, scope, ct, selected).ConfigureAwait(false);
            return (selected, summary);
        }
    }

    /// <summary>
    /// Projects the run's execution-realism settings. Prefers the descriptor recorded with the run
    /// and falls back to the retained backtest request, labelling which one was used.
    /// </summary>
    internal static StrategyRunExecutionAssumptionsDto? BuildExecutionAssumptions(StrategyRunEntry run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var origin = StrategyRunExecutionAssumptionsOrigin.Recorded;
        var realism = run.ExecutionRealism;
        if (realism is null)
        {
            if (run.Metrics?.Request is null)
                return null;
            realism = run.Metrics.Request.ToRealismDescriptor();
            origin = StrategyRunExecutionAssumptionsOrigin.DerivedFromRequest;
        }

        return new StrategyRunExecutionAssumptionsDto(
            origin,
            realism.DefaultExecutionModel.ToString(),
            realism.FillTiming.ToString(),
            realism.FillConservatism.ToString(),
            realism.CommissionKind.ToString(),
            realism.CommissionRate,
            realism.CommissionMinimum,
            realism.CommissionMaximum == decimal.MaxValue ? null : realism.CommissionMaximum,
            realism.SlippageBasisPoints,
            realism.MaxParticipationRate,
            realism.MarketImpactCoefficient,
            realism.AdjustForCorporateActions,
            realism.DelistingPolicy.ToString(),
            realism.DelistingHaircutPercent,
            realism.DelistingGraceDays,
            realism.RiskFreeRate,
            realism.AnnualMarginRate,
            realism.AnnualShortRebateRate,
            ReadCostPreset(run.ParameterSet))
        {
            CommissionScheduleId = realism.CommissionScheduleId,
            CommissionScheduleVersion = realism.CommissionScheduleVersion
        };
    }

    private static CostAndFillPresetReferenceDto? ReadCostPreset(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null
            || !parameters.TryGetValue(CostAndFillPresetParameterKeys.PresetId, out var id)
            || !parameters.TryGetValue(CostAndFillPresetParameterKeys.PresetName, out var name)
            || !parameters.TryGetValue(CostAndFillPresetParameterKeys.PresetVersion, out var versionText)
            || !int.TryParse(versionText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version)
            || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || version < 1)
            return null;
        return new CostAndFillPresetReferenceDto(id, name, version);
    }

    private static StrategyRunReplayProvenanceDto? BuildReplayProvenance(StrategyRunEntry run,
        IReadOnlyList<Meridian.Ledger.JournalEntry> journals)
    {
        var warnings = BuildMarketDataWarnings(run, journals);
        var assessed = HasAssessableFills(run, journals);
        if (run.Metrics is not { EngineMetadata.InputCoverage: { } coverage })
            return !assessed ? null : new StrategyRunReplayProvenanceDto([], [], null, null)
            { DataQualityWarnings = warnings };

        var revisions = coverage.Revisions
            .Where(static row => Sha256Digest.IsCanonical(row.RevisionId) && Sha256Digest.IsCanonical(row.ContentHash))
            .Select(static row => new StrategyRunReplayRevisionDto(row.RevisionId, row.ContentHash,
                PublicReplayProviderId(row.ServingProvider), PublicReplayInstrument(row.Instrument),
                PublicReplayGranularity(row.Granularity)))
            .ToArray();
        var sourceMixHash = coverage.SourceMixHash;
        var securityInputsHash = coverage.SecurityInputsHash;
        if (sourceMixHash is null && securityInputsHash is null && revisions.Length == 0 && !assessed)
            return null;

        string? completedInputHash = null;
        if (sourceMixHash is not null || securityInputsHash is not null)
        {
            // Keep the admitted lifecycle identity stable. The completed fingerprint binds the
            // sources observed during replay, which are unavailable when a run is admitted.
            var completed = run with
            {
                ExecutionRealism = (run.ExecutionRealism ?? run.Metrics.ToResolvedRealismDescriptor()) with
                {
                    SourceMixHash = sourceMixHash ?? run.ExecutionRealism?.SourceMixHash,
                    SecurityInputsHash = securityInputsHash
                }
            };
            completedInputHash = completed.FundAccountId.HasValue
                ? StrategyRunEntry.ComputeAccountBoundInputHash(completed)
                : StrategyRunEntry.ComputeRealismBoundInputHash(completed);
        }

        var sourceMix = coverage.SourceMix?
            .GroupBy(static row => (Symbol: PublicReplayInstrument(row.Symbol), Source: PublicReplayProviderId(row.Source).ToUpperInvariant()))
            .Select(static group => new StrategyRunReplaySourceCountDto(group.Key.Symbol, group.Key.Source, group.Sum(row => row.Bars)))
            .OrderBy(static row => row.Symbol, StringComparer.Ordinal)
            .ThenBy(static row => row.Source, StringComparer.Ordinal)
            .ToArray() ?? [];
        return new StrategyRunReplayProvenanceDto(sourceMix, revisions, sourceMixHash, completedInputHash)
        {
            DataQualityWarnings = assessed ? warnings : null,
            SecurityInputsHash = securityInputsHash,
            OmittedSecurityInputs = coverage.OmittedSecurityInputs,
            SecurityInputs = coverage.SecurityInputs?.Select(row => row with { Symbol = PublicReplayInstrument(row.Symbol) }).ToArray()
        };
    }

    /// <summary>
    /// Data-quality warnings over the run's recorded fills, or null when no individual fill was
    /// retained and its market data therefore cannot be assessed.
    /// </summary>
    internal static IReadOnlyList<MarketDataQualityWarningDto>? ReadMarketDataWarnings(StrategyRunEntry run,
        IReadOnlyList<Meridian.Ledger.JournalEntry> journals) =>
        HasAssessableFills(run, journals) ? BuildMarketDataWarnings(run, journals) : null;

    private static bool HasAssessableFills(StrategyRunEntry run, IReadOnlyList<Meridian.Ledger.JournalEntry> journals) =>
        (run.Metrics?.Fills?.Count ?? 0) > 0 || journals.Any(journal => journal.Metadata.FillId.HasValue);

    internal static bool IsMeridianNative(StrategyRunEntry run) => MapEngine(run) == StrategyRunEngine.MeridianNative;

    private static IReadOnlyList<MarketDataQualityWarningDto> BuildMarketDataWarnings(StrategyRunEntry run,
        IReadOnlyList<Meridian.Ledger.JournalEntry> journals)
    {
        var observed = journals.Where(journal => journal.Metadata.FillId.HasValue)
            .GroupBy(journal => journal.Metadata.FillId!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<MarketDataInputEvidence>)group.SelectMany(journal =>
                MarketDataInputEvidenceTags.Read(journal.Metadata.Tags)).Distinct().ToArray());
        var fills = run.Metrics?.Fills ?? [];
        var expectedIds = fills.Where(fill => fill.FillId != Guid.Empty).Select(fill => fill.FillId).ToHashSet();
        var sources = expectedIds.Order().Select(id => (IReadOnlyList<MarketDataInputEvidence>?)
            observed.GetValueOrDefault(id) ?? []).ToList();
        // Join on identity: another journal's clean evidence cannot substitute for a missing fill.
        foreach (var fill in fills.Where(fill => fill.FillId == Guid.Empty))
            sources.Add([]);
        foreach (var pair in observed.Where(pair => !expectedIds.Contains(pair.Key)))
            sources.Add(pair.Key == Guid.Empty ? [] : pair.Value);
        return MarketDataInputEvidenceTags.BuildWarnings(sources);
    }

    private static string PublicReplayProviderId(string? source) =>
        string.IsNullOrWhiteSpace(source) || string.Equals(source.Trim(), MarketDataSources.Unknown, StringComparison.OrdinalIgnoreCase)
            ? MarketDataSources.Unknown
            : ProviderProvenanceLabels.ProviderId(source.Trim().ToLowerInvariant());

    private static string PublicReplayInstrument(string? symbol) =>
        ProviderProvenanceLabels.IsSymbol(symbol) ? symbol! : "Unknown symbol";

    private static string PublicReplayGranularity(string granularity) =>
        granularity is { Length: > 0 } && char.IsAsciiLetterOrDigit(granularity[0]) &&
        DataGranularityExtensions.TryParseValue(granularity, out var parsed)
            ? DataGranularityExtensions.ToConfigValue(parsed)
            : ProviderProvenanceLabels.Unknown;

    private async Task<StrategyRunEntry?> GetRunForScopeAsync(
        string runId,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var run = await _repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
        return run is null || (scope is null ? !IsVisibleWithoutScope(run) : !IsVisibleToScope(run, scope))
            ? null
            : run;
    }

    private static bool IsVisibleWithoutScope(StrategyRunEntry run)
        => StrategyRunRepositoryVisibility.IsVisible(run, scope: null);

    private static bool IsVisibleToScope(StrategyRunEntry run, StrategyRunReadScope scope)
        => StrategyRunRepositoryVisibility.IsVisible(run, ToRepositoryScope(scope));

    private static StrategyRunRepositoryScope? ToRepositoryScope(StrategyRunReadScope? scope) =>
        scope is null
            ? null
            : new StrategyRunRepositoryScope(scope.TenantId, scope.CompanyId);

    /// <summary>Projects the engine's bias-disclosure report onto the workstation DTO.</summary>
    public static BiasDisclosureDto? MapBiasDisclosure(BiasDisclosureReport? report)
    {
        if (report is null)
        {
            return null;
        }

        return new BiasDisclosureDto(
            FillTiming: report.FillTiming.ToString(),
            FillConservatism: report.FillConservatism.ToString(),
            DelistingPolicy: report.DelistingPolicy.ToString(),
            UniverseSource: report.UniverseSource,
            CorporateActionsAdjusted: report.CorporateActionsAdjusted,
            MaxSeverity: report.MaxSeverity.ToString().ToLowerInvariant(),
            Items: report.Items
                .Select(static item => new BiasDisclosureItemDto(
                    item.Code,
                    item.Severity.ToString().ToLowerInvariant(),
                    item.Title,
                    item.Detail))
                .ToArray());
    }

    private static StrategyRunEvidenceLoop? BuildEvidenceLoop(StrategyRunEntry run)
    {
        return StrategyRunEvidenceLoop.TryCreateRequired(
            run.StrategyId,
            run.OperatorAcceptanceCriteria,
            run.RetainedEvidenceReferences,
            run.AccountingRecordReferences,
            run.ApprovalReferences,
            run.PaperValidationReferences,
            run.GovernedReportReferences,
            out var evidenceLoop,
            out _)
            ? evidenceLoop
            : null;
    }

    private static IReadOnlyList<StrategyRunAcceptanceChecklistItemDto> BuildAcceptanceChecklist(
        StrategyRunEntry run,
        IReadOnlyDictionary<string, StrategyPromotionRecord> promotionLookup,
        StrategyRunEntry? promotionTargetRun,
        StrategyRunReadScope? scope)
    {
        if (run.RunType != RunType.Backtest ||
            !run.EndedAt.HasValue ||
            !StrategyRunRepositoryVisibility.IsCoveredCall(run.StrategyId))
        {
            return [];
        }

        promotionLookup.TryGetValue(run.RunId, out var decision);
        var decisionChecklist = PromotionApprovalChecklist.Normalize(decision?.ApprovalChecklist)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var isApproved = string.Equals(
            decision?.Decision,
            PromotionDecisionKinds.Approved,
            StringComparison.OrdinalIgnoreCase);
        var isRejected = string.Equals(
            decision?.Decision,
            PromotionDecisionKinds.Rejected,
            StringComparison.OrdinalIgnoreCase);
        var hasDecisionAuthority = decision is not null &&
            !string.IsNullOrWhiteSpace(decision.ApprovedBy) &&
            !string.IsNullOrWhiteSpace(decision.AuditReference) &&
            decision.PromotedAt != default;
        var hasExactDurablePaperTarget = HasExactDurablePaperTarget(
            run,
            decision,
            promotionTargetRun,
            scope);

        return PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper)
            .Select(checklistId =>
            {
                var evidenceReference = FindKeyedEvidenceReference(decision?.EvidenceReferences, checklistId);
                var hasChecklistDecision = decisionChecklist.Contains(checklistId);
                var evidenceMatchesRun = EvidenceMatchesRunReference(run, evidenceReference);
                var status = isRejected && hasDecisionAuthority
                    ? StrategyRunAcceptanceChecklistStatusDto.Rejected
                    : isApproved && hasDecisionAuthority && hasExactDurablePaperTarget && hasChecklistDecision && evidenceReference is not null && evidenceMatchesRun
                        ? StrategyRunAcceptanceChecklistStatusDto.Ready
                        : StrategyRunAcceptanceChecklistStatusDto.ReviewRequired;

                return new StrategyRunAcceptanceChecklistItemDto(
                    ChecklistId: checklistId,
                    Label: GetAcceptanceChecklistLabel(checklistId),
                    Status: status,
                    EvidenceReference: evidenceReference,
                    DecidedBy: decision?.ApprovedBy,
                    DecidedAt: decision?.PromotedAt,
                    AuditReference: decision?.AuditReference,
                    Blocker: BuildAcceptanceChecklistBlocker(
                        decision,
                        isApproved,
                        isRejected,
                        hasDecisionAuthority,
                        hasExactDurablePaperTarget,
                        hasChecklistDecision,
                        evidenceReference,
                        evidenceMatchesRun));
            })
            .ToArray();
    }

    private static bool HasExactDurablePaperTarget(
        StrategyRunEntry sourceRun,
        StrategyPromotionRecord? decision,
        StrategyRunEntry? targetRun,
        StrategyRunReadScope? scope)
    {
        if (decision is null ||
            targetRun is null ||
            scope is null ||
            decision.SourceRunType != RunType.Backtest ||
            decision.TargetRunType != RunType.Paper ||
            !string.Equals(decision.SourceRunId, sourceRun.RunId, StringComparison.Ordinal) ||
            !string.Equals(decision.StrategyId, sourceRun.StrategyId, StringComparison.Ordinal) ||
            !string.Equals(decision.TargetRunId, targetRun.RunId, StringComparison.Ordinal) ||
            targetRun.RunType != RunType.Paper ||
            !string.Equals(targetRun.ParentRunId, sourceRun.RunId, StringComparison.Ordinal) ||
            !string.Equals(targetRun.StrategyId, sourceRun.StrategyId, StringComparison.Ordinal) ||
            !StrategyRunRepositoryVisibility.TryGetRetainedScope(sourceRun, out var sourceScope) ||
            !StrategyRunRepositoryVisibility.TryGetRetainedScope(targetRun, out var targetScope) ||
            sourceScope != targetScope ||
            !StrategyRunRepositoryVisibility.TryCreateScopeKey(
                new StrategyRunRepositoryScope(scope.TenantId, scope.CompanyId),
                out var requestedScope))
        {
            return false;
        }

        return sourceScope == requestedScope;
    }

    private static string? FindKeyedEvidenceReference(
        IEnumerable<string>? evidenceReferences,
        string checklistId)
    {
        if (evidenceReferences is null)
        {
            return null;
        }

        foreach (var candidate in evidenceReferences)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var trimmed = candidate.Trim();
            var separatorIndex = trimmed.IndexOf(':', StringComparison.Ordinal);
            if (separatorIndex <= 0 || separatorIndex == trimmed.Length - 1)
            {
                continue;
            }

            var normalizedKey = PromotionApprovalChecklist.Normalize([trimmed[..separatorIndex]])
                .FirstOrDefault();
            if (string.Equals(normalizedKey, checklistId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(trimmed[(separatorIndex + 1)..]))
            {
                return trimmed;
            }
        }

        return null;
    }

    private static string GetAcceptanceChecklistLabel(string checklistId)
        => checklistId switch
        {
            PromotionApprovalChecklist.Dk1TrustPacketReviewed => "DK1 trust packet reviewed",
            PromotionApprovalChecklist.RunLineageReviewed => "Run lineage reviewed",
            PromotionApprovalChecklist.PortfolioLedgerContinuityReviewed => "Portfolio and ledger continuity reviewed",
            PromotionApprovalChecklist.RiskControlsReviewed => "Risk controls reviewed",
            _ => checklistId.Replace('_', ' ')
        };

    private static bool EvidenceMatchesRunReference(StrategyRunEntry run, string? keyedEvidenceReference)
    {
        if (keyedEvidenceReference is null)
        {
            return false;
        }

        var separatorIndex = keyedEvidenceReference.IndexOf(':', StringComparison.Ordinal);
        if (separatorIndex < 0 || separatorIndex == keyedEvidenceReference.Length - 1)
        {
            return false;
        }

        var evidenceValue = keyedEvidenceReference[(separatorIndex + 1)..].Trim();
        return run.RetainedEvidenceReferences
            .Concat(run.AccountingRecordReferences)
            .Concat(run.ApprovalReferences)
            .Concat(run.PaperValidationReferences)
            .Concat(run.GovernedReportReferences)
            .Any(reference => string.Equals(reference?.Trim(), evidenceValue, StringComparison.OrdinalIgnoreCase));
    }

    private static string? BuildAcceptanceChecklistBlocker(
        StrategyPromotionRecord? decision,
        bool isApproved,
        bool isRejected,
        bool hasDecisionAuthority,
        bool hasExactDurablePaperTarget,
        bool hasChecklistDecision,
        string? evidenceReference,
        bool evidenceMatchesRun)
    {
        if (decision is null)
        {
            return "No durable promotion decision has been recorded.";
        }

        if (!hasDecisionAuthority)
        {
            return "The durable decision is missing its operator, decision time, or audit authority.";
        }

        if (isRejected)
        {
            return string.IsNullOrWhiteSpace(decision.ApprovalReason)
                ? "The durable promotion decision rejected this promotion."
                : decision.ApprovalReason;
        }

        if (!isApproved)
        {
            return $"The durable promotion decision '{decision.Decision}' is not an approval.";
        }

        if (!hasExactDurablePaperTarget)
        {
            return "The durable approval does not resolve to its exact tenant/company-scoped Paper child run.";
        }

        if (!hasChecklistDecision && evidenceReference is null)
        {
            return "The durable approval is missing both this checklist id and its keyed evidence reference.";
        }

        if (!hasChecklistDecision)
        {
            return "The durable approval is missing this canonical checklist id.";
        }

        if (evidenceReference is not null && !evidenceMatchesRun)
        {
            return "The keyed evidence value does not match any retained reference on the source run.";
        }

        return evidenceReference is null
            ? "The durable approval is missing a keyed evidence reference for this checklist id."
            : null;
    }

    // ── PR-02: mode-filtered and active-run queries ──────────────────────────

    /// <summary>
    /// Returns all runs currently in a <see cref="StrategyRunStatus.Running"/> or
    /// <see cref="StrategyRunStatus.Paused"/> state, ordered most-recently-updated first.
    /// Used by workspace shell tiles and summary stats to surface active run counts.
    /// </summary>
    public async Task<IReadOnlyList<StrategyRunSummary>> GetActiveRunsAsync(CancellationToken ct = default)
    {
        var query = new StrategyRunHistoryQuery(
            Modes: null,
            Status: null,
            Limit: 500);
        var all = await GetRunsAsync(query, ct).ConfigureAwait(false);
        return all
            .Where(static run => run.Status is StrategyRunStatus.Running or StrategyRunStatus.Paused)
            .OrderByDescending(static run => run.LastUpdatedAt)
            .ToArray();
    }

    /// <summary>
    /// Returns runs filtered to a single <paramref name="mode"/>, ordered most-recently-started first.
    /// Used by research/trading surfaces that display only backtest, paper, or live rows.
    /// </summary>
    public async Task<IReadOnlyList<StrategyRunSummary>> GetRunsByModeAsync(
        StrategyRunMode mode,
        int limit = 50,
        CancellationToken ct = default)
    {
        var query = new StrategyRunHistoryQuery(
            Modes: [mode],
            Status: null,
            Limit: Math.Clamp(limit, 1, 500));
        return await GetRunsAsync(query, ct).ConfigureAwait(false);
    }

    /// <summary>Returns retained source evidence only after the same tenant/company visibility check as other run reads.</summary>
    public async Task<BacktestResult?> GetRetainedResultAsync(string runId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        return run?.Metrics;
    }

    public Task<LedgerSummary?> GetLedgerSummaryAsync(string runId, CancellationToken ct = default) =>
        GetLedgerSummaryCoreAsync(runId, scope: null, asOf: null, ct);

    public Task<LedgerSummary?> GetLedgerSummaryAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetLedgerSummaryCoreAsync(runId, scope, asOf: null, ct);
    }

    /// <summary>Reads retained postings on or before the inclusive economic timestamp.</summary>
    public Task<LedgerSummary?> GetLedgerSummaryAsync(string runId, DateTimeOffset asOf, CancellationToken ct = default) =>
        GetLedgerSummaryCoreAsync(runId, scope: null, asOf, ct);

    public Task<LedgerSummary?> GetLedgerSummaryAsync(
        string runId,
        DateTimeOffset asOf,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetLedgerSummaryCoreAsync(runId, scope, asOf, ct);
    }

    private async Task<LedgerSummary?> GetLedgerSummaryCoreAsync(
        string runId,
        StrategyRunReadScope? scope,
        DateTimeOffset? asOf,
        CancellationToken ct)
    {
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;
        var selected = await ReadRunLedgerAsync(run, scope, ct, asOf).ConfigureAwait(false);
        var ledger = selected.Ledger;
        if (ledger is null)
            return null;
        var summary = asOf.HasValue
            ? await _ledgerReadService.BuildSummaryAsync(run, asOf.Value, ct, ledger, selected.PostingChart).ConfigureAwait(false)
            : await _ledgerReadService.BuildSummaryAsync(run, ct, ledger, selected.PostingChart).ConfigureAwait(false);
        return ApplyLedgerSelectionCoverage(summary, selected);
    }

    public Task<IReadOnlyList<StrategyRunComparison>> CompareRunsAsync(
        IEnumerable<string> runIds,
        CancellationToken ct = default) =>
        CompareRunsCoreAsync(runIds, scope: null, ct);

    public Task<IReadOnlyList<StrategyRunComparison>> CompareRunsAsync(
        IEnumerable<string> runIds,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return CompareRunsCoreAsync(runIds, scope, ct);
    }

    private async Task<IReadOnlyList<StrategyRunComparison>> CompareRunsCoreAsync(
        IEnumerable<string> runIds,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runIds);

        var selectedIds = new HashSet<string>(
            runIds.Where(static id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.Ordinal);
        if (selectedIds.Count == 0)
        {
            return Array.Empty<StrategyRunComparison>();
        }

        var runs = await _repository.GetRunsByIdsAsync(selectedIds, ct).ConfigureAwait(false);
        var promotionLookup = await LoadPromotionLookupAsync(ct).ConfigureAwait(false);
        var results = new List<StrategyRunComparison>(runs.Count);

        foreach (var run in runs.Where(run =>
                     scope is null ? IsVisibleWithoutScope(run) : IsVisibleToScope(run, scope)))
        {
            var performance = ReadPerformance(run);
            var artifactCompleteness = BuildArtifactCompleteness(run);
            var compatibilityWarnings = BuildCompatibilityWarnings(run, artifactCompleteness);
            results.Add(new StrategyRunComparison(
                RunId: run.RunId,
                StrategyName: run.StrategyName,
                Mode: MapMode(run.RunType),
                Engine: MapEngine(run),
                Status: StrategyRunRepositoryOrdering.MapStatus(run),
                NetPnl: performance.NetPnl,
                TotalReturn: performance.TotalReturn,
                FinalEquity: performance.FinalEquity,
                MaxDrawdown: performance.MaxDrawdown,
                SharpeRatio: performance.SharpeRatio,
                FillCount: run.RetainedFillCount,
                LastUpdatedAt: StrategyRunRepositoryOrdering.GetLastUpdatedAt(run),
                PromotionState: BuildPromotionSummary(run, promotionLookup).State,
                HasLedger: !string.IsNullOrWhiteSpace(run.LedgerReference),
                HasAuditTrail: !string.IsNullOrWhiteSpace(run.AuditReference),
                CompatibilityWarnings: compatibilityWarnings,
                ArtifactCompleteness: artifactCompleteness)
            {
                SharpeMethodology = performance.Methodology,
                SourceMixHash = run.Metrics?.EngineMetadata?.InputCoverage?.SourceMixHash,
                SecurityInputsHash = run.Metrics?.EngineMetadata?.InputCoverage?.SecurityInputsHash,
                FinancingCoverageStatus = run.Metrics?.EngineMetadata?.FinancingCoverageStatus,
                RunAttributedMarginInterest = run.Metrics?.EngineMetadata?.RunAttributedMarginInterest
            });
        }

        return results
            .OrderByDescending(static result => result.LastUpdatedAt)
            .ThenByDescending(static result => result.FinalEquity ?? decimal.MinValue)
            .ThenBy(static result => result.RunId, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<IReadOnlyList<RunComparisonDto>> GetRunComparisonDtosAsync(
        IEnumerable<string> runIds,
        bool governanceFirst = false,
        CancellationToken ct = default) =>
        GetRunComparisonDtosCoreAsync(runIds, governanceFirst, scope: null, ct);

    public Task<IReadOnlyList<RunComparisonDto>> GetRunComparisonDtosAsync(
        IEnumerable<string> runIds,
        StrategyRunReadScope scope,
        bool governanceFirst = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetRunComparisonDtosCoreAsync(runIds, governanceFirst, scope, ct);
    }

    private async Task<IReadOnlyList<RunComparisonDto>> GetRunComparisonDtosCoreAsync(
        IEnumerable<string> runIds,
        bool governanceFirst,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runIds);

        var selectedIds = new HashSet<string>(
            runIds.Where(static id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.Ordinal);
        if (selectedIds.Count == 0)
        {
            return Array.Empty<RunComparisonDto>();
        }

        var runs = await _repository.GetRunsByIdsAsync(selectedIds, ct).ConfigureAwait(false);
        var promotionLookup = await LoadPromotionLookupAsync(ct).ConfigureAwait(false);
        var results = new List<RunComparisonDto>(runs.Count);

        foreach (var run in runs.Where(run =>
                     scope is null ? IsVisibleWithoutScope(run) : IsVisibleToScope(run, scope)))
        {
            var metrics = run.Metrics?.Metrics;
            var performance = ReadPerformance(run);
            var continuity = BuildComparisonContinuity(run);
            var artifactCompleteness = BuildArtifactCompleteness(run);
            var compatibilityWarnings = BuildCompatibilityWarnings(run, artifactCompleteness);
            results.Add(new RunComparisonDto(
                RunId: run.RunId,
                ParentRunId: run.ParentRunId,
                StrategyName: run.StrategyName,
                Mode: MapMode(run.RunType),
                Engine: MapEngine(run),
                Status: StrategyRunRepositoryOrdering.MapStatus(run),
                StartedAt: run.StartedAt,
                CompletedAt: run.EndedAt,
                NetPnl: performance.NetPnl,
                TotalReturn: performance.TotalReturn,
                AnnualizedReturn: run.Metrics?.CoveredCallPerformance?.HasAnnualizedRisk == false ? null : metrics?.AnnualizedReturn,
                FinalEquity: performance.FinalEquity,
                SharpeRatio: performance.SharpeRatio,
                SortinoRatio: metrics?.SortinoRatio,
                CalmarRatio: run.Metrics?.CoveredCallPerformance?.HasAnnualizedRisk == false ? null : metrics?.CalmarRatio,
                MaxDrawdown: performance.MaxDrawdown,
                MaxDrawdownPercent: performance.MaxDrawdown.HasValue ? metrics?.MaxDrawdownPercent : null,
                MaxDrawdownRecoveryDays: metrics?.MaxDrawdownRecoveryDays ?? 0,
                ProfitFactor: metrics is not null && !double.IsNaN(metrics.ProfitFactor) ? metrics.ProfitFactor : null,
                WinRate: metrics is not null && !double.IsNaN(metrics.WinRate) ? metrics.WinRate : null,
                TotalTrades: metrics?.TotalTrades ?? 0,
                WinningTrades: metrics?.WinningTrades ?? 0,
                LosingTrades: metrics?.LosingTrades ?? 0,
                FillCount: run.RetainedFillCount,
                TotalCommissions: metrics?.TotalCommissions ?? 0m,
                TotalMarginInterest: ReportedMarginInterest(run),
                TotalShortRebates: metrics?.TotalShortRebates ?? 0m,
                Xirr: metrics?.Xirr,
                EquityCurve: BuildEquityCurve(run),
                LastUpdatedAt: StrategyRunRepositoryOrdering.GetLastUpdatedAt(run),
                PromotionState: BuildPromotionSummary(run, promotionLookup).State,
                HasLedger: !string.IsNullOrWhiteSpace(run.LedgerReference),
                HasAuditTrail: !string.IsNullOrWhiteSpace(run.AuditReference),
                ContinuityStatus: continuity.ContinuityStatus,
                ReconciliationBreakCount: continuity.ReconciliationBreakCount,
                ReconciliationHighestSeverity: continuity.HighestSeverity,
                HasLedgerEntryCoverage: continuity.HasLedgerEntryCoverage,
                LedgerCoverageStatus: continuity.LedgerCoverageStatus,
                CashFlowHealth: continuity.CashFlowHealth,
                CompatibilityWarnings: compatibilityWarnings,
                ArtifactCompleteness: artifactCompleteness)
            {
                SharpeMethodology = performance.Methodology,
                SourceMixHash = run.Metrics?.EngineMetadata?.InputCoverage?.SourceMixHash,
                SecurityInputsHash = run.Metrics?.EngineMetadata?.InputCoverage?.SecurityInputsHash,
                FinancingCoverageStatus = run.Metrics?.EngineMetadata?.FinancingCoverageStatus,
                RunAttributedMarginInterest = run.Metrics?.EngineMetadata?.RunAttributedMarginInterest
            });
        }

        var ordered = governanceFirst
            ? results
                .OrderByDescending(static run => run.ReconciliationBreakCount)
                .ThenByDescending(static run => run.ReconciliationHighestSeverity)
                .ThenBy(static run => run.ContinuityStatus, StringComparer.Ordinal)
                .ThenByDescending(static run => run.FinalEquity ?? decimal.MinValue)
                .ThenBy(static run => run.RunId, StringComparer.Ordinal)
            : results
                .OrderByDescending(static run => run.FinalEquity ?? decimal.MinValue)
                .ThenBy(static run => run.RunId, StringComparer.Ordinal);

        return ordered.ToArray();
    }

    /// <summary>
    /// The run's margin interest for read models: <see langword="null"/> when its financing coverage
    /// is unavailable, because the stored metric is then a placeholder zero rather than a measurement.
    /// </summary>
    private static decimal? ReportedMarginInterest(StrategyRunEntry run)
        => run.Metrics?.EngineMetadata?.FinancingCoverageStatus == BacktestFinancingCoverageStatuses.Unavailable
            ? null
            : run.Metrics?.Metrics?.TotalMarginInterest ?? 0m;

    private static ComparisonContinuitySignals BuildComparisonContinuity(StrategyRunEntry run)
    {
        var hasLedgerReference = !string.IsNullOrWhiteSpace(run.LedgerReference);
        var ledgerEntryCount = run.RetainedJournalEntryCount;
        var hasLedgerEntryCoverage = hasLedgerReference && ledgerEntryCount > 0;
        var cashFlowEntries = run.Metrics?.CashFlows?.Count ?? 0;
        var financingUnavailable = run.Metrics?.EngineMetadata?.FinancingCoverageStatus
            == BacktestFinancingCoverageStatuses.Unavailable;
        var hasCashFlowCoverage = cashFlowEntries > 0 && !financingUnavailable;
        var hasAuditTrail = !string.IsNullOrWhiteSpace(run.AuditReference);

        var continuityStatus = (hasLedgerEntryCoverage, hasCashFlowCoverage, hasAuditTrail) switch
        {
            (true, true, true) => ContinuityStatusHealthy,
            (false, false, false) => ContinuityStatusMissing,
            _ => ContinuityStatusWarning
        };

        return new ComparisonContinuitySignals(
            ContinuityStatus: string.IsNullOrWhiteSpace(continuityStatus) ? ContinuityStatusUnknown : continuityStatus,
            ReconciliationBreakCount: 0,
            HighestSeverity: ReconciliationBreakSeverity.Info,
            HasLedgerEntryCoverage: hasLedgerEntryCoverage,
            LedgerCoverageStatus: hasLedgerEntryCoverage ? LedgerCoverageStatusCovered : LedgerCoverageStatusMissing,
            CashFlowHealth: financingUnavailable ? "Incomplete"
                : hasCashFlowCoverage ? CashFlowHealthHealthy : CashFlowHealthMissing);
    }

    private sealed record ComparisonContinuitySignals(
        string ContinuityStatus,
        int ReconciliationBreakCount,
        ReconciliationBreakSeverity HighestSeverity,
        bool HasLedgerEntryCoverage,
        string LedgerCoverageStatus,
        string CashFlowHealth);

    private static StrategyRunArtifactCompleteness BuildArtifactCompleteness(StrategyRunEntry run)
    {
        ArgumentNullException.ThrowIfNull(run);

        return new StrategyRunArtifactCompleteness(
            HasPortfolio: !string.IsNullOrWhiteSpace(run.PortfolioId),
            HasLedger: !string.IsNullOrWhiteSpace(run.LedgerReference),
            HasCashFlow: run.Metrics?.CashFlows.Count > 0,
            HasFills: run.RetainedFillCount > 0,
            HasAuditTrail: !string.IsNullOrWhiteSpace(run.AuditReference));
    }

    private static IReadOnlyList<string> BuildCompatibilityWarnings(
        StrategyRunEntry run,
        StrategyRunArtifactCompleteness completeness)
    {
        var warnings = new List<string>(capacity: 5);
        if (!completeness.HasPortfolio)
            warnings.Add("Portfolio artifacts are missing for this run.");

        if (!completeness.HasLedger)
            warnings.Add("Ledger artifacts are missing for this run.");

        if (!completeness.HasCashFlow)
            warnings.Add("Cash-flow artifacts are missing for this run.");

        if (!completeness.HasFills)
            warnings.Add("Fill-level artifacts are missing for this run.");

        if (string.Equals(run.Engine, StrategyRunEngine.Lean.ToString(), StringComparison.OrdinalIgnoreCase) &&
            !completeness.HasFills)
        {
            warnings.Add("Lean run has summary-only coverage; fill and attribution comparisons may be limited.");
        }

        var metadata = run.Metrics?.EngineMetadata;
        if (run.RunType == RunType.Backtest && StrategyRunRepositoryVisibility.IsCoveredCall(run.StrategyId) &&
            run.Metrics is { CoveredCallPerformance: null })
        {
            warnings.Add("Legacy Covered Call run metrics cover the underlying account. This result lacks retained option-inclusive promotion economics.");
        }
        if (metadata is not null &&
            string.Equals(metadata.ResultKind, BacktestResultKinds.SummaryOnly, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add(
                $"{metadata.EngineId} run uses {metadata.ResultKind} canonical coverage; portfolio, fill, cash-flow, and ledger comparisons may be limited.");
        }

        foreach (var warning in metadata?.CoverageWarnings ?? Array.Empty<string>())
        {
            if (!string.IsNullOrWhiteSpace(warning))
                warnings.Add(warning);
        }

        return warnings.Distinct(StringComparer.Ordinal).ToArray();
    }

    public Task<IReadOnlyList<StrategySweepResultGroup>> GetSweepResultGroupsAsync(
        int limit = 25,
        CancellationToken ct = default) =>
        GetSweepResultGroupsCoreAsync(limit, scope: null, ct);

    public Task<IReadOnlyList<StrategySweepResultGroup>> GetSweepResultGroupsAsync(
        int limit,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetSweepResultGroupsCoreAsync(limit, scope, ct);
    }

    private async Task<IReadOnlyList<StrategySweepResultGroup>> GetSweepResultGroupsCoreAsync(
        int limit,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var query = new StrategyRunHistoryQuery(Limit: Math.Clamp(limit * 20, 1, 500));
        var runs = scope is null
            ? await GetRunsAsync(query, ct).ConfigureAwait(false)
            : await GetRunsAsync(query, scope, ct).ConfigureAwait(false);
        return runs
            .Where(static run => !string.IsNullOrWhiteSpace(run.SweepId) && !string.IsNullOrWhiteSpace(run.SweepDefinitionHash))
            .GroupBy(static run => (run.SweepId, run.SweepDefinitionHash, run.StrategyId,
                run.Engine, run.Mode, run.DatasetReference, run.FeedReference, run.SweepObjective))
            .OrderByDescending(static group => group.Max(run => run.StartedAt))
            .Take(Math.Clamp(limit, 1, 100))
            .Select(group =>
            {
                var groupedRuns = group.OrderByDescending(static run => run.StartedAt).ToArray();
                var head = groupedRuns[0];
                decimal? ObjectiveValue(StrategyRunSummary run) => head.SweepObjective?.Trim().ToUpperInvariant() switch
                {
                    "FINALEQUITY" => run.FinalEquity,
                    "NETPNL" => run.NetPnl,
                    "TOTALRETURN" => run.TotalReturn,
                    _ => null
                };
                var topObjective = groupedRuns
                    .Where(run => run.Status == StrategyRunStatus.Completed && ObjectiveValue(run).HasValue)
                    .OrderByDescending(run => ObjectiveValue(run))
                    .ThenBy(static run => run.RunId, StringComparer.Ordinal)
                    .Take(10)
                    .Select(run => new StrategySweepObjectiveRanking(
                        run.RunId,
                        run.StrategyName,
                        ObjectiveValue(run),
                        run.NetPnl,
                        run.TotalReturn,
                        run.FinalEquity,
                        run.LastUpdatedAt))
                    .ToArray();

                return new StrategySweepResultGroup(
                    SweepId: head.SweepId!,
                    SweepDefinitionHash: head.SweepDefinitionHash!,
                    Objective: head.SweepObjective,
                    StartedAt: groupedRuns.Min(static run => run.StartedAt),
                    RunCount: groupedRuns.Length,
                    Runs: groupedRuns,
                    ObjectiveRankings: topObjective,
                    ComparisonContextVerified: head.SweepDefinitionHash!.StartsWith("sweep-v2:", StringComparison.Ordinal),
                    HistoryMayBeTruncated: runs.Count >= query.Limit);
            })
            .ToArray();
    }

    private StrategyRunSummary ToSummary(
        StrategyRunEntry run,
        IReadOnlyDictionary<string, StrategyPromotionRecord> promotionLookup)
    {
        var performance = ReadPerformance(run);
        return new StrategyRunSummary(
            RunId: run.RunId,
            StrategyId: run.StrategyId,
            StrategyName: run.StrategyName,
            Mode: MapMode(run.RunType),
            Engine: MapEngine(run),
            Status: StrategyRunRepositoryOrdering.MapStatus(run),
            StartedAt: run.StartedAt,
            CompletedAt: run.EndedAt,
            DatasetReference: run.DatasetReference,
            FeedReference: run.FeedReference,
            PortfolioId: run.PortfolioId,
            LedgerReference: run.LedgerReference,
            NetPnl: performance.NetPnl,
            TotalReturn: performance.TotalReturn,
            FinalEquity: performance.FinalEquity,
            FillCount: run.RetainedFillCount,
            LastUpdatedAt: StrategyRunRepositoryOrdering.GetLastUpdatedAt(run),
            AuditReference: run.AuditReference,
            Identity: BuildIdentity(run, promotionLookup),
            Execution: BuildExecutionSummary(run),
            Promotion: BuildPromotionSummary(run, promotionLookup),
            Governance: BuildGovernanceSummary(run),
            FundProfileId: run.FundProfileId,
            FundDisplayName: run.FundDisplayName,
            ParentRunId: run.ParentRunId,
            SweepId: run.SweepId,
            SweepDefinitionHash: run.SweepDefinitionHash,
            SweepObjective: run.SweepObjective,
            Parameters: run.ParameterSet)
        {
            SharpeRatio = performance.Methodology is not null ? performance.SharpeRatio : null,
            SharpeMethodology = performance.Methodology,
            StrategyVersionSha256 = Live.Designer.DesignerStrategyVersion.Read(run),
            DataProvenanceToken = run.DataProvenanceToken,
            FundAccountId = run.FundAccountId
        };
    }


    private static StrategyRunIdentity BuildIdentity(
        StrategyRunEntry run,
        IReadOnlyDictionary<string, StrategyPromotionRecord> promotionLookup)
    {
        promotionLookup.TryGetValue(run.RunId, out var matchedRecord);
        var replayReference = run.AuditReference;
        return new StrategyRunIdentity(
            CanonicalRunKey: run.RunId,
            ParentCanonicalRunKey: run.ParentRunId,
            DerivedCanonicalRunKeys: Array.Empty<string>(),
            Mode: MapMode(run.RunType),
            PromotionSourceRunId: matchedRecord?.SourceRunId ?? run.ParentRunId,
            PromotionTargetRunId: matchedRecord?.TargetRunId,
            PromotionDecision: matchedRecord?.Decision,
            ReplayAuditReference: replayReference,
            ReplayVerifiedAt: run.EndedAt,
            HasReplayAudit: !string.IsNullOrWhiteSpace(replayReference));
    }
    private static StrategyRunExecutionSummary BuildExecutionSummary(StrategyRunEntry run)
    {
        var metrics = run.Metrics?.Metrics;
        return new StrategyRunExecutionSummary(
            FillCount: run.RetainedFillCount,
            TotalTrades: metrics?.TotalTrades ?? 0,
            WinningTrades: metrics?.WinningTrades ?? 0,
            LosingTrades: metrics?.LosingTrades ?? 0,
            TotalCommissions: metrics?.TotalCommissions ?? 0m,
            TotalMarginInterest: ReportedMarginInterest(run),
            TotalShortRebates: metrics?.TotalShortRebates ?? 0m,
            HasPortfolio: !string.IsNullOrWhiteSpace(run.PortfolioId),
            HasLedger: !string.IsNullOrWhiteSpace(run.LedgerReference),
            HasAuditTrail: !string.IsNullOrWhiteSpace(run.AuditReference),
            AuditReference: run.AuditReference)
        {
            FinancingCoverageStatus = run.Metrics?.EngineMetadata?.FinancingCoverageStatus,
            RunAttributedMarginInterest = run.Metrics?.EngineMetadata?.RunAttributedMarginInterest
        };
    }

    private static IEnumerable<StrategyRunLineageTimelineEntry> BuildLineageTimelineEntries(
        IGrouping<string, StrategyRunSummary> lineageGroup)
    {
        foreach (var run in lineageGroup)
        {
            var canonicalRunKey = run.Identity?.CanonicalRunKey ?? run.RunId;
            var parentCanonicalRunKey = run.Identity?.ParentCanonicalRunKey;
            var promotionDecision = run.Identity?.PromotionDecision;
            var replayAuditReference = run.Identity?.ReplayAuditReference;
            var replayVerifiedAt = run.Identity?.ReplayVerifiedAt;
            var sourceRunId = run.Identity?.PromotionSourceRunId;
            var targetRunId = run.Identity?.PromotionTargetRunId;

            yield return new StrategyRunLineageTimelineEntry(
                CanonicalRunKey: canonicalRunKey,
                ParentCanonicalRunKey: parentCanonicalRunKey,
                RunId: run.RunId,
                StrategyId: run.StrategyId,
                StrategyName: run.StrategyName,
                Mode: run.Mode,
                Status: run.Status,
                EventTimestamp: run.StartedAt,
                EventType: StrategyRunLineageEventType.RunStarted,
                PromotionDecision: promotionDecision,
                CrossModeTransition: BuildTransitionMetadata(run.Mode, run.Mode, sourceRunId, targetRunId, run.Promotion?.AuditReference, replayAuditReference, replayVerifiedAt, run.Identity?.HasReplayAudit ?? false));

            if (run.CompletedAt is { } completedAt)
            {
                yield return new StrategyRunLineageTimelineEntry(
                    CanonicalRunKey: canonicalRunKey,
                    ParentCanonicalRunKey: parentCanonicalRunKey,
                    RunId: run.RunId,
                    StrategyId: run.StrategyId,
                    StrategyName: run.StrategyName,
                    Mode: run.Mode,
                    Status: run.Status,
                    EventTimestamp: completedAt,
                    EventType: StrategyRunLineageEventType.RunCompleted,
                    PromotionDecision: promotionDecision,
                    CrossModeTransition: null);
            }

            if (!string.IsNullOrWhiteSpace(promotionDecision))
            {
                var targetMode = run.Promotion?.SuggestedNextMode;
                var eventType = targetMode.HasValue && targetMode.Value != run.Mode
                    ? StrategyRunLineageEventType.CrossModeTransition
                    : StrategyRunLineageEventType.PromotionDecision;

                yield return new StrategyRunLineageTimelineEntry(
                    CanonicalRunKey: canonicalRunKey,
                    ParentCanonicalRunKey: parentCanonicalRunKey,
                    RunId: run.RunId,
                    StrategyId: run.StrategyId,
                    StrategyName: run.StrategyName,
                    Mode: run.Mode,
                    Status: run.Status,
                    EventTimestamp: run.LastUpdatedAt,
                    EventType: eventType,
                    PromotionDecision: promotionDecision,
                    CrossModeTransition: BuildTransitionMetadata(run.Mode, targetMode, sourceRunId, targetRunId, run.Promotion?.AuditReference, replayAuditReference, replayVerifiedAt, run.Identity?.HasReplayAudit ?? false));
            }

            if ((run.Identity?.HasReplayAudit ?? false) && replayVerifiedAt is { } verifiedAt)
            {
                yield return new StrategyRunLineageTimelineEntry(
                    CanonicalRunKey: canonicalRunKey,
                    ParentCanonicalRunKey: parentCanonicalRunKey,
                    RunId: run.RunId,
                    StrategyId: run.StrategyId,
                    StrategyName: run.StrategyName,
                    Mode: run.Mode,
                    Status: run.Status,
                    EventTimestamp: verifiedAt,
                    EventType: StrategyRunLineageEventType.ReplayVerified,
                    PromotionDecision: promotionDecision,
                    CrossModeTransition: BuildTransitionMetadata(run.Mode, run.Mode, sourceRunId, targetRunId, run.Promotion?.AuditReference, replayAuditReference, replayVerifiedAt, true));
            }
        }
    }

    private static StrategyRunCrossModeTransitionMetadata BuildTransitionMetadata(
        StrategyRunMode? sourceMode,
        StrategyRunMode? targetMode,
        string? sourceRunId,
        string? targetRunId,
        string? promotionReference,
        string? replayAuditReference,
        DateTimeOffset? replayVerifiedAt,
        bool hasReplayAudit) =>
        new(
            SourceMode: sourceMode,
            TargetMode: targetMode,
            SourceRunId: sourceRunId,
            TargetRunId: targetRunId,
            PromotionReference: promotionReference,
            ReplayAuditReference: replayAuditReference,
            ReplayVerifiedAt: replayVerifiedAt,
            HasReplayAudit: hasReplayAudit);

    internal IReadOnlyList<StrategyRunContinuityWarning> GetPortfolioContinuityWarnings(StrategyRunDetail run) =>
        _portfolioReadService.BuildContinuityWarnings(run.Summary.RunId, run.Portfolio);

    internal IReadOnlyList<StrategyRunContinuityWarning> GetLedgerContinuityWarnings(StrategyRunDetail run) =>
        _ledgerReadService.BuildContinuityWarnings(run.Summary.RunId, run.Ledger);

    private static StrategyRunPromotionSummary BuildPromotionSummary(
        StrategyRunEntry run,
        IReadOnlyDictionary<string, StrategyPromotionRecord> promotionLookup)
    {
        promotionLookup.TryGetValue(run.RunId, out var matchedRecord);

        StrategyRunPromotionSummary summary;
        if (run.RunType == RunType.Live)
        {
            summary = new StrategyRunPromotionSummary(
                State: StrategyRunPromotionState.LiveManaged,
                SuggestedNextMode: null,
                RequiresReview: false,
                Reason: "Live runs are already at the terminal operating mode.");
        }
        else if (!run.EndedAt.HasValue)
        {
            summary = new StrategyRunPromotionSummary(
                State: StrategyRunPromotionState.RequiresCompletion,
                SuggestedNextMode: null,
                RequiresReview: true,
                Reason: "Run completion is required before promotion review can begin.");
        }
        else
        {
            summary = run.RunType switch
            {
                RunType.Backtest => new StrategyRunPromotionSummary(
                    State: StrategyRunPromotionState.CandidateForPaper,
                    SuggestedNextMode: StrategyRunMode.Paper,
                    RequiresReview: true,
                    Reason: "Completed backtests can be reviewed for paper promotion."),
                RunType.Paper => new StrategyRunPromotionSummary(
                    State: StrategyRunPromotionState.CandidateForLive,
                    SuggestedNextMode: StrategyRunMode.Live,
                    RequiresReview: true,
                    Reason: "Completed paper runs can be reviewed for live promotion."),
                _ => new StrategyRunPromotionSummary(
                    State: StrategyRunPromotionState.None,
                    SuggestedNextMode: null,
                    RequiresReview: false,
                    Reason: "No promotion guidance is available for this run type.")
            };
        }

        var sourceRunId = matchedRecord?.SourceRunId ?? run.ParentRunId;
        var targetRunId = matchedRecord?.TargetRunId
            ?? (run.ParentRunId is not null ? run.RunId : null);
        var auditReference = matchedRecord?.AuditReference ?? run.AuditReference;
        var approvalStatus = matchedRecord?.Decision
            ?? (run.ParentRunId is not null ? PromotionDecisionKinds.Approved : null);

        return summary with
        {
            SourceRunId = sourceRunId,
            TargetRunId = targetRunId,
            AuditReference = auditReference,
            ApprovalStatus = approvalStatus,
            ManualOverrideId = matchedRecord?.ManualOverrideId,
            ApprovedBy = matchedRecord?.ApprovedBy,
            ApprovalChecklist = matchedRecord?.ApprovalChecklist,
            EvidenceReferences = matchedRecord?.EvidenceReferences,
            PromotedAt = matchedRecord?.PromotedAt
        };
    }

    private static StrategyRunGovernanceSummary BuildGovernanceSummary(StrategyRunEntry run)
    {
        return new StrategyRunGovernanceSummary(
            LastUpdatedAt: StrategyRunRepositoryOrdering.GetLastUpdatedAt(run),
            HasParameters: run.ParameterSet is { Count: > 0 },
            HasPortfolio: !string.IsNullOrWhiteSpace(run.PortfolioId),
            HasLedger: !string.IsNullOrWhiteSpace(run.LedgerReference),
            HasAuditTrail: !string.IsNullOrWhiteSpace(run.AuditReference),
            AuditReference: run.AuditReference,
            DatasetReference: run.DatasetReference,
            FeedReference: run.FeedReference);
    }

    /// <summary>
    /// Builds the list of governed-control hooks for a run detail response.
    /// Each hook captures a single governed-control seam (parameters, portfolio, ledger, audit, promotion).
    /// Seams that are satisfied are included with <see cref="StrategyRunGovernanceHook.IsSatisfied"/> = true;
    /// missing seams are included so callers can surface gaps.
    /// </summary>
    private static IReadOnlyList<StrategyRunGovernanceHook> BuildGovernanceHooks(
        StrategyRunEntry run,
        IReadOnlyDictionary<string, StrategyPromotionRecord> promotionLookup)
    {
        var hooks = new List<StrategyRunGovernanceHook>(5);

        // Parameters seam
        var hasParams = run.ParameterSet is { Count: > 0 };
        hooks.Add(new StrategyRunGovernanceHook(
            SeamId: "parameters",
            Label: "Parameters",
            IsSatisfied: hasParams,
            StatusLabel: hasParams ? "Recorded" : "Missing",
            ExternalReference: null,
            LastEvaluatedAt: hasParams ? run.StartedAt : null,
            Note: hasParams ? null : "Run was started without a captured parameter set."));

        // Portfolio seam
        var hasPortfolio = !string.IsNullOrWhiteSpace(run.PortfolioId);
        hooks.Add(new StrategyRunGovernanceHook(
            SeamId: "portfolio",
            Label: "Portfolio",
            IsSatisfied: hasPortfolio,
            StatusLabel: hasPortfolio ? "Covered" : "Missing",
            ExternalReference: run.PortfolioId,
            LastEvaluatedAt: StrategyRunRepositoryOrdering.GetLastUpdatedAt(run),
            Note: hasPortfolio ? null : "No portfolio seam is associated with this run."));

        // Ledger seam
        var hasLedger = !string.IsNullOrWhiteSpace(run.LedgerReference);
        hooks.Add(new StrategyRunGovernanceHook(
            SeamId: "ledger",
            Label: "Ledger",
            IsSatisfied: hasLedger,
            StatusLabel: hasLedger ? "Covered" : "Missing",
            ExternalReference: run.LedgerReference,
            LastEvaluatedAt: StrategyRunRepositoryOrdering.GetLastUpdatedAt(run),
            Note: hasLedger ? null : "No ledger reference is associated with this run."));

        // Audit seam
        var hasAudit = !string.IsNullOrWhiteSpace(run.AuditReference);
        hooks.Add(new StrategyRunGovernanceHook(
            SeamId: "audit",
            Label: "Audit Trail",
            IsSatisfied: hasAudit,
            StatusLabel: hasAudit ? "Present" : "Missing",
            ExternalReference: run.AuditReference,
            LastEvaluatedAt: run.EndedAt ?? run.StartedAt,
            Note: hasAudit ? null : "No audit reference was captured for this run."));

        // Promotion seam (only meaningful for non-live runs)
        if (run.RunType != RunType.Live)
        {
            promotionLookup.TryGetValue(run.RunId, out var promo);
            var promoSatisfied = promo is not null;
            hooks.Add(new StrategyRunGovernanceHook(
                SeamId: "promotion",
                Label: "Promotion Review",
                IsSatisfied: promoSatisfied,
                StatusLabel: promo?.Decision ?? (run.EndedAt.HasValue ? "Pending Review" : "Awaiting Completion"),
                ExternalReference: promo?.AuditReference,
                LastEvaluatedAt: promo is not null ? promo.PromotedAt : null,
                Note: promo?.ApprovedBy is not null ? $"Approved by {promo.ApprovedBy}." : null));
        }

        return hooks;
    }

    private async Task<IReadOnlyDictionary<string, StrategyPromotionRecord>> LoadPromotionLookupAsync(CancellationToken ct)
    {
        if (_promotionRecordStore is null)
        {
            return EmptyPromotionLookup;
        }

        var records = await _promotionRecordStore.LoadAllAsync(ct).ConfigureAwait(false);
        if (records.Count == 0)
        {
            return EmptyPromotionLookup;
        }

        var lookup = new Dictionary<string, StrategyPromotionRecord>(records.Count, StringComparer.Ordinal);
        foreach (var record in records)
        {
            UpdatePromotionLookup(lookup, record.SourceRunId, record);
            UpdatePromotionLookup(lookup, record.TargetRunId, record);
        }

        return lookup;
    }

    private static void UpdatePromotionLookup(
        Dictionary<string, StrategyPromotionRecord> lookup,
        string? runId,
        StrategyPromotionRecord record)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return;
        }

        if (!lookup.TryGetValue(runId, out var existing) ||
            record.PromotedAt > existing.PromotedAt)
        {
            lookup[runId] = record;
        }
    }

    private static IReadOnlyList<RunType>? MapModesToRunTypes(IReadOnlyList<StrategyRunMode>? modes)
    {
        if (modes is not { Count: > 0 })
        {
            return null;
        }

        return modes
            .Select(MapRunType)
            .Distinct()
            .ToArray();
    }

    private static StrategyRunMode MapMode(RunType runType) => runType switch
    {
        RunType.Backtest => StrategyRunMode.Backtest,
        RunType.Paper => StrategyRunMode.Paper,
        RunType.Live => StrategyRunMode.Live,
        _ => StrategyRunMode.Backtest
    };

    private static RunType MapRunType(StrategyRunMode mode) => mode switch
    {
        StrategyRunMode.Backtest => RunType.Backtest,
        StrategyRunMode.Paper => RunType.Paper,
        StrategyRunMode.Live => RunType.Live,
        _ => RunType.Backtest
    };

    private static StrategyRunEngine MapEngine(StrategyRunEntry run)
    {
        var engine = run.Engine;
        if (string.IsNullOrWhiteSpace(engine))
        {
            return run.RunType switch
            {
                RunType.Backtest => StrategyRunEngine.MeridianNative,
                RunType.Paper => StrategyRunEngine.BrokerPaper,
                RunType.Live => StrategyRunEngine.BrokerLive,
                _ => StrategyRunEngine.Unknown
            };
        }

        return engine.ToLowerInvariant() switch
        {
            "meridiannative" => StrategyRunEngine.MeridianNative,
            "lean" => StrategyRunEngine.Lean,
            "brokerpaper" => StrategyRunEngine.BrokerPaper,
            "brokerlive" => StrategyRunEngine.BrokerLive,
            _ => StrategyRunEngine.Unknown
        };
    }

    // -----------------------------------------------------------------------
    // Track C: drill-in surfaces
    // -----------------------------------------------------------------------

    /// <summary>
    /// Returns the equity curve with per-point drawdown for the given run.
    /// Returns <c>null</c> when the run does not exist or has no snapshots recorded.
    /// </summary>
    public Task<EquityCurveSummary?> GetEquityCurveAsync(string runId, CancellationToken ct = default) =>
        GetEquityCurveCoreAsync(runId, scope: null, ct);

    public Task<EquityCurveSummary?> GetEquityCurveAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetEquityCurveCoreAsync(runId, scope, ct);
    }

    private async Task<EquityCurveSummary?> GetEquityCurveCoreAsync(
        string runId,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        return run is null
            ? null
            : BuildEquityCurve(run);
    }

    private static EquityCurveSummary? BuildEquityCurve(StrategyRunEntry run)
    {
        if (run.Metrics is not { } result)
            return null;

        var retained = ReadPerformance(run);
        if (retained.MaxDrawdown is null)
            return null;

        var snapshots = result.Snapshots;
        // The ledger archive can restore only the final snapshot of a trimmed run.
        // Its retained headline is still valid, but the missing peaks cannot be reconstructed.
        if (run.OutputMetadata.GetValueOrDefault("retainedDetail") == "summary"
            && run.OutputMetadata.GetValueOrDefault("snapshotCount") != snapshots.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
            return null;

        IEnumerable<(DateOnly Date, decimal Equity, decimal Cash, decimal? DailyReturn)> observations;
        if (result.CoveredCallPerformance is { } performance)
        {
            // Cash remains the native underlying account observation. The separately modeled
            // option layer supplies equity and returns, with no invented option cash ledger.
            observations = performance.EquityCurve.Join(snapshots,
                static point => point.Date, static snapshot => snapshot.Date,
                static (point, snapshot) => (point.Date, point.Equity, snapshot.Cash, (decimal?)null));
        }
        else
        {
            observations = snapshots.Select(static snapshot =>
                (snapshot.Date, snapshot.TotalEquity, snapshot.Cash, (decimal?)snapshot.DailyReturn));
        }

        var series = observations.ToArray();
        if (series.Length == 0)
            return null;

        var metrics = result.Metrics;
        var points = new List<EquityCurvePoint>(series.Length);
        var initial = result.CoveredCallPerformance is null ? series[0].Equity : metrics.InitialCapital;
        var previous = initial;
        // Native engines measure drawdown from opening capital. The first recorded
        // equity remains the first observation, which may already include a loss.
        var nativeBacktest = run.RunType == RunType.Backtest
            && MapEngine(run) == StrategyRunEngine.MeridianNative
            && (result.EngineMetadata is null
                || string.Equals(result.EngineMetadata.EngineId, "MeridianNative", StringComparison.OrdinalIgnoreCase));
        var peak = nativeBacktest || IsLiveFeed(run, result) ? metrics.InitialCapital : initial;
        foreach (var (date, equity, cash, dailyReturn) in series)
        {
            peak = Math.Max(peak, equity);
            var drawdown = peak - equity;
            var drawdownPercent = peak > 0m ? drawdown / peak : 0m;
            points.Add(new EquityCurvePoint(
                Date: date,
                TotalEquity: equity,
                Cash: cash,
                DailyReturn: dailyReturn ?? (previous > 0m ? (equity - previous) / previous : 0m),
                DrawdownFromPeak: drawdown,
                DrawdownFromPeakPercent: drawdownPercent));
            previous = equity;
        }

        return new EquityCurveSummary(
            RunId: run.RunId,
            InitialEquity: initial,
            FinalEquity: series[^1].Equity,
            MaxDrawdown: metrics.MaxDrawdown,
            MaxDrawdownPercent: metrics.MaxDrawdownPercent,
            MaxDrawdownRecoveryDays: metrics.MaxDrawdownRecoveryDays,
            SharpeRatio: metrics.SharpeRatio,
            SortinoRatio: metrics.SortinoRatio,
            Points: points,
            SharpeMethodology: retained.Methodology,
            InitialEquityValue: WorkstationFinancialValueDto.FromDecimal(initial, "InitialEquity"),
            FinalEquityValue: WorkstationFinancialValueDto.FromDecimal(series[^1].Equity, "FinalEquity"));
    }

    /// <summary>
    /// Returns the retained fill detail or totals for the run, ordered by fill time.
    /// Returns <c>null</c> when the run or its fill evidence is unavailable.
    /// </summary>
    public Task<RunFillSummary?> GetFillsAsync(string runId, CancellationToken ct = default) =>
        GetFillsCoreAsync(runId, scope: null, ct);

    public Task<RunFillSummary?> GetFillsAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetFillsCoreAsync(runId, scope, ct);
    }

    private async Task<RunFillSummary?> GetFillsCoreAsync(
        string runId,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null || run.HasSummaryOnlyResult || (run.ObservedFillCount is null && run.RetainedFillCount == 0))
        {
            return null;
        }

        var fills = run.Metrics?.Fills ?? [];
        var entries = fills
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

        // Research runs are size-bounded before storage: the fill rows are dropped and the true
        // count lives in OutputMetadata. Report that count and the run-level commission total
        // instead of summing the empty row list, and flag that the rows are not available.
        var retainedFillCount = run.RetainedFillCount;
        var fillRowsRetained = run.ObservedFillCount == entries.Length;

        return new RunFillSummary(
            RunId: run.RunId,
            Mode: MapMode(run.RunType),
            TotalFills: fillRowsRetained ? entries.Length : retainedFillCount,
            TotalCommissions: fillRowsRetained
                ? entries.Sum(static entry => entry.Commission)
                : run.Metrics?.Metrics?.TotalCommissions ?? 0m,
            Fills: entries,
            FillRowsRetained: fillRowsRetained,
            RetainedFillCount: retainedFillCount);
    }

    /// <summary>
    /// Returns per-symbol P&amp;L attribution for the given run.
    /// Returns <c>null</c> when the run does not exist or has no metrics.
    /// </summary>
    public Task<RunAttributionSummary?> GetAttributionAsync(string runId, CancellationToken ct = default) =>
        GetAttributionCoreAsync(runId, scope: null, ct);

    public Task<RunAttributionSummary?> GetAttributionAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetAttributionCoreAsync(runId, scope, ct);
    }

    private async Task<RunAttributionSummary?> GetAttributionCoreAsync(
        string runId,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
        {
            return null;
        }

        var attribution = run.Metrics?.Metrics.SymbolAttribution;
        if (attribution is null || run.HasSummaryOnlyResult)
        {
            return null;
        }

        var bySymbol = attribution.Values
            .OrderByDescending(static item => item.RealizedPnl + item.UnrealizedPnl)
            .Select(static item => new SymbolAttributionEntry(
                Symbol: item.Symbol,
                RealizedPnl: item.RealizedPnl,
                UnrealizedPnl: item.UnrealizedPnl,
                TotalPnl: item.RealizedPnl + item.UnrealizedPnl,
                TradeCount: item.TradeCount,
                Commissions: item.Commissions,
                MarginInterestAllocated: item.MarginInterestAllocated))
            .ToArray();

        return new RunAttributionSummary(
            RunId: run.RunId,
            Mode: MapMode(run.RunType),
            TotalRealizedPnl: bySymbol.Sum(static item => item.RealizedPnl),
            TotalUnrealizedPnl: bySymbol.Sum(static item => item.UnrealizedPnl),
            TotalCommissions: bySymbol.Sum(static item => item.Commissions),
            BySymbol: bySymbol);
    }

    /// <summary>
    /// Returns a normalized, versioned portfolio drill-in aggregate for one run.
    /// </summary>
    public Task<RunPortfolioDrillInSummary?> GetPortfolioDrillInAsync(string runId, CancellationToken ct = default) =>
        GetPortfolioDrillInCoreAsync(runId, scope: null, ct);

    public Task<RunPortfolioDrillInSummary?> GetPortfolioDrillInAsync(
        string runId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetPortfolioDrillInCoreAsync(runId, scope, ct);
    }

    private async Task<RunPortfolioDrillInSummary?> GetPortfolioDrillInCoreAsync(
        string runId,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
        {
            return null;
        }

        var attributionTask = scope is null
            ? GetAttributionAsync(runId, ct)
            : GetAttributionAsync(runId, scope, ct);
        var drawdownTask = scope is null
            ? GetEquityCurveAsync(runId, ct)
            : GetEquityCurveAsync(runId, scope, ct);
        var tradeTask = scope is null
            ? GetFillsAsync(runId, ct)
            : GetFillsAsync(runId, scope, ct);
        var cashFlowTask = _cashFlowProjectionService?.GetAsync(runId, ct: ct) ?? Task.FromResult<RunCashFlowSummary?>(null);

        await Task.WhenAll(attributionTask, drawdownTask, tradeTask, cashFlowTask).ConfigureAwait(false);

        var asOf = StrategyRunRepositoryOrdering.GetLastUpdatedAt(run);
        var currency = ResolveCurrencyContext(run, await cashFlowTask.ConfigureAwait(false));

        return new RunPortfolioDrillInSummary(
            SchemaVersion: "v1",
            RunId: run.RunId,
            AsOf: asOf,
            Currency: currency,
            Mode: MapMode(run.RunType),
            Attribution: await attributionTask.ConfigureAwait(false),
            DrawdownProfile: await drawdownTask.ConfigureAwait(false),
            CashFlow: await cashFlowTask.ConfigureAwait(false),
            Trades: await tradeTask.ConfigureAwait(false));
    }

    private static string ResolveCurrencyContext(StrategyRunEntry run, RunCashFlowSummary? cashFlow)
    {
        if (!string.IsNullOrWhiteSpace(cashFlow?.Currency))
        {
            return cashFlow.Currency;
        }

        return "USD";
    }
}
