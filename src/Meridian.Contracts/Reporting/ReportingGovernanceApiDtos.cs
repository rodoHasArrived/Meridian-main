using Meridian.Contracts.Workstation;

namespace Meridian.Contracts.Reporting;

/// <summary>
/// Optimistic concurrency token for a governed reporting transition. Actor, tenant, company,
/// permissions, command origin, readiness, artifact hashes, and evidence are intentionally absent;
/// the server resolves those values from the authenticated request and retained state.
/// </summary>
public sealed record ReportingGovernanceVersionRequestDto(long ExpectedVersion);

/// <summary>Human approval rationale plus the required optimistic concurrency token.</summary>
public sealed record ReportingGovernanceApprovalRequestDto(
    long ExpectedVersion,
    string DecisionNote,
    string? ReviewEvidenceId = null);

/// <summary>
/// Human rationale for opening a governed restatement. Changed-line evidence and replacement
/// certification are computed from server-owned records rather than accepted from the caller.
/// </summary>
public sealed record ReportingGovernanceRestatementRequestDto(
    long ExpectedVersion,
    string Reason);

/// <summary>
/// Optimistic concurrency token for approval of a retained restatement request. The replacement
/// certified snapshot is resolved and verified by the server.
/// </summary>
public sealed record ReportingGovernanceRestatementApprovalRequestDto(long ExpectedVersion);

public sealed record ReportingGovernanceOperationalScopeDto(
    string TenantId,
    string OrganizationId,
    string? CompanyId,
    string? FundId,
    string BookId,
    string PeriodId);

public sealed record ReportingGovernanceAccessScopeDto(
    string PolicyId,
    string PolicyVersion,
    string Mode,
    string? OwnerPrincipalId,
    bool AllowOwnerAccess,
    IReadOnlyList<ReportingGovernanceAccessPrincipalDto> Principals,
    string PolicyHash);

public sealed record ReportingGovernanceAccessPrincipalDto(
    string Kind,
    string PrincipalId);

public sealed record ReportingGovernanceCertifiedSnapshotDto(
    string SnapshotId,
    string SnapshotHash,
    string ReconciliationCheckpointId,
    DateTimeOffset CapturedAtUtc,
    string? SourceCheckpointId = null,
    string? SourceCheckpointHash = null,
    string? ReconciliationCheckpointHash = null,
    string? ParametersCanonicalJson = null,
    string? ParametersHash = null);

public sealed record ReportingGovernanceActionAvailabilityDto(
    string Action,
    bool IsAllowed,
    string? BlockedReason,
    long ExpectedVersion);

public sealed record ReportingGovernanceAuthorityDto(
    string ActorId,
    string TenantId,
    string OrganizationId,
    string? CompanyId,
    IReadOnlyList<string> Permissions,
    string Origin,
    string CorrelationId,
    IReadOnlyList<string> PrincipalIds);

public sealed record ReportingGovernanceReadinessCheckDto(
    string CheckId,
    bool Passed,
    IReadOnlyList<string> EvidenceIds,
    string? FailureReason);

public sealed record ReportingGovernanceReadinessDto(
    string ReceiptId,
    string ReceiptHash,
    DateTimeOffset EvaluatedAtUtc,
    bool IsReady,
    IReadOnlyList<ReportingGovernanceReadinessCheckDto> Checks);

/// <param name="DecisionNote">The retained note verbatim, including any review-evidence receipt line.</param>
/// <param name="OperatorNote">The approver's own words, without the server-appended receipt line.</param>
/// <param name="ReviewEvidence">
/// The retained comparison the approver reviewed, or null when the approval bound none
/// (for example an approval recorded before review binding, or from a client that sent no review).
/// </param>
public sealed record ReportingGovernanceApprovalDto(
    ReportingGovernanceAuthorityDto Authority,
    DateTimeOffset ApprovedAtUtc,
    string DecisionNote,
    string? OperatorNote = null,
    ReportingGovernanceReviewEvidenceDto? ReviewEvidence = null);

/// <summary>
/// The review evidence an approval was bound to. <see cref="ReviewId"/> is the SHA-256 identity of the
/// retained comparison, readable at <c>/runs/{runId}/review/{reviewId}</c>; the other fields restate
/// the receipt the server wrote when it verified that evidence at approval time.
/// </summary>
public sealed record ReportingGovernanceReviewEvidenceDto(
    string ReviewId,
    long ReviewedVersion,
    string MaterialityOutcome,
    string MaterialityPolicy);

