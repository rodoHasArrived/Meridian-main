using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// Shared workstation-facing mode for a strategy run.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunMode>))]
public enum StrategyRunMode : byte
{
    Backtest,
    Paper,
    Live
}

/// <summary>
/// Shared workstation-facing execution engine for a strategy run.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunEngine>))]
public enum StrategyRunEngine : byte
{
    Unknown,
    MeridianNative,
    Lean,
    BrokerPaper,
    BrokerLive
}

/// <summary>
/// Normalized status used by workstation surfaces across backtest, paper, and live runs.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunStatus>))]
public enum StrategyRunStatus : byte
{
    Pending,
    Running,
    Paused,
    Completed,
    Failed,
    Cancelled,
    Stopped
}

/// <summary>
/// Promotion-oriented readiness signal derived from the current run state.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunPromotionState>))]
public enum StrategyRunPromotionState : byte
{
    None,
    RequiresCompletion,
    CandidateForPaper,
    CandidateForLive,
    LiveManaged
}

// ── PR-02: Paper/live-compatible run shapes ──────────────────────────────────

/// <summary>
/// Live-execution status fields attached to a running or recently completed live run.
/// Surfaced on <see cref="StrategyRunSummary"/> and <see cref="StrategyRunDetail"/> when
/// <see cref="StrategyRunMode"/> is <c>Live</c>.
/// </summary>
public sealed record StrategyRunLiveStatus(
    /// <summary>Broker or execution-venue identifier.</summary>
    string BrokerId,
    /// <summary>Brokerage account the run is executing against.</summary>
    string AccountId,
    /// <summary>Whether the live run is currently connected to the broker feed.</summary>
    bool IsConnected,
    /// <summary>Whether the broker has confirmed the session as active.</summary>
    bool IsSessionActive,
    /// <summary>Number of open orders currently tracked by the live execution engine.</summary>
    int OpenOrderCount,
    /// <summary>Number of fills received since the run started.</summary>
    int FillCount,
    /// <summary>Current realized P&amp;L as reported by the broker reconciliation path.</summary>
    decimal? RealizedPnl,
    /// <summary>Current unrealized P&amp;L as reported by the broker reconciliation path.</summary>
    decimal? UnrealizedPnl,
    /// <summary>When the broker feed was last successfully polled.</summary>
    DateTimeOffset? LastBrokerPollAt,
    /// <summary>Non-null when the live engine has a pending or active reconciliation break.</summary>
    string? ReconciliationBreakReason = null);

/// <summary>
/// Paper-execution status fields attached to a running or recently completed paper run.
/// Surfaced on <see cref="StrategyRunSummary"/> and <see cref="StrategyRunDetail"/> when
/// <see cref="StrategyRunMode"/> is <c>Paper</c>.
/// </summary>
public sealed record StrategyRunPaperStatus(
    /// <summary>Data-feed or simulation engine driving fills for this paper run.</summary>
    string SimulationFeedId,
    /// <summary>Whether the paper engine is currently active and consuming market data.</summary>
    bool IsActive,
    /// <summary>Number of simulated fills since the run started.</summary>
    int FillCount,
    /// <summary>Number of open simulated orders at the time of last snapshot.</summary>
    int OpenOrderCount,
    /// <summary>Current simulated realized P&amp;L.</summary>
    decimal? RealizedPnl,
    /// <summary>Current simulated unrealized P&amp;L.</summary>
    decimal? UnrealizedPnl,
    /// <summary>When the paper engine last processed a market-data event.</summary>
    DateTimeOffset? LastMarketEventAt,
    /// <summary>Whether the paper run has a ledger coverage seam active.</summary>
    bool HasLedgerCoverage = false);

/// <summary>
/// Governed-control hook attached to a run detail or summary, capturing the relevant
/// approval, audit, and compliance signals for this run at the time of the query.
/// Multiple hooks may be present - one per governed-control seam that is active.
/// </summary>
public sealed record StrategyRunGovernanceHook(
    /// <summary>Stable identifier for this governed-control seam (e.g. "approval", "audit", "compliance").</summary>
    string SeamId,
    /// <summary>Human-readable label shown on Strategy, Trading, and Accounting control surfaces.</summary>
    string Label,
    /// <summary>Whether this seam is currently satisfied / cleared.</summary>
    bool IsSatisfied,
    /// <summary>Current approval or audit status string, if applicable.</summary>
    string? StatusLabel,
    /// <summary>External reference for this governance record (e.g. ticket ID, audit log ID).</summary>
    string? ExternalReference,
    /// <summary>When this governed-control hook was last evaluated or updated.</summary>
    DateTimeOffset? LastEvaluatedAt,
    /// <summary>Narrative note or reason for the current governed-control state.</summary>
    string? Note = null);

/// <summary>
/// Shared execution summary used by workstation drill-ins and Accounting control surfaces.
/// </summary>
public sealed record StrategyRunExecutionSummary(
    int FillCount,
    int TotalTrades,
    int WinningTrades,
    /// <summary>Null when the run did not keep it. A zero here is a measured zero.</summary>
    int? LosingTrades,
    decimal TotalCommissions,
    /// <summary>
    /// Margin interest charged to the run, or <see langword="null"/> when financing coverage is
    /// unavailable (see <c>FinancingCoverageStatus</c>): a zero here would read as a measured zero.
    /// </summary>
    decimal? TotalMarginInterest,
    /// <summary>Null when the run did not keep it. A zero here is a measured zero.</summary>
    decimal? TotalShortRebates,
    bool HasPortfolio,
    bool HasLedger,
    bool HasAuditTrail,
    string? AuditReference)
{
    public string? FinancingCoverageStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? RunAttributedMarginInterest { get; init; }
}

/// <summary>
/// Shared promotion summary used by Strategy, Trading, and Accounting workflows.
/// </summary>
public sealed record StrategyRunPromotionSummary(
    StrategyRunPromotionState State,
    StrategyRunMode? SuggestedNextMode,
    bool RequiresReview,
    string Reason,
    string? SourceRunId = null,
    string? TargetRunId = null,
    string? AuditReference = null,
    StrategyRunIdentity? Identity = null,
    string? ApprovalStatus = null,
    string? ManualOverrideId = null,
    string? ApprovedBy = null,
    IReadOnlyList<string>? ApprovalChecklist = null,
    IReadOnlyList<string>? EvidenceReferences = null)
{
    /// <summary>
    /// Timestamp from the durable promotion decision, when one exists. This remains outside the
    /// primary constructor so established constructor and deconstruction signatures stay stable.
    /// </summary>
    public DateTimeOffset? PromotedAt { get; init; }
}

/// <summary>
/// Shared governed-control summary used by audit and control surfaces.
/// </summary>
public sealed record StrategyRunGovernanceSummary(
    DateTimeOffset LastUpdatedAt,
    bool HasParameters,
    bool HasPortfolio,
    bool HasLedger,
    bool HasAuditTrail,
    string? AuditReference,
    string? DatasetReference,
    string? FeedReference);

/// <summary>
/// Canonical run identity and provenance contract shared by run projections.
/// </summary>

