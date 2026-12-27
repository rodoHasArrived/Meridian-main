using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

[JsonConverter(typeof(JsonStringEnumConverter<OperatorWorkItemKindDto>))]
public enum OperatorWorkItemKindDto
{
    PaperReplay = 0,
    PromotionReview = 1,
    BrokerageSync = 2,
    SecurityMasterCoverage = 3,
    ReconciliationBreak = 4,
    ReportPackApproval = 5,
    ProviderTrustGate = 6,
    ExecutionControl = 7,
    LedgerPeriodClose = 8,
    BrokerExecutionReconciliation = 9,
    RunEvidenceGap = 10,
    /// <summary>A monitored discovery screen's shortlist changed, or its rerun failed, and awaits review.</summary>
    DiscoveryMembershipChange = 11,
    /// <summary>A paper or live run needs a reviewer: a review concludes against it, its review no longer describes it, or it ended unreviewed.</summary>
    StrategyRunReview = 12,
    /// <summary>An order the risk checks parked. It routes only after an operator other than its submitter approves it.</summary>
    RiskEscalationApproval = 13,
    /// <summary>The nightly restore check failed or stopped running, so backups may not be restorable.</summary>
    BackupRecovery = 14,
    /// <summary>A bank payment waiting for approval by an operator other than the one who started it.</summary>
    PaymentApproval = 15
}

[JsonConverter(typeof(JsonStringEnumConverter<OperatorWorkItemToneDto>))]
public enum OperatorWorkItemToneDto
{
    Info = 0,
    Success = 1,
    Warning = 2,
    Critical = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<TradingAcceptanceGateStatusDto>))]
public enum TradingAcceptanceGateStatusDto
{
    Ready = 0,
    ReviewRequired = 1,
    Blocked = 2,
    /// <summary>Gate status has not yet been evaluated.</summary>
    Unknown = 99
}

[JsonConverter(typeof(JsonStringEnumConverter<PortfolioLedgerWorkflowStatusDto>))]
public enum PortfolioLedgerWorkflowStatusDto
{
    Ready = 0,
    Partial = 1,
    Blocked = 2,
    DriftDetected = 3,
    AwaitingReconciliation = 4
}

public sealed record PortfolioLedgerDriftDto(
    string DriftType,
    string Detail,
    string RemediationHint);

public sealed record PortfolioLedgerWorkflowStatusSnapshotDto(
    PortfolioLedgerWorkflowStatusDto PortfolioLedgerReview,
    PortfolioLedgerWorkflowStatusDto Reconciliation,
    IReadOnlyList<PortfolioLedgerDriftDto> Drifts,
    string Summary);

public sealed record OperatorWorkItemDto(
    string WorkItemId,
    OperatorWorkItemKindDto Kind,
    string Label,
    string Detail,
    OperatorWorkItemToneDto Tone,
    DateTimeOffset CreatedAt,
    string? RunId = null,
    Guid? FundAccountId = null,
    string? AuditReference = null,
    string? Workspace = null,
    string? TargetRoute = null,
    string? TargetPageTag = null,
    string? Scope = null,
    string? RequiredSignoffRole = null,
    string? ToleranceProfileId = null,
    string? SignoffStatus = null)
{
    /// <summary>Alias for <see cref="Label"/> to satisfy operator-triage surface naming.</summary>
    public string Title => Label;

    /// <summary>Alias for <see cref="Detail"/> to satisfy operator-triage surface naming.</summary>
    public string Description => Detail;

    /// <summary>
    /// Deterministic priority score used by workstation clients to sort actionable queue items.
    /// </summary>
    public int PriorityScore { get; init; }

    /// <summary>
    /// Human-readable breakdown of the priority score factors for triage explainability.
    /// </summary>
    public string? PriorityExplanation { get; init; }

    /// <summary>
    /// The money the item is about, with its currency. Null means the amount is not known; it never
    /// means zero, and amounts in different currencies are not comparable.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OperatorWorkItemAmountDto? Amount { get; init; }
}

