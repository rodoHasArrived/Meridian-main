using Meridian.Contracts.Workstation;

namespace Meridian.Wpf.Models;

public enum FundReconciliationQueueView : byte
{
    BreakQueue = 0,
    Runs = 1
}

public enum FundReconciliationBreakQueueFilter : byte
{
    Open = 0,
    InReview = 1,
    All = 2
}

public enum FundReconciliationScopeFilter : byte
{
    All = 0,
    Strategy = 1,
    Account = 2
}

public enum FundReconciliationSourceType : byte
{
    StrategyRun = 0,
    AccountRun = 1,
    BankStatement = 2
}

public enum FundReconciliationReadAvailability : byte
{
    Available = 0,
    Degraded = 1,
    Unavailable = 2
}

public sealed record FundReconciliationReadResult(
    ReconciliationSummary Summary,
    int KnownRunCount,
    int MissingRunCount,
    int UnavailableRunCount)
{
    public FundReconciliationReadAvailability Availability => UnavailableRunCount switch
    {
        0 => FundReconciliationReadAvailability.Available,
        _ when UnavailableRunCount >= KnownRunCount => FundReconciliationReadAvailability.Unavailable,
        _ => FundReconciliationReadAvailability.Degraded
    };
}

public sealed record FundReconciliationWorkbenchSnapshot(
    ReconciliationSummary Summary,
    ReconciliationCalibrationSummaryDto? CalibrationSummary,
    IReadOnlyList<FundReconciliationCalibrationProfileRow> CalibrationProfiles,
    IReadOnlyList<FundReconciliationBreakQueueRow> BreakQueueItems,
    IReadOnlyList<FundReconciliationRunRow> RunRows,
    DateTimeOffset RefreshedAt,
    int InReviewBreakCount,
    FundReconciliationReadAvailability ReadAvailability,
    int KnownRunCount,
    int MissingRunCount,
    int UnavailableRunCount,
    bool BreakQueueReadAvailable,
    bool CalibrationReadAvailable)
{
    /// <summary>Governed root-cause and resolution-code taxonomy; null when the server did not supply it.</summary>
    public ReconciliationTaxonomySnapshot? CaseTaxonomy { get; init; }
}

/// <summary>
/// The governed decision an operator records when resolving a break: a root cause and a resolution code
/// from the server taxonomy, plus an optional evidence reference such as <c>journal:JE-1042</c>.
/// </summary>
public sealed record FundReconciliationResolutionDecision(
    string RootCauseCode,
    string ResolutionCode,
    string? EvidenceReference = null);

/// <summary>Governed casework actions the desktop offers beyond review, resolve and dismiss (reconciliation-006).</summary>
public enum FundReconciliationCaseworkAction : byte
{
    Assign = 0,
    Waive = 1,
    Supersede = 2,
    SignOff = 3,
    Reopen = 4
}

/// <summary>
/// One governed casework request. The server stays authoritative: waive and supersede need a reason,
/// evidence and an independent approver; sign-off needs a different operator from the resolver unless
/// privileged with a reason; reopen is privileged and needs a reason.
/// </summary>
public sealed record FundReconciliationCaseworkRequest(
    FundReconciliationCaseworkAction Action,
    string OperatorName,
    string? Reason = null,
    string? Assignee = null,
    string? EvidenceReference = null,
    string? ApprovalActor = null,
    string? ApprovalReference = null,
    string? SupersedingBreakId = null,
    bool Privileged = false);

/// <summary>One retained audit event for the selected case, newest first.</summary>
public sealed record FundReconciliationAuditRow(
    string EventType,
    string LifecycleText,
    string ActorText,
    string OccurredAtText,
    string NoteText);

public sealed record FundReconciliationCalibrationProfileRow(
    string ToleranceProfileId,
    string ExceptionRoute,
    ReconciliationBreakSeverity HighestSeverity,
    string HighestSeverityLabel,
    decimal? MaxToleranceBand,
    string MaxToleranceBandText,
    int TotalBreakCount,
    int ActiveBreakCount,
    int PendingSignoffCount,
    int SignedOffCount,
    string LastUpdatedAtText);