public sealed record StrategyRunIdentity(
    string CanonicalRunKey,
    string? ParentCanonicalRunKey,
    IReadOnlyList<string> DerivedCanonicalRunKeys,
    StrategyRunMode Mode,
    string? PromotionSourceRunId,
    string? PromotionTargetRunId,
    string? PromotionDecision,
    string? ReplayAuditReference,
    DateTimeOffset? ReplayVerifiedAt,
    bool HasReplayAudit);

/// <summary>
/// Summary row shown in a run browser or recent-run list.
/// </summary>
public sealed record StrategyRunSummary(
    string RunId,
    string StrategyId,
    string StrategyName,
    StrategyRunMode Mode,
    StrategyRunEngine Engine,
    StrategyRunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string? DatasetReference,
    string? FeedReference,
    string? PortfolioId,
    string? LedgerReference,
    decimal? NetPnl,
    decimal? TotalReturn,
    decimal? FinalEquity,
    int FillCount,
    DateTimeOffset LastUpdatedAt,
    string? AuditReference = null,
    StrategyRunIdentity? Identity = null,
    StrategyRunExecutionSummary? Execution = null,
    StrategyRunPromotionSummary? Promotion = null,
    StrategyRunGovernanceSummary? Governance = null,
    string? FundProfileId = null,
    string? FundDisplayName = null,
    string? ParentRunId = null,
    string? SweepId = null,
    string? SweepDefinitionHash = null,
    string? SweepObjective = null,
    // PR-02: paper/live-compatible status shapes
    StrategyRunLiveStatus? LiveStatus = null,
    StrategyRunPaperStatus? PaperStatus = null,
    IReadOnlyDictionary<string, string>? Parameters = null)
{
    public WorkstationFinancialValueDto NetPnlValue => WorkstationFinancialValueDto.FromDecimal(NetPnl, "NetPnl");
    public WorkstationFinancialValueDto TotalReturnValue => WorkstationFinancialValueDto.FromDecimal(TotalReturn, "TotalReturn");

    // Retained alongside the summary so every workstation projection sees the same revision.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SharpeRatio { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SharpeMethodology { get; init; }

    public string? StrategyVersionSha256 { get; init; }
    public string? DataProvenanceToken { get; init; }
    public Guid? FundAccountId { get; init; }

    /// <summary>One of <see cref="StrategyRunReproducibility"/> for a backtest; null for paper and live runs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reproducibility { get; init; }

    /// <summary>Identity of the sealed working set bound into the run's input hash, when there is one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DatasetIdentity { get; init; }
}

/// <summary>Whether a backtest's input hash fixes the market data it read.</summary>
public static class StrategyRunReproducibility
{
    /// <summary>The input hash includes the identity of sealed or content-hashed market data.</summary>
    public const string Sealed = "sealed";

    /// <summary>The run read storage that can change afterwards, so it is not reproducible by construction.</summary>
    public const string Mutable = "mutable";
}

public sealed record StrategySweepObjectiveRanking(
    string RunId,
    string StrategyName,
    decimal? ObjectiveValue,
    decimal? NetPnl,
    decimal? TotalReturn,
    decimal? FinalEquity,
    DateTimeOffset LastUpdatedAt);

public sealed record StrategySweepResultGroup(
    string SweepId,
    string SweepDefinitionHash,
    string? Objective,
    DateTimeOffset StartedAt,
    int RunCount,
    IReadOnlyList<StrategyRunSummary> Runs,
    IReadOnlyList<StrategySweepObjectiveRanking> ObjectiveRankings,
    bool ComparisonContextVerified = false,
    bool HistoryMayBeTruncated = false,
    string CoverageDescription = "Expected grid was not retained; missing cells are inferred from observed parameter values.");

/// <summary>
/// One disclosed simulation assumption or detected data-quality issue for a backtest run.
/// Severity is <c>info</c>, <c>caution</c>, or <c>warning</c>.
/// </summary>
public sealed record BiasDisclosureItemDto(
    string Code,
    string Severity,
    string Title,
    string Detail);

/// <summary>
/// Honest summary of the simulation assumptions behind a backtest result — fill timing,
/// limit/stop realism, universe provenance, corporate-action handling, and forced delisting
/// liquidations. Rendered as a bias-disclosure panel wherever backtest numbers are shown.
/// </summary>
public sealed record BiasDisclosureDto(
    string FillTiming,
    string FillConservatism,
    string DelistingPolicy,
    string UniverseSource,
    bool CorporateActionsAdjusted,
    string MaxSeverity,
    IReadOnlyList<BiasDisclosureItemDto> Items);

/// <summary>
/// Read-only decision posture for one canonical strategy-promotion checklist requirement.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunAcceptanceChecklistStatusDto>))]
public enum StrategyRunAcceptanceChecklistStatusDto : byte
{
    ReviewRequired,
    Ready,
    Rejected
}

/// <summary>
/// A canonical promotion checklist requirement projected from durable promotion history. A ready
/// item always has both the canonical checklist id and its keyed evidence reference in the same
/// durable decision record.
/// </summary>
public sealed record StrategyRunAcceptanceChecklistItemDto(
    string ChecklistId,
    string Label,
    StrategyRunAcceptanceChecklistStatusDto Status,
    string? EvidenceReference = null,
    string? DecidedBy = null,
    DateTimeOffset? DecidedAt = null,
    string? AuditReference = null,
    string? Blocker = null);