/// <summary>A signed amount in one declared currency.</summary>
public sealed record OperatorWorkItemAmountDto(decimal Value, string Currency)
{
    /// <summary>Invariant decimal text, so a browser keeps every digit.</summary>
    public string ValueExact => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

public sealed record OperatorInboxDto(
    DateTimeOffset AsOf,
    IReadOnlyList<OperatorWorkItemDto> Items,
    int CriticalCount,
    int WarningCount,
    int ReviewCount,
    string Summary)
{
    /// <summary>Compatibility alias for workstation readiness callers that still use the readiness work-item name.</summary>
    public IReadOnlyList<OperatorWorkItemDto> WorkItems => Items;
}

public sealed record TradingAcceptanceGateDto(
    string GateId,
    string Label,
    TradingAcceptanceGateStatusDto Status,
    string Detail,
    string? SessionId = null,
    string? RunId = null,
    string? AuditReference = null,
    string? Reason = null,
    DateTimeOffset? LastEvidenceAt = null,
    string? RequiredNextAction = null);

public sealed record TradingExecutionReconciliationBreakDto(
    string Kind,
    string Description,
    string? LocalOrderId,
    string? BrokerOrderId,
    string? ClientOrderId,
    string? Symbol,
    string? LocalValue,
    string? BrokerValue);

public sealed record TradingExecutionReconciliationReadinessDto(
    TradingAcceptanceGateStatusDto Status,
    string GatewayId,
    string BrokerDisplayName,
    bool BrokerHealthy,
    bool BrokerConnected,
    int MatchedOpenOrderCount,
    int BreakCount,
    DateTimeOffset ReconciledAt,
    string Detail,
    IReadOnlyList<TradingExecutionReconciliationBreakDto> Breaks);

public sealed record TradingLiveOperationRequirementDto(
    string RequirementId,
    string Label,
    TradingAcceptanceGateStatusDto Status,
    string Detail,
    string ChecklistItem,
    string? EvidenceReference,
    bool ChecklistSatisfied,
    bool EvidenceSatisfied,
    string? BlockerCode = null);

public sealed record EvidenceCompletenessSummaryDto(
    TradingAcceptanceGateStatusDto Status,
    int ReadyGateCount,
    int TotalGateCount,
    int CriticalWorkItemCount,
    int WarningWorkItemCount,
    int ScorePercent,
    IReadOnlyList<string> BlockingGateIds,
    IReadOnlyList<string> ReviewGateIds,
    IReadOnlyList<string> MissingEvidenceIds,
    IReadOnlyList<string>? ReadyGateIds = null)
{
    public int BlockingIssueCount { get; init; }
    public int WarningIssueCount { get; init; }
    public IReadOnlyList<string> OrphanEvidenceIds { get; init; } = [];
}

public sealed record TradingPaperSessionReadinessDto(
    string SessionId,
    string StrategyId,
    string? StrategyName,
    bool IsActive,
    decimal InitialCash,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ClosedAt,
    int SymbolCount,
    int OrderCount,
    int PositionCount,
    decimal? PortfolioValue)
{
    public int FillCount { get; init; }

    public int LedgerEntryCount { get; init; }

    public DateTimeOffset? LastFillAt { get; init; }

    public DateTimeOffset? LastOrderUpdatedAt { get; init; }
}

public sealed record TradingReplayReadinessDto(
    string SessionId,
    string ReplaySource,
    bool IsConsistent,
    int ComparedFillCount,
    int ComparedOrderCount,
    int ComparedLedgerEntryCount,
    DateTimeOffset VerifiedAt,
    DateTimeOffset? LastPersistedFillAt,
    DateTimeOffset? LastPersistedOrderUpdateAt,
    string? VerificationAuditId,
    IReadOnlyList<string> MismatchReasons,
    string DriftStatus,
    string RequiredNextAction);

public sealed record TradingControlEvidenceDto(
    string AuditId,
    string Category,
    string Action,
    string Outcome,
    DateTimeOffset OccurredAt,
    string? Actor,
    string Scope,
    string Reason,
    bool IsExplained,
    IReadOnlyList<string> MissingFields,
    string? RunId = null,
    string? Symbol = null,
    string? OrderId = null,
    string? CorrelationId = null);

public sealed record TradingControlReadinessDto(
    bool CircuitBreakerOpen,
    string? CircuitBreakerReason,
    string? CircuitBreakerChangedBy,
    DateTimeOffset? CircuitBreakerChangedAt,
    int ManualOverrideCount,
    int SymbolLimitCount,
    decimal? DefaultMaxPositionSize)
{
    public IReadOnlyList<TradingControlEvidenceDto> RecentEvidence { get; init; } = [];

    public int ExplainableEvidenceCount { get; init; }

    public int UnexplainedEvidenceCount { get; init; }

    public IReadOnlyList<string> ExplainabilityWarnings { get; init; } = [];

    /// <summary>Pre-trade limits that approve every order because no value is set.</summary>
    public IReadOnlyList<InactiveRiskControlDto> InactiveControls { get; init; } = [];
}

/// <summary>A pre-trade limit that currently checks nothing.</summary>
/// <param name="RequiredForLive">When true, live orders are refused until the limit is set.</param>
public sealed record InactiveRiskControlDto(string RuleName, string Detail, bool RequiredForLive);

public sealed record TradingPromotionReadinessDto(
    string State,
    string Reason,
    bool RequiresReview,
    string? SourceRunId,
    string? TargetRunId,
    string? SuggestedNextMode,
    string? AuditReference,
    string? ApprovalStatus,
    string? ManualOverrideId,
    string? ApprovedBy,
    IReadOnlyList<string>? ApprovalChecklist = null,
    IReadOnlyList<string>? EvidenceReferences = null);

public sealed record TradingOperatorSignoffReadinessDto(
    string Status,
    bool RequiredBeforeDk1Exit,
    IReadOnlyList<string> RequiredOwners,
    IReadOnlyList<string> SignedOwners,
    IReadOnlyList<string> MissingOwners,
    DateTimeOffset? CompletedAt,
    string? SourcePath);

public sealed record TradingTrustGateSampleReviewDto(
    string SampleId,
    string Provider,
    string RequiredStep,
    string StepStatus,
    string Status,
    bool Observed,
    IReadOnlyList<string> MissingRequirements,
    IReadOnlyList<string> EvidenceAnchors,
    string AcceptanceCheck);

public sealed record TradingTrustGateEvidenceDocumentDto(
    string Name,
    string Gate,
    string Path,
    bool Exists,
    string Status,
    IReadOnlyList<string> MissingRequirements);

public sealed record TradingTrustGateContractReadinessDto(
    string ContractId,
    string DocumentPath,
    string Status,
    IReadOnlyList<string> RequiredPayloadFields,
    IReadOnlyList<string> RequiredReasonCodes,
    IReadOnlyList<string> RequiredMetrics,
    bool? FpFnReviewRequired,
    IReadOnlyList<string> MissingRequirements);

public sealed record TradingTrustGateReadinessDto(
    string GateId,
    string Status,
    bool ReadyForOperatorReview,
    bool OperatorSignoffRequired,
    string OperatorSignoffStatus,
    DateTimeOffset? GeneratedAt,
    string? PacketPath,
    string? SourceSummary,
    int RequiredSampleCount,
    int ReadySampleCount,
    int ValidatedEvidenceDocumentCount,
    IReadOnlyList<string> RequiredOwners,
    IReadOnlyList<string> Blockers,
    string Detail,
    TradingOperatorSignoffReadinessDto? OperatorSignoff = null)
{
    public IReadOnlyList<TradingTrustGateSampleReviewDto> SampleReviews { get; init; } = [];

    public IReadOnlyList<TradingTrustGateEvidenceDocumentDto> EvidenceDocuments { get; init; } = [];

    public TradingTrustGateContractReadinessDto? TrustRationaleContract { get; init; }

    public TradingTrustGateContractReadinessDto? BaselineThresholdContract { get; init; }

    public string? CalibrationVersion { get; init; }

    public DateTimeOffset? CalibrationValidatedAt { get; init; }

    public string? PromotionPosture { get; init; }

    /// <summary>The run this packet was generated to support for live promotion; null when it names none.</summary>
    public string? PromotionSubjectRunId { get; init; }

    /// <summary>Input hash of <see cref="PromotionSubjectRunId"/> as the packet recorded it.</summary>
    public string? PromotionSubjectInputHashSha256 { get; init; }
}

public sealed record TradingReportPackReadinessDto(
    TradingAcceptanceGateStatusDto Status,
    string Detail,
    string? FundProfileId,
    Guid? ReportId,
    DateTimeOffset? GeneratedAt,
    IReadOnlyList<string> RelatedRunIds,
    int ArtifactCount,
    int WarningCount,
    string? ManifestPath);


public sealed record ProviderPromotionChecklistDto(
    bool ContractCompatibilityValidated,
    bool FocusedAdapterTestsValidated,
    bool ReplayEvidenceGenerated,
    bool DegradationCalibrationOutputValidated,
    bool ReadyForPaperEnablement,
    bool ReadyForLiveEnablement,
    IReadOnlyList<string> Blockers,
    string? EvidenceBundlePath,
    DateTimeOffset EvaluatedAt);

public sealed record TradingOperatorReadinessDto(
    DateTimeOffset AsOf,
    TradingPaperSessionReadinessDto? ActiveSession,
    IReadOnlyList<TradingPaperSessionReadinessDto> Sessions,
    TradingReplayReadinessDto? Replay,
    TradingControlReadinessDto Controls,
    TradingPromotionReadinessDto? Promotion,
    TradingTrustGateReadinessDto TrustGate,
    WorkstationBrokerageSyncStatusDto? BrokerageSync,
    IReadOnlyList<OperatorWorkItemDto> WorkItems,
    IReadOnlyList<string> Warnings)
{
    public TradingAcceptanceGateStatusDto OverallStatus { get; init; } = TradingAcceptanceGateStatusDto.ReviewRequired;

    public bool ReadyForPaperOperation { get; init; }

    public bool ReadyForLiveOperation { get; init; }

    public IReadOnlyList<string> LiveOperationBlockers { get; init; } = [];

    public IReadOnlyList<TradingLiveOperationRequirementDto> LiveOperationRequirements { get; init; } = [];

    public IReadOnlyList<TradingAcceptanceGateDto> AcceptanceGates { get; init; } = [];

    public TradingReportPackReadinessDto? ReportPack { get; init; }

    public EvidenceCompletenessSummaryDto? EvidenceCompleteness { get; init; }

    public DateTimeOffset SnapshotMaterializedAt { get; init; }

    public string SnapshotVersion { get; init; } = string.Empty;

    public ProviderPromotionChecklistDto? ProviderPromotionChecklist { get; init; }

    public PortfolioLedgerWorkflowStatusSnapshotDto? PortfolioLedgerWorkflowStatus { get; init; }

    public TradingExecutionReconciliationReadinessDto? ExecutionReconciliation { get; init; }

    public TradingBrokerageRecoveryDto? BrokerageRecovery { get; init; }

    /// <summary>
    /// Fill-to-ledger handoff posture. Null when the host composes no handoff status source.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TradingAccountingHandoffReadinessDto? AccountingHandoff { get; init; }
}

/// <summary>One accepted fill that is not yet booked to the ledger.</summary>
public sealed record TradingAccountingHandoffIssueDto(
    Guid FillId,
    string OrderId,
    string Symbol,
    string Stage,
    DateTimeOffset RetainedAt,
    int FailureCount,
    string LastFailure,
    DateTimeOffset? LastAttemptAt);

/// <summary>
/// Whether fills on this host are booked to a ledger, and which accepted fills are not yet booked.
/// <see cref="State"/> is one of NotConnected, Healthy, Degraded, Stopped or Unavailable.
/// </summary>
public sealed record TradingAccountingHandoffReadinessDto(
    string State,
    string Detail,
    string? PostingScope,
    int PendingPostingCount,
    int FailedPostingCount,
    int RetainedHandoffFailureCount,
    IReadOnlyList<TradingAccountingHandoffIssueDto> Issues);

/// <summary>Coverage of one requested read. TargetRoute is the scoped GET that supplies the evidence.</summary>
public sealed record StrategyRunEvidenceSourceDto(string Source, string State, string TargetRoute)
{
    public const string Observed = "observed";
    public const string ObservedEmpty = "observed-empty";
    public const string Unavailable = "unavailable";
}

public sealed record StrategyRunReviewPacketDto(
    string RunId,
    DateTimeOffset GeneratedAt,
    StrategyRunDetail Run,
    StrategyRunContinuityDetail? Continuity,
    RunFillSummary? Fills,
    RunAttributionSummary? Attribution,
    WorkstationBrokerageSyncStatusDto? BrokerageSync,
    IReadOnlyList<OperatorWorkItemDto> WorkItems,
    IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<StrategyRunEvidenceSourceDto> EvidenceSources { get; init; } = [];
}