public sealed record FundReconciliationBreakQueueRow(
    string BreakId,
    string RunId,
    string StrategyName,
    string DisplayLabel,
    ReconciliationBreakQueueStatus Status,
    string StatusLabel,
    string StatusIcon,
    string CategoryLabel,
    decimal Variance,
    string VarianceText,
    string Reason,
    string AssignedToLabel,
    DateTimeOffset DetectedAt,
    string DetectedAtText,
    DateTimeOffset LastUpdatedAt,
    string LastUpdatedAtText,
    string? ReviewedBy = null,
    DateTimeOffset? ReviewedAt = null,
    string? ResolvedBy = null,
    DateTimeOffset? ResolvedAt = null,
    string? ResolutionNote = null,
    ReconciliationBreakSeverity Severity = ReconciliationBreakSeverity.Medium,
    string ExceptionRouteLabel = "Unrouted",
    string ToleranceProfileLabel = "Unassigned",
    string RequiredSignoffRoleLabel = "Not configured",
    string SignoffStatusLabel = "Pending",
    string ExplanationSummary = "No structured break explanation reported",
    string SourceSystemsLabel = "Not reported",
    string ProbableCauseLabel = "Not reported",
    string LedgerImpactLabel = "Not reported",
    string SuggestedNextActionLabel = "Review evidence, assign owner, and move the break through the governed case lifecycle.",
    string EvidenceLinksLabel = "No evidence links reported",
    string PriorityLabel = "Normal",
    string SlaBadge = "On track",
    string AgeBandLabel = "0-4h",
    string BreachStateLabel = "OnTrack",
    string RootCauseCodeLabel = "Unset",
    string ResolutionCodeLabel = "Unset",
    int CommentCount = 0,
    int EvidenceCount = 0,
    string LastActivityText = "No activity",
    string SignOffChecklist = "Resolution, evidence, and dual-control sign-off required")
{
    public ReconciliationBreakLineageDto? Lineage { get; init; }
    public IReadOnlyList<ReconciliationPermittedCommandDto>? PermittedCommands { get; init; }
    public bool HasLinkedAdjustment { get; init; }
    public bool HasBankEvidence { get; init; }

    // Older hosts omit this projection. When present, the authenticated server decision wins.
    public bool Allows(string action) => PermittedCommands is null ||
        PermittedCommands.Any(command => command.Action == action && command.Enabled);

    /// <summary>Case version the operator is looking at; sent with resolve and dismiss so a stale view conflicts.</summary>
    public long Version { get; init; }

    /// <summary>Governed lifecycle state; gates waive, supersede, sign-off and reopen.</summary>
    public ReconciliationCaseLifecycleState LifecycleState { get; init; }
    public string SourceObservationLabel => Lineage is null ? "Identity not established"
        : Lineage.ObservationState == "Cleared" ? "Source cleared" : Lineage.ObservationState;
    public string ObservedOccurrenceAge => Lineage is null ? "Age not tracked"
        : (Lineage.ClearedAt ?? Lineage.LastObservedAt) < Lineage.OccurrenceFirstObservedAt ? "Age unavailable"
        : $"{((Lineage.ClearedAt ?? Lineage.LastObservedAt) - Lineage.OccurrenceFirstObservedAt).TotalHours:F1}h observed";
    public string SourceObservationDetail => Lineage is null ? "No stable source identity retained."
        : $"{SourceObservationLabel}; {ObservedOccurrenceAge}. Source clearing does not resolve governed casework. "
            + $"Lineage {Lineage.LineageId}; occurrence {Lineage.OccurrenceNumber} ({Lineage.OccurrenceId}); "
            + $"identity scope {Lineage.IdentityScopeId ?? Lineage.ComparisonScopeId}; comparison scope {Lineage.ComparisonScopeId}; "
            + $"last observed run {Lineage.LastObservedRunId}; clearing run {Lineage.ClearedByRunId ?? "not established"}.";
}

public sealed record FundReconciliationRunRow(
    string RowKey,
    Guid ReconciliationRunId,
    Guid AccountId,
    FundReconciliationSourceType SourceType,
    string ScopeLabel,
    string ScopeIcon,
    string PrimaryLabel,
    string SecondaryLabel,
    string Status,
    string StatusLabel,
    string StatusIcon,
    DateOnly AsOfDate,
    string AsOfDateText,
    int TotalChecks,
    int TotalMatched,
    int TotalBreaks,
    decimal BreakAmountTotal,
    string BreakAmountText,
    DateTimeOffset RequestedAt,
    string RequestedAtText,
    DateTimeOffset? CompletedAt,
    string CompletedAtText,
    int SecurityIssueCount,
    bool HasSecurityCoverageIssues,
    string CoverageLabel,
    string? StrategyName = null,
    string? RunId = null)
{
    public bool HasOpenExceptions =>
        TotalBreaks > 0 ||
        HasSecurityCoverageIssues ||
        !string.Equals(Status, "Matched", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Status, "Resolved", StringComparison.OrdinalIgnoreCase);
}

public sealed record FundReconciliationDetailModel(
    FundReconciliationSourceType SourceType,
    string DetailKey,
    string Title,
    string Subtitle,
    string StatusLabel,
    string CoverageSummary,
    string LastUpdatedText,
    Guid? AccountId,
    Guid ReconciliationRunId,
    string? RunId,
    string? FocusBreakId,
    bool SupportsBreakActions,
    int TotalChecks,
    int TotalMatched,
    int TotalBreaks,
    decimal BreakAmountTotal,
    int SecurityIssueCount,
    string EmptyExceptionsText,
    string EmptySecurityCoverageText,
    IReadOnlyList<FundReconciliationCheckDetailRow> ExceptionRows,
    IReadOnlyList<FundReconciliationCheckDetailRow> AllCheckRows,
    IReadOnlyList<FundReconciliationSecurityCoverageRow> SecurityCoverageRows,
    IReadOnlyList<FundReconciliationAuditTrailRow> AuditRows)
{
    public ReconciliationBreakQueueItem? BankCase { get; init; }
    public string? BreakAmountDisplayOverride { get; init; }
}

public sealed record FundReconciliationCheckDetailRow(
    string RowKey,
    string CheckLabel,
    string CategoryLabel,
    string StatusLabel,
    string StatusIcon,
    string SourceLabel,
    string ExpectedAmountText,
    string ActualAmountText,
    string VarianceText,
    string Reason,
    string ExpectedAsOfText,
    string ActualAsOfText,
    bool IsHighlighted = false,
    string ToleranceText = "Not retained");

public sealed record FundReconciliationSecurityCoverageRow(
    string Source,
    string Symbol,
    string AccountName,
    string Reason);

public sealed record FundReconciliationAuditTrailRow(
    DateTimeOffset Timestamp,
    string TimestampText,
    string Title,
    string Description,
    string ActorLabel);