/// <summary>
/// Retained operator criteria and cross-workflow references that close the bounded Backtest Studio
/// evidence loop for a strategy run.
/// </summary>
public sealed record StrategyRunEvidenceLoop(
    IReadOnlyList<string> OperatorAcceptanceCriteria,
    IReadOnlyList<string> RetainedEvidenceReferences,
    IReadOnlyList<string> AccountingRecordReferences,
    IReadOnlyList<string> ApprovalReferences,
    IReadOnlyList<string> PaperValidationReferences,
    IReadOnlyList<string> GovernedReportReferences)
{
    private static readonly string[] RetainedEvidenceSchemes = ["evidence"];
    private static readonly string[] AccountingRecordSchemes =
    [
        "ledger",
        "posting",
        "economic-event",
        "fixed-asset",
        "direct-lending"
    ];
    private static readonly string[] ApprovalSchemes = ["approval"];
    private static readonly string[] PaperValidationSchemes = ["workflow", "operations"];
    private static readonly string[] GovernedReportSchemes = ["reporting-run", "reporting-artifact"];

    /// <summary>
    /// Validates and normalizes the minimum evidence required before a bounded Backtest Studio run
    /// may invoke an engine or runner.
    /// </summary>
    public static bool TryCreateRequired(
        string? strategyIdentity,
        IEnumerable<string>? operatorAcceptanceCriteria,
        IEnumerable<string>? retainedEvidenceReferences,
        IEnumerable<string>? accountingRecordReferences,
        IEnumerable<string>? approvalReferences,
        IEnumerable<string>? paperValidationReferences,
        IEnumerable<string>? governedReportReferences,
        out StrategyRunEvidenceLoop evidenceLoop,
        out string validationError)
    {
        evidenceLoop = new StrategyRunEvidenceLoop(
            Normalize(operatorAcceptanceCriteria),
            Normalize(retainedEvidenceReferences),
            Normalize(accountingRecordReferences),
            Normalize(approvalReferences),
            Normalize(paperValidationReferences),
            Normalize(governedReportReferences));

        if (string.IsNullOrWhiteSpace(strategyIdentity))
        {
            validationError = "A nonblank strategy identity is required for a Backtest Studio evidence run.";
            return false;
        }

        if (evidenceLoop.OperatorAcceptanceCriteria.Count == 0)
        {
            validationError = "At least one nonblank operator acceptance criterion is required for a Backtest Studio evidence run.";
            return false;
        }

        if (evidenceLoop.RetainedEvidenceReferences.Count == 0 &&
            evidenceLoop.AccountingRecordReferences.Count == 0 &&
            evidenceLoop.ApprovalReferences.Count == 0 &&
            evidenceLoop.PaperValidationReferences.Count == 0 &&
            evidenceLoop.GovernedReportReferences.Count == 0)
        {
            validationError = "At least one retained evidence, accounting, approval, paper-validation, or governed-report reference is required for a Backtest Studio evidence run.";
            return false;
        }

        if (!TryValidateReferences(
                evidenceLoop.RetainedEvidenceReferences,
                "retained evidence",
                RetainedEvidenceSchemes,
                out validationError) ||
            !TryValidateReferences(
                evidenceLoop.AccountingRecordReferences,
                "accounting record",
                AccountingRecordSchemes,
                out validationError) ||
            !TryValidateReferences(
                evidenceLoop.ApprovalReferences,
                "approval",
                ApprovalSchemes,
                out validationError) ||
            !TryValidateReferences(
                evidenceLoop.PaperValidationReferences,
                "paper-validation",
                PaperValidationSchemes,
                out validationError) ||
            !TryValidateReferences(
                evidenceLoop.GovernedReportReferences,
                "governed-report",
                GovernedReportSchemes,
                out validationError))
        {
            return false;
        }

        validationError = string.Empty;
        return true;
    }

    private static bool TryValidateReferences(
        IReadOnlyList<string> references,
        string category,
        IReadOnlyList<string> allowedSchemes,
        out string validationError)
    {
        foreach (var reference in references)
        {
            if (!Uri.TryCreate(reference, UriKind.Absolute, out var uri) ||
                !Uri.IsWellFormedUriString(reference, UriKind.Absolute) ||
                !allowedSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(uri.Authority) ||
                string.IsNullOrWhiteSpace(uri.AbsolutePath) ||
                string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
            {
                validationError =
                    $"Every {category} reference must be a stable absolute URI with a nonempty authority and path using {FormatSchemes(allowedSchemes)} syntax.";
                return false;
            }
        }

        validationError = string.Empty;
        return true;
    }

    private static string FormatSchemes(IReadOnlyList<string> schemes)
        => string.Join(
            " or ",
            schemes.Select(static scheme => $"'{scheme}://authority/path'"));

    private static string[] Normalize(IEnumerable<string>? values)
        => values?
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];
}