public sealed record ReportingGovernanceArtifactDto(
    string ArtifactId,
    string ArtifactHash,
    long ByteLength);

/// <summary>
/// Discoverable immutable artifact retained for a successfully executed governed run. Preview
/// access is available before release; final distribution remains release-gated.
/// </summary>
public sealed record ReportingGovernanceRetainedArtifactDto(
    string ArtifactId,
    string FileName,
    string ContentType,
    long ByteLength,
    string ContentHashSha256,
    string Kind,
    bool IsPreview,
    string DownloadRoute);

public sealed record ReportingGovernanceReleaseDto(
    ReportingGovernanceAuthorityDto Authority,
    DateTimeOffset ReleasedAtUtc,
    string ManifestId,
    string ManifestHash,
    IReadOnlyList<ReportingGovernanceArtifactDto> Artifacts,
    IReadOnlyList<string> EvidenceIds);

public sealed record ReportingGovernanceAuditEntryDto(
    string EventId,
    string AggregateKind,
    string AggregateId,
    long AggregateVersion,
    DateTimeOffset OccurredAtUtc,
    string Action,
    ReportingGovernanceAuthorityDto Authority,
    string PermissionUsed,
    string? FromExecutionState,
    string? ToExecutionState,
    string? FromGovernanceState,
    string? ToGovernanceState,
    string? FromRestatementState,
    string? ToRestatementState,
    string? Note,
    string? PreviousHash,
    string Hash);

/// <summary>Immutable governed reporting run projection returned by canonical lifecycle routes.</summary>
public sealed record GovernedReportingRunDto(
    string RunId,
    string SeriesId,
    int Revision,
    string TemplateId,
    string TemplateVersion,
    ReportingGovernanceOperationalScopeDto Scope,
    ReportingGovernanceAccessScopeDto Access,
    ReportingGovernanceCertifiedSnapshotDto Snapshot,
    ReportingGovernanceAuthorityDto CreationAuthority,
    DateTimeOffset CreatedAtUtc,
    string? RestatementOfRunId,
    string ExecutionState,
    string GovernanceState,
    long Version,
    ReportingGovernanceReadinessDto? Readiness,
    ReportingGovernanceApprovalDto? Approval,
    ReportingGovernanceReleaseDto? Release,
    IReadOnlyList<ReportingGovernanceAuditEntryDto> AuditTrail,
    ReportingRunParametersDto? NormalizedParameters = null,
    IReadOnlyList<ReportingGovernanceActionAvailabilityDto>? ActionAvailability = null)
{
    public IReadOnlyList<ReportingGovernanceActionAvailabilityDto> ActionAvailability { get; init; } =
        ActionAvailability ?? [];
}

public sealed record ReportingGovernanceChangedLineDto(
    string LineKey,
    string PreviousValue,
    string CurrentValue,
    IReadOnlyList<string> EvidenceIds);

public sealed record ReportingGovernanceRestatementDto(
    string RequestId,
    string PredecessorRunId,
    string SeriesId,
    int PredecessorRevision,
    long PredecessorVersion,
    string Reason,
    IReadOnlyList<ReportingGovernanceChangedLineDto> ChangedLines,
    ReportingGovernanceAuthorityDto RequestedBy,
    DateTimeOffset RequestedAtUtc,
    string State,
    long Version,
    ReportingGovernanceAuthorityDto? ApprovedBy,
    DateTimeOffset? ApprovedAtUtc,
    string? DraftRunId,
    IReadOnlyList<ReportingGovernanceAuditEntryDto> AuditTrail,
    IReadOnlyList<ReportingGovernanceActionAvailabilityDto>? ActionAvailability = null)
{
    public IReadOnlyList<ReportingGovernanceActionAvailabilityDto> ActionAvailability { get; init; } =
        ActionAvailability ?? [];
}

public sealed record ReportingGovernanceRestatementApprovalDto(
    ReportingGovernanceRestatementDto Request,
    GovernedReportingRunDto DraftRun);

public sealed record ReportingGovernanceSeriesHistoryDto(
    string SeriesId,
    IReadOnlyList<GovernedReportingRunDto> Runs,
    IReadOnlyList<ReportingGovernanceRestatementDto> RestatementRequests);