/// <summary>
/// Expanded detail for a single run, including derived portfolio and ledger views.
/// </summary>
public sealed record StrategyRunDetail(
    StrategyRunSummary Summary,
    IReadOnlyDictionary<string, string> Parameters,
    PortfolioSummary? Portfolio,
    LedgerSummary? Ledger,
    StrategyRunExecutionSummary? Execution = null,
    StrategyRunPromotionSummary? Promotion = null,
    StrategyRunGovernanceSummary? Governance = null,
    // PR-02: governance hooks for approval/audit/compliance seams
    IReadOnlyList<StrategyRunGovernanceHook>? GovernanceHooks = null,
    BiasDisclosureDto? BiasDisclosure = null)
{
    /// <summary>Summary imports cannot distinguish sourced metrics from normalization defaults.</summary>
    public bool HasSummaryOnlyResult { get; init; }

    /// <summary>Retained fill count, including a known zero. Null when neither count nor fills were retained.</summary>
    public int? ObservedFillCount { get; init; }

    public string? StrategyArtifactId { get; init; }

    private IReadOnlyList<StrategyRunAcceptanceChecklistItemDto> _acceptanceChecklist = [];

    /// <summary>Observed replay sources and verified backfill revisions from a completed run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyRunReplayProvenanceDto? ReplayProvenance { get; init; }

    /// <summary>
    /// Optional W6 evidence-loop projection. Kept outside the primary constructor so the
    /// established CLR constructor and deconstruction signatures remain compatible.
    /// </summary>
    public StrategyRunEvidenceLoop? EvidenceLoop { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Operations.ProviderProvenanceReceipt? ProviderProvenance { get; init; }

    /// <summary>
    /// Cost, fill, and corporate-action assumptions the run's numbers depend on. Null for runs with
    /// no recorded or derivable backtest request (for example paper and live sessions).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyRunExecutionAssumptionsDto? ExecutionAssumptions { get; init; }

    /// <summary>What a backtest was run on. Null when the run is not a native backtest or did not retain it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyRunDataBasisDto? DataBasis { get; init; }

    /// <summary>
    /// Read-only canonical promotion requirements and their durable decision posture. Kept outside
    /// the primary constructor so established CLR constructor and deconstruction signatures remain
    /// compatible.
    /// </summary>
    public IReadOnlyList<StrategyRunAcceptanceChecklistItemDto> AcceptanceChecklist
    {
        get => _acceptanceChecklist;
        init => _acceptanceChecklist = value ?? [];
    }
}

/// <summary>Where a run's execution assumptions were read from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunExecutionAssumptionsOrigin>))]
public enum StrategyRunExecutionAssumptionsOrigin
{
    /// <summary>The realism descriptor stored with the run when it was recorded.</summary>
    Recorded,

    /// <summary>Derived from the backtest request retained with the run's result.</summary>
    DerivedFromRequest
}

/// <summary>
/// Read-only projection of the execution-realism settings that determine a backtest's numbers.
/// Enum-valued settings are carried as their names so this contract does not depend on the
/// backtesting SDK. Commission rate units depend on <see cref="CommissionKind"/>: dollars per share
/// for <c>PerShare</c>, basis points of notional for <c>Percentage</c>, and unused for <c>Free</c>.
/// <see cref="CommissionMaximum"/> is null when the commission is uncapped. <see cref="CostPreset"/> names the
/// preset version the run used, when it was launched from one.
/// <see cref="SlippageVolatilityMultiplier"/> is how strongly bar-midpoint fills scaled
/// <see cref="SlippageBasisPoints"/> with the range of each bar: zero charges the stated figure, and null
/// means the producer did not state it.
/// </summary>
public sealed record StrategyRunExecutionAssumptionsDto(
    StrategyRunExecutionAssumptionsOrigin Origin,
    string ExecutionModel,
    string FillTiming,
    string FillConservatism,
    string CommissionKind,
    decimal CommissionRate,
    decimal CommissionMinimum,
    decimal? CommissionMaximum,
    decimal SlippageBasisPoints,
    decimal MaxParticipationRate,
    decimal MarketImpactCoefficient,
    bool AdjustForCorporateActions,
    string DelistingPolicy,
    decimal DelistingHaircutPercent,
    int DelistingGraceDays,
    double RiskFreeRate,
    double AnnualMarginRate,
    double AnnualShortRebateRate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CostAndFillPresetReferenceDto? CostPreset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? SlippageVolatilityMultiplier = null)
{
    /// <summary>Broker fee schedule id when <see cref="CommissionKind"/> is <c>BrokerSchedule</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommissionScheduleId { get; init; }

    /// <summary>The schedule version the run was pinned to.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommissionScheduleVersion { get; init; }
}

public sealed record StrategyRunReplayProvenanceDto(
    IReadOnlyList<StrategyRunReplaySourceCountDto> SourceMix,
    IReadOnlyList<StrategyRunReplayRevisionDto> Revisions,
    string? SourceMixHash,
    string? CompletedInputHashSha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Meridian.Contracts.Operations.MarketDataQualityWarningDto>? DataQualityWarnings { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecurityInputsHash { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReplaySecurityInput>? SecurityInputs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OmittedReplaySecurityInputs? OmittedSecurityInputs { get; init; }
}

public sealed record StrategyRunReplaySourceCountDto(string Symbol, string Source, long Bars);

public sealed record StrategyRunReplayRevisionDto(
    string RevisionId, string ContentHash, string ServingProvider, string Instrument, string Granularity);

/// <summary>
/// Security Master coverage state associated with a workstation security reference.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkstationSecurityCoverageStatus>))]
public enum WorkstationSecurityCoverageStatus : byte
{
    Resolved,
    Partial,
    Missing,
    Unavailable
}

/// <summary>
/// Lightweight Security Master reference used by workstation portfolio and ledger surfaces.
/// <para><see cref="SubType"/> is the most specific classification available at query time
/// (e.g. "CommonShare", "Bond", "OptionContract"). It is derived from the security's asset
/// class and is null when the asset class does not map to a unique sub-type.</para>
/// <para><see cref="RiskCountry"/> is extracted from the CommonTerms JSON blob when available.
/// <see cref="IssuerType"/> is only populated by full workbench queries; the lightweight
/// symbol-lookup path leaves it null to avoid an extra round-trip.</para>
/// </summary>
public sealed record WorkstationSecurityReference(
    Guid SecurityId,
    string DisplayName,
    string AssetClass,
    string Currency,
    SecurityStatusDto Status,
    string? PrimaryIdentifier,
    string? SubType = null,
    WorkstationSecurityCoverageStatus CoverageStatus = WorkstationSecurityCoverageStatus.Resolved,
    string? MatchedIdentifierKind = null,
    string? MatchedIdentifierValue = null,
    string? MatchedProvider = null,
    string? ResolutionReason = null,
    string? LookupPath = null,
    string? LookupSource = null,
    bool IsInferredMatch = false,
    /// <summary>ISO 3166-1 alpha-2 country of risk extracted from CommonTerms, if available.</summary>
    string? RiskCountry = null,
    /// <summary>Issuer type classification populated by full workbench queries only.</summary>
    string? IssuerType = null);

/// <summary>
/// Shared portfolio rollup for workstation research and trading surfaces.
/// </summary>
public sealed record PortfolioSummary(
    string PortfolioId,
    string RunId,
    DateTimeOffset AsOf,
    decimal Cash,
    decimal LongMarketValue,
    decimal ShortMarketValue,
    decimal GrossExposure,
    decimal NetExposure,
    decimal TotalEquity,
    decimal RealizedPnl,
    decimal UnrealizedPnl,
    decimal Commissions,
    /// <summary>
    /// Margin interest less short rebates, or <see langword="null"/> when financing coverage is
    /// unavailable (see <see cref="FinancingCoverageStatus"/>), so no consumer reads it as a measured zero.
    /// </summary>
    decimal? Financing,
    IReadOnlyList<PortfolioPositionSummary> Positions,
    int SecurityResolvedCount = 0,
    int SecurityMissingCount = 0,
    [property: JsonPropertyName("accountScopeId")] string? AccountScopeId = null,
    [property: JsonPropertyName("accountScopeDisplayName")] string? AccountScopeDisplayName = null,
    [property: JsonPropertyName("entityScopeId")] string? EntityScopeId = null,
    [property: JsonPropertyName("entityScopeDisplayName")] string? EntityScopeDisplayName = null,
    [property: JsonPropertyName("sleeveScopeId")] string? SleeveScopeId = null,
    [property: JsonPropertyName("sleeveScopeDisplayName")] string? SleeveScopeDisplayName = null,
    [property: JsonPropertyName("vehicleScopeId")] string? VehicleScopeId = null,
    [property: JsonPropertyName("vehicleScopeDisplayName")] string? VehicleScopeDisplayName = null,
    AccountingBasisKindDto AccountingBasis = AccountingBasisKindDto.Primary,
    string AccountingPolicyId = "legacy-v1",
    string AccountingPolicyVersion = "legacy-v1",
    string? RuleId = null,
    string? RuleVersion = null,
    string? SourceEventId = null,
    Guid? SourceJournalEntryId = null)
{
    /// <summary>Bound ledger denomination declared by the snapshot, independent of position quote currency.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LedgerCurrency { get; init; }

    public IReadOnlyList<StrategyPositionAccountingEvidence> AccountingPositions { get; init; } = [];

    /// <summary>An explicitly retained empty population is authoritative; legacy absence is not.</summary>
    public bool HasRetainedAccountingPositionPopulation { get; init; }

    public string? FinancingCoverageStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? RunAttributedMarginInterest { get; init; }
}

/// <summary>
/// Shared position row for workstation portfolio views.
/// </summary>
public sealed record PortfolioPositionSummary(
    string Symbol,
    long Quantity,
    decimal AverageCostBasis,
    decimal RealizedPnl,
    decimal UnrealizedPnl,
    bool IsShort,
    WorkstationSecurityReference? Security = null,
    [property: JsonPropertyName("accountScopeId")] string? AccountScopeId = null,
    [property: JsonPropertyName("accountScopeDisplayName")] string? AccountScopeDisplayName = null,
    [property: JsonPropertyName("entityScopeId")] string? EntityScopeId = null,
    [property: JsonPropertyName("entityScopeDisplayName")] string? EntityScopeDisplayName = null,
    [property: JsonPropertyName("sleeveScopeId")] string? SleeveScopeId = null,
    [property: JsonPropertyName("sleeveScopeDisplayName")] string? SleeveScopeDisplayName = null,
    [property: JsonPropertyName("vehicleScopeId")] string? VehicleScopeId = null,
    [property: JsonPropertyName("vehicleScopeDisplayName")] string? VehicleScopeDisplayName = null,
    MarkFreshnessAssessmentDto? MarkFreshness = null)
{
    /// <summary>Unrounded position size when retained by the producing snapshot.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactQuantity { get; init; }
}

/// <summary>
/// Shared ledger rollup for workstation Accounting and audit surfaces.
/// </summary>
public sealed record LedgerSummary(
    string LedgerReference,
    string RunId,
    DateTimeOffset AsOf,
    int JournalEntryCount,
    int LedgerEntryCount,
    decimal AssetBalance,
    decimal LiabilityBalance,
    decimal EquityBalance,
    decimal RevenueBalance,
    decimal ExpenseBalance,
    IReadOnlyList<LedgerTrialBalanceLine> TrialBalance,
    IReadOnlyList<LedgerJournalLine> Journal,
    int SecurityResolvedCount = 0,
    int SecurityMissingCount = 0,
    [property: JsonPropertyName("accountScopeId")] string? AccountScopeId = null,
    [property: JsonPropertyName("accountScopeDisplayName")] string? AccountScopeDisplayName = null,
    [property: JsonPropertyName("entityScopeId")] string? EntityScopeId = null,
    [property: JsonPropertyName("entityScopeDisplayName")] string? EntityScopeDisplayName = null,
    [property: JsonPropertyName("sleeveScopeId")] string? SleeveScopeId = null,
    [property: JsonPropertyName("sleeveScopeDisplayName")] string? SleeveScopeDisplayName = null,
    [property: JsonPropertyName("vehicleScopeId")] string? VehicleScopeId = null,
    [property: JsonPropertyName("vehicleScopeDisplayName")] string? VehicleScopeDisplayName = null,
    LedgerDimensionSetDto? Dimensions = null)
{
    public IReadOnlyList<StrategyPositionAccountingEvidence> AccountingPositions { get; init; } = [];
    public bool HasUnresolvedValuation { get; init; }
    public decimal? HistoricalCostNetAssets { get; init; }
    /// <summary>Why a run activity population cannot prove complete financial-account cash or NAV.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BalanceComparisonUnavailableReason { get; init; }
}

/// <summary>
/// Shared trial-balance row for workstation ledger views.
/// </summary>
public sealed record LedgerTrialBalanceLine(
    string AccountName,
    string AccountType,
    string? Symbol,
    string? FinancialAccountId,
    decimal Balance,
    int EntryCount,
    WorkstationSecurityReference? Security = null,
    [property: JsonPropertyName("accountScopeId")] string? AccountScopeId = null,
    [property: JsonPropertyName("accountScopeDisplayName")] string? AccountScopeDisplayName = null,
    [property: JsonPropertyName("entityScopeId")] string? EntityScopeId = null,
    [property: JsonPropertyName("entityScopeDisplayName")] string? EntityScopeDisplayName = null,
    [property: JsonPropertyName("sleeveScopeId")] string? SleeveScopeId = null,
    [property: JsonPropertyName("sleeveScopeDisplayName")] string? SleeveScopeDisplayName = null,
    [property: JsonPropertyName("vehicleScopeId")] string? VehicleScopeId = null,
    [property: JsonPropertyName("vehicleScopeDisplayName")] string? VehicleScopeDisplayName = null,
    LedgerDimensionSetDto? Dimensions = null)
{
    public string BalanceExact => Balance.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// Shared journal row for workstation audit surfaces.
/// </summary>
public sealed record LedgerJournalLine(
    Guid JournalEntryId,
    DateTimeOffset Timestamp,
    string Description,
    decimal TotalDebits,
    decimal TotalCredits,
    int LineCount,
    [property: JsonPropertyName("accountScopeId")] string? AccountScopeId = null,
    [property: JsonPropertyName("accountScopeDisplayName")] string? AccountScopeDisplayName = null,
    [property: JsonPropertyName("entityScopeId")] string? EntityScopeId = null,
    [property: JsonPropertyName("entityScopeDisplayName")] string? EntityScopeDisplayName = null,
    [property: JsonPropertyName("sleeveScopeId")] string? SleeveScopeId = null,
    [property: JsonPropertyName("sleeveScopeDisplayName")] string? SleeveScopeDisplayName = null,
    [property: JsonPropertyName("vehicleScopeId")] string? VehicleScopeId = null,
    [property: JsonPropertyName("vehicleScopeDisplayName")] string? VehicleScopeDisplayName = null,
    LedgerDimensionSetDto? Dimensions = null,
    string? TotalDebitsExact = null,
    string? TotalCreditsExact = null)
{
    // Older snapshots carry only the decimals. Validate any supplied exact text on read,
    // then derive it on every write so a record copy cannot retain stale amounts.
    public decimal TotalDebits { get; init; } = ValidateTotal(TotalDebits, TotalDebitsExact);
    public decimal TotalCredits { get; init; } = ValidateTotal(TotalCredits, TotalCreditsExact);

    public string TotalDebitsExact => FormatTotal(TotalDebits);
    public string TotalCreditsExact => FormatTotal(TotalCredits);

    private static string FormatTotal(decimal value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static decimal ValidateTotal(decimal value, string? exact)
    {
        if (exact is not null && !string.Equals(exact, FormatTotal(value), StringComparison.Ordinal))
        {
            throw new System.Text.Json.JsonException("The exact journal total does not match the decimal total.");
        }

        return value;
    }
}

/// <summary>
/// Comparison row used when reviewing multiple runs side by side.
/// </summary>
public sealed record StrategyRunComparison(
    string RunId,
    string StrategyName,
    StrategyRunMode Mode,
    StrategyRunEngine Engine,
    StrategyRunStatus Status,
    decimal? NetPnl,
    decimal? TotalReturn,
    decimal? FinalEquity,
    decimal? MaxDrawdown,
    double? SharpeRatio,
    int FillCount,
    DateTimeOffset LastUpdatedAt,
    StrategyRunPromotionState PromotionState = StrategyRunPromotionState.None,
    bool HasLedger = false,
    bool HasAuditTrail = false,
    IReadOnlyList<string>? CompatibilityWarnings = null,
    StrategyRunArtifactCompleteness? ArtifactCompleteness = null)
{
    /// <summary>What a backtest was run on; null when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyRunDataBasisDto? DataBasis { get; init; }

    public WorkstationFinancialValueDto NetPnlValue => WorkstationFinancialValueDto.FromDecimal(NetPnl, "NetPnl");
    public WorkstationFinancialValueDto TotalReturnValue => WorkstationFinancialValueDto.FromDecimal(TotalReturn, "TotalReturn");

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SharpeMethodology { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceMixHash { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecurityInputsHash { get; init; }

    public string? FinancingCoverageStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? RunAttributedMarginInterest { get; init; }
}

/// <summary>
/// Completeness indicator for run artifacts used by comparison workflows.
/// </summary>
public sealed record StrategyRunArtifactCompleteness(
    bool HasPortfolio,
    bool HasLedger,
    bool HasCashFlow,
    bool HasFills,
    bool HasAuditTrail);



/// <summary>Projection mode for workstation run timeline queries.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunTimelineProjection>))]
public enum StrategyRunTimelineProjection : byte
{
    Flat,
    Lineage
}

/// <summary>Promotion/lineage event type emitted on strategy run timelines.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunLineageEventType>))]
public enum StrategyRunLineageEventType : byte
{
    RunStarted,
    RunCompleted,
    PromotionDecision,
    CrossModeTransition,
    ReplayVerified
}

/// <summary>Filter options used for workstation run history retrieval.</summary>
public sealed record StrategyRunHistoryQuery(
    IReadOnlyList<StrategyRunMode>? Modes = null,
    StrategyRunStatus? Status = null,
    string? StrategyId = null,
    int Limit = 50);

/// <summary>Merged run timeline entry used by research and trading surfaces.</summary>
public sealed record StrategyRunTimelineEntry(
    string RunId,
    string StrategyId,
    string StrategyName,
    StrategyRunMode Mode,
    StrategyRunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset LastUpdatedAt,
    decimal? NetPnl,
    decimal? TotalReturn,
    int FillCount);


/// <summary>Cross-mode transition metadata for lineage timeline events.</summary>
public sealed record StrategyRunCrossModeTransitionMetadata(
    StrategyRunMode? SourceMode = null,
    StrategyRunMode? TargetMode = null,
    string? SourceRunId = null,
    string? TargetRunId = null,
    string? PromotionReference = null,
    string? ReplayAuditReference = null,
    DateTimeOffset? ReplayVerifiedAt = null,
    bool? HasReplayAudit = null);

/// <summary>Lineage timeline event grouped by canonical run identity.</summary>
public sealed record StrategyRunLineageTimelineEntry(
    string? CanonicalRunKey = null,
    string? ParentCanonicalRunKey = null,
    string? RunId = null,
    string? StrategyId = null,
    string? StrategyName = null,
    StrategyRunMode? Mode = null,
    StrategyRunStatus? Status = null,
    DateTimeOffset? EventTimestamp = null,
    StrategyRunLineageEventType? EventType = null,
    string? PromotionDecision = null,
    StrategyRunCrossModeTransitionMetadata? CrossModeTransition = null);

/// <summary>
/// Normalized cross-mode run comparison DTO that includes the full set of
/// <c>BacktestMetrics</c> fields plus equity curve data and parentage chain info.
/// Returned by <c>GET /api/strategies/runs/compare?ids=a,b</c>.
/// Defined nonfinite outcomes retain the SDK's named JSON values: positive infinity for
/// loss-free profit factor or downside-free Sortino, and NaN for unavailable XIRR.
/// </summary>
public sealed record RunComparisonDto(
    string RunId,
    string? ParentRunId,
    string StrategyName,
    StrategyRunMode Mode,
    StrategyRunEngine Engine,
    StrategyRunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    decimal? NetPnl,
    decimal? TotalReturn,
    decimal? AnnualizedReturn,
    decimal? FinalEquity,
    double? SharpeRatio,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double? SortinoRatio,
    double? CalmarRatio,
    decimal? MaxDrawdown,
    decimal? MaxDrawdownPercent,
    /// <summary>Null when the run did not keep it. A zero here is a measured zero.</summary>
    int? MaxDrawdownRecoveryDays,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double? ProfitFactor,
    double? WinRate,
    int TotalTrades,
    int WinningTrades,
    /// <summary>Null when the run did not keep it. A zero here is a measured zero.</summary>
    int? LosingTrades,
    int FillCount,
    decimal TotalCommissions,
    /// <summary>
    /// Margin interest charged to the run, or <see langword="null"/> when financing coverage is
    /// unavailable (see <c>FinancingCoverageStatus</c>): a zero here would read as a measured zero.
    /// </summary>
    decimal? TotalMarginInterest,
    /// <summary>Null when the run did not keep it. A zero here is a measured zero.</summary>
    decimal? TotalShortRebates,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double? Xirr,
    EquityCurveSummary? EquityCurve,
    DateTimeOffset LastUpdatedAt,
    StrategyRunPromotionState PromotionState = StrategyRunPromotionState.None,
    bool HasLedger = false,
    bool HasAuditTrail = false,
    string ContinuityStatus = "Unknown",
    int ReconciliationBreakCount = 0,
    ReconciliationBreakSeverity ReconciliationHighestSeverity = ReconciliationBreakSeverity.Info,
    bool HasLedgerEntryCoverage = false,
    string LedgerCoverageStatus = "Missing",
    string CashFlowHealth = "Missing",
    IReadOnlyList<string>? CompatibilityWarnings = null,
    StrategyRunArtifactCompleteness? ArtifactCompleteness = null)
{
    public WorkstationFinancialValueDto NetPnlValue => WorkstationFinancialValueDto.FromDecimal(NetPnl, "NetPnl");
    public WorkstationFinancialValueDto TotalReturnValue => WorkstationFinancialValueDto.FromDecimal(TotalReturn, "TotalReturn");

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SharpeMethodology { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceMixHash { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecurityInputsHash { get; init; }

    public string? FinancingCoverageStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? RunAttributedMarginInterest { get; init; }
}

/// <summary>Request to compare multiple strategy runs side by side.</summary>
public sealed record RunComparisonRequest(
    IReadOnlyList<string> RunIds,
    IReadOnlyList<string>? Modes = null);

/// <summary>Request to diff two strategy runs.</summary>
public sealed record RunDiffRequest(string BaseRunId, string TargetRunId);

/// <summary>Result of a run-vs-run diff showing position, parameter, and metric changes.</summary>
public sealed record StrategyRunDiff(
    string BaseRunId,
    string TargetRunId,
    string BaseStrategyName,
    string TargetStrategyName,
    IReadOnlyList<PositionDiffEntry> AddedPositions,
    IReadOnlyList<PositionDiffEntry> RemovedPositions,
    IReadOnlyList<PositionDiffEntry> ModifiedPositions,
    IReadOnlyList<ParameterDiff> ParameterChanges,
    MetricsDiff Metrics,
    IReadOnlyList<string>? CompatibilityWarnings = null,
    StrategyRunArtifactCompleteness? BaseArtifactCompleteness = null,
    StrategyRunArtifactCompleteness? TargetArtifactCompleteness = null,
    StrategyRunMode? BaseMode = null,
    StrategyRunMode? TargetMode = null,
    StrategyRunEngine? BaseEngine = null,
    StrategyRunEngine? TargetEngine = null,
    string? BaseStrategyId = null,
    string? TargetStrategyId = null,
    string? BaseStrategyVersion = null,
    string? TargetStrategyVersion = null,
    string LineageRelation = "Unrelated",
    string CompatibilityLevel = StrategyRunCompatibilityLevels.NotEstablished)
{
    /// <summary>Parts of the dates, instruments, starting capital and data that differ or are not recorded for both runs.</summary>
    public IReadOnlyList<StrategyRunBasisIssue> BasisIssues { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseStrategyArtifactId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetStrategyArtifactId { get; init; }

    /// <summary>Retained rows whose symbol or financial basis prevents a unique comparison.</summary>
    public IReadOnlyList<UnresolvedPositionComparison> UnresolvedPositions { get; init; } = [];

    /// <summary>
    /// Cost, fill, and corporate-action settings that differ between the two runs, in display order.
    /// Empty when both runs used the same assumptions; null when either run has none recorded or
    /// derivable, so a difference cannot be ruled out. Kept outside the primary constructor so the
    /// established CLR constructor and deconstruction signatures remain compatible.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ExecutionAssumptionChange>? AssumptionChanges { get; init; }
}

/// <summary>
/// One execution-assumption setting that differs between two runs. Values are invariant-culture
/// display text (for example <c>5 bps</c> or <c>Uncapped</c>) so both clients show them unchanged.
/// </summary>
public sealed record ExecutionAssumptionChange(
    string Key,
    string Label,
    string BaseValue,
    string TargetValue);

/// <summary>A single position change between two runs.</summary>
public sealed record PositionDiffEntry(
    string Symbol,
    long BaseQuantity,
    long TargetQuantity,
    decimal BasePnl,
    decimal TargetPnl,
    string ChangeType)
{
    public PositionDiffObservation? BaseObservation { get; init; }
    public PositionDiffObservation? TargetObservation { get; init; }
    public IReadOnlyList<string> ChangedFields { get; init; } = [];
}

/// <summary>Reported snapshot values. Price and profit denominations are not established by this receipt.</summary>
[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record PositionDiffObservation(
    decimal Quantity, decimal AverageCostBasis, decimal RealizedPnl, decimal UnrealizedPnl,
    DateTimeOffset AsOf, string? LedgerCurrency, string? QuantityUnit)
{
    public decimal TotalPnl => RealizedPnl + UnrealizedPnl;
}

/// <summary>Unpaired observations, preserved without selecting a candidate or computing a delta.</summary>
public sealed record UnresolvedPositionComparison(
    string Symbol, string Reason,
    IReadOnlyList<PositionDiffObservation> BaseObservations, IReadOnlyList<PositionDiffObservation> TargetObservations);

/// <summary>A single parameter change between two runs.</summary>
public sealed record ParameterDiff(
    string Key,
    string? BaseValue,
    string? TargetValue);

/// <summary>High-level metrics delta between two runs.</summary>
public sealed record MetricsDiff(
    decimal? NetPnlDelta,
    decimal? TotalReturnDelta,
    int? FillCountDelta,
    decimal? BaseNetPnl,
    decimal? TargetNetPnl,
    decimal? BaseTotalReturn,
    decimal? TargetTotalReturn,
    decimal? FinalEquityDelta = null,
    decimal? MaxDrawdownDelta = null,
    double? SharpeRatioDelta = null,
    decimal? BaseFinalEquity = null,
    decimal? TargetFinalEquity = null,
    decimal? BaseMaxDrawdown = null,
    decimal? TargetMaxDrawdown = null,
    double? BaseSharpeRatio = null,
    double? TargetSharpeRatio = null,
    WorkstationFinancialValueDto? NetPnlDeltaValue = null,
    WorkstationFinancialValueDto? TotalReturnDeltaValue = null,
    WorkstationFinancialValueDto? BaseNetPnlValue = null,
    WorkstationFinancialValueDto? TargetNetPnlValue = null,
    WorkstationFinancialValueDto? BaseTotalReturnValue = null,
    WorkstationFinancialValueDto? TargetTotalReturnValue = null);

// ---------------------------------------------------------------------------
// Track C drill-in models
// ---------------------------------------------------------------------------

/// <summary>A single point on the portfolio equity curve.</summary>
public sealed record EquityCurvePoint(
    DateOnly Date,
    decimal TotalEquity,
    decimal Cash,
    decimal DailyReturn,
    decimal DrawdownFromPeak,
    decimal DrawdownFromPeakPercent);

/// <summary>Full equity curve with summary drawdown statistics for one run.
/// Downside-free Sortino retains positive infinity as the named JSON string.</summary>
public sealed record EquityCurveSummary(
    string RunId,
    decimal InitialEquity,
    decimal FinalEquity,
    decimal MaxDrawdown,
    decimal MaxDrawdownPercent,
    int MaxDrawdownRecoveryDays,
    double SharpeRatio,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double SortinoRatio,
    IReadOnlyList<EquityCurvePoint> Points,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SharpeMethodology = null,
    WorkstationFinancialValueDto? InitialEquityValue = null,
    WorkstationFinancialValueDto? FinalEquityValue = null);

/// <summary>A single executed fill from a strategy run.</summary>
public sealed record RunFillEntry(
    Guid FillId,
    Guid OrderId,
    string Symbol,
    long FilledQuantity,
    decimal FillPrice,
    decimal Commission,
    DateTimeOffset FilledAt,
    string? AccountId);

/// <summary>Trade-level fill list for one run.</summary>
/// <param name="RunId">The run the fills belong to.</param>
/// <param name="Mode">The run mode.</param>
/// <param name="TotalFills">
/// Number of fills the run produced. For a run whose fill rows were not retained this is the
/// true count recorded at retention time, not the (empty) length of <paramref name="Fills"/>.
/// </param>
/// <param name="TotalCommissions">
/// Commissions across the run's fills. For a run whose fill rows were not retained this is the
/// run-level commission total from the retained metrics, not a sum of <paramref name="Fills"/>.
/// </param>
/// <param name="Fills">The retained fill rows, ordered by fill time. Empty when rows were not retained.</param>
/// <param name="FillRowsRetained">
/// <c>false</c> when the run was size-bounded before storage (research runs) and its fill rows
/// were dropped; <paramref name="Fills"/> is then empty even though the run filled.
/// </param>
/// <param name="RetainedFillCount">
/// The number of fills the run actually produced, whether or not the rows were retained.
/// </param>
public sealed record RunFillSummary(
    string RunId,
    StrategyRunMode Mode,
    int TotalFills,
    decimal TotalCommissions,
    IReadOnlyList<RunFillEntry> Fills,
    bool FillRowsRetained,
    int RetainedFillCount);

/// <summary>Per-symbol P&amp;L attribution for one run.</summary>
public sealed record SymbolAttributionEntry(
    string Symbol,
    decimal RealizedPnl,
    decimal UnrealizedPnl,
    decimal TotalPnl,
    int TradeCount,
    decimal Commissions,
    decimal MarginInterestAllocated);

/// <summary>Complete attribution breakdown for one run.</summary>
public sealed record RunAttributionSummary(
    string RunId,
    StrategyRunMode Mode,
    decimal TotalRealizedPnl,
    decimal TotalUnrealizedPnl,
    decimal TotalCommissions,
    IReadOnlyList<SymbolAttributionEntry> BySymbol);

// ---------------------------------------------------------------------------
// Cash-flow projection models
// ---------------------------------------------------------------------------

/// <summary>A single historical cash-flow entry from a strategy run.</summary>
public sealed record CashFlowEntryDto(
    DateTimeOffset Timestamp,
    decimal Amount,
    string EventKind,
    string? Symbol,
    string Currency,
    string? AccountId,
    string? Description);

/// <summary>A single time-bucket within a projected cash ladder.</summary>
public sealed record CashLadderBucketDto(
    DateTimeOffset BucketStart,
    DateTimeOffset BucketEnd,
    decimal ProjectedInflows,
    decimal ProjectedOutflows,
    decimal NetFlow,
    string Currency,
    int EventCount);

/// <summary>Time-bucketed forward view of projected cash flows for one run.</summary>
public sealed record RunCashLadder(
    DateTimeOffset AsOf,
    string Currency,
    int BucketDays,
    decimal TotalProjectedInflows,
    decimal TotalProjectedOutflows,
    decimal NetPosition,
    IReadOnlyList<CashLadderBucketDto> Buckets);

/// <summary>
/// Cash-flow projection summary for a strategy run.
/// <para>Includes both the raw historical entries and a time-bucketed cash ladder
/// computed by the F# <c>CashLadder.build</c> module.</para>
/// </summary>
public sealed record RunCashFlowSummary(
    string RunId,
    DateTimeOffset AsOf,
    string Currency,
    int TotalEntries,
    decimal TotalInflows,
    decimal TotalOutflows,
    decimal NetCashFlow,
    IReadOnlyList<CashFlowEntryDto> Entries,
    RunCashLadder Ladder);

/// <summary>
/// Composite portfolio drill-in payload that keeps attribution, drawdown, cash-flow, and trade slices
/// aligned under one additive, versioned contract.
/// </summary>
public sealed record RunPortfolioDrillInSummary(
    string SchemaVersion,
    string RunId,
    DateTimeOffset AsOf,
    string Currency,
    StrategyRunMode Mode,
    RunAttributionSummary? Attribution,
    EquityCurveSummary? DrawdownProfile,
    RunCashFlowSummary? CashFlow,
    RunFillSummary? Trades,
    StrategyRunSummary? Summary = null,
    PortfolioSummary? Portfolio = null,
    IReadOnlyList<string>? FailedSections = null,
    string? CurrencySource = null);

/// <summary>
/// Lightweight run identity used to connect Strategy, Trading, and Accounting flows.
/// </summary>
public sealed record StrategyRunContinuityLink(
    string RunId,
    string StrategyId,
    string StrategyName,
    StrategyRunMode Mode,
    StrategyRunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    StrategyRunPromotionState PromotionState,
    string? FundProfileId = null,
    string? FundDisplayName = null);

/// <summary>
/// Parent/child run linkage used by shared continuity drill-ins.
/// </summary>
public sealed record StrategyRunContinuityLineage(
    string? ParentRunId,
    StrategyRunContinuityLink? ParentRun,
    IReadOnlyList<StrategyRunContinuityLink> ChildRuns);

/// <summary>
/// Compact cash-flow digest attached to a continuity drill-in.
/// </summary>
public sealed record StrategyRunCashFlowDigest(
    DateTimeOffset AsOf,
    string Currency,
    int TotalEntries,
    decimal TotalInflows,
    decimal TotalOutflows,
    decimal NetCashFlow,
    decimal ProjectedNetPosition,
    int BucketCount,
    DateTimeOffset? NextBucketStart = null,
    DateTimeOffset? NextBucketEnd = null,
    decimal? NextBucketNetFlow = null);

/// <summary>
/// Machine-readable continuity warning for shared run-centered workflows.
/// Known warning codes include:
/// missing-portfolio, missing-ledger, missing-cash-flow, missing-reconciliation, as-of-drift,
/// open-reconciliation-breaks, security-coverage, lineage-parent-source-mismatch,
/// lineage-missing-parent-with-source, promotion-target-run-missing, and
/// promotion-lineage-shape-inconsistent.
/// </summary>
public sealed record StrategyRunContinuityWarning(
    string Code,
    StrategyRunContinuityWarningSeverity Severity,
    string Message,
    string SourceSeam);

[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunContinuityWarningSeverity>))]
public enum StrategyRunContinuityWarningSeverity : byte
{
    Info,
    Warning,
    Critical
}

[JsonConverter(typeof(JsonStringEnumConverter<StrategyRunContinuitySeamHealthStatus>))]
public enum StrategyRunContinuitySeamHealthStatus : byte
{
    Healthy,
    Missing,
    Stale
}

/// <summary>
/// Continuity posture across run, portfolio, ledger, cash-flow, and reconciliation seams.
/// </summary>
public sealed record StrategyRunContinuityStatus(
    bool HasRun,
    StrategyRunContinuitySeamHealthStatus RunHealth,
    bool HasFills,
    StrategyRunContinuitySeamHealthStatus FillsHealth,
    bool HasPortfolio,
    StrategyRunContinuitySeamHealthStatus PortfolioHealth,
    bool HasLedger,
    StrategyRunContinuitySeamHealthStatus LedgerHealth,
    bool HasCashFlow,
    StrategyRunContinuitySeamHealthStatus CashFlowHealth,
    bool HasReconciliation,
    StrategyRunContinuitySeamHealthStatus ReconciliationHealth,
    int AsOfDriftMinutes,
    int OpenReconciliationBreaks,
    int SecurityCoverageIssueCount,
    bool HasWarnings,
    IReadOnlyList<StrategyRunContinuityWarning> Warnings);

/// <summary>
/// Canonical shared continuity drill-in contract used by Strategy, Trading, and Accounting run drill-ins.
/// </summary>
public record StrategyRunContinuityDto(
    StrategyRunDetail Run,
    StrategyRunContinuityLineage Lineage,
    StrategyRunCashFlowDigest? CashFlow,
    ReconciliationRunSummary? Reconciliation,
    StrategyRunContinuityStatus ContinuityStatus);

/// <summary>
/// Backward-compatible alias for <see cref="StrategyRunContinuityDto"/>.
/// </summary>
public sealed record StrategyRunContinuityDetail(
    StrategyRunDetail Run,
    StrategyRunContinuityLineage Lineage,
    StrategyRunCashFlowDigest? CashFlow,
    ReconciliationRunSummary? Reconciliation,
    StrategyRunContinuityStatus ContinuityStatus)
    : StrategyRunContinuityDto(Run, Lineage, CashFlow, Reconciliation, ContinuityStatus);

// ---------------------------------------------------------------------------
// Lot-level tracking read models
// ---------------------------------------------------------------------------

/// <summary>
/// Workstation-facing summary of a single open lot for a strategy run.
/// </summary>
public sealed record OpenLotSummary(
    Guid LotId,
    string Symbol,
    long Quantity,
    decimal EntryPrice,
    DateTimeOffset OpenedAt,
    decimal CurrentUnrealizedPnl,
    bool IsLongTerm,
    string? AccountId = null);

/// <summary>
/// Workstation-facing summary of a closed lot for a strategy run.
/// </summary>
public sealed record ClosedLotSummary(
    Guid LotId,
    string Symbol,
    long Quantity,
    decimal EntryPrice,
    decimal ClosePrice,
    DateTimeOffset OpenedAt,
    DateTimeOffset ClosedAt,
    decimal RealizedPnl,
    bool IsLongTerm,
    string? AccountId = null);

/// <summary>
/// Lot history for a single strategy run, optionally filtered to one symbol.
/// </summary>
public sealed record RunLotSummary(
    string RunId,
    int TotalOpenLots,
    int TotalClosedLots,
    decimal TotalRealizedPnl,
    IReadOnlyList<OpenLotSummary> OpenLots,
    IReadOnlyList<ClosedLotSummary> ClosedLots);
