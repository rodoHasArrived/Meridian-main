using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// Source attribution for a Security Master passport field value. Operator-authored values carry a
/// retained justification; provider-sourced values originate from ingest/provider evidence.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityMasterEditOrigin>))]
public enum SecurityMasterEditOrigin
{
    Provider = 0,
    Operator = 1
}

/// <summary>
/// Governed-write lifecycle state for a Security Master passport revision:
/// draft → submitted → approved → published (or rejected).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityMasterRevisionStateDto>))]
public enum SecurityMasterRevisionStateDto
{
    Draft = 0,
    Submitted = 1,
    Approved = 2,
    Published = 3,
    Rejected = 4,
    /// <summary>
    /// Read-tolerance member: a state written by a newer node that this node does not recognize.
    /// An unknown state matches no workflow transition, so the revision is visible but inert
    /// instead of failing every load of the revision list.
    /// </summary>
    Unknown = 5
}

/// <summary>
/// Operator-authored, effective-dated edit to a single passport field. A non-empty
/// <see cref="Justification"/> is required for operator-origin edits — missing provider data stays
/// review-required and is never fabricated as complete.
/// </summary>
public sealed record UpdateSecurityFieldRequest(
    Guid SecurityId,
    long ExpectedVersion,
    string FieldPath,
    string? NewValue,
    DateTimeOffset EffectiveFrom,
    string Actor,
    string Justification,
    string? SourceRecordId = null,
    string? FundProfileId = null,
    string? CorrelationId = null);

/// <summary>
/// Proposes a HISTORICAL identifier window — an identifier the security carried before it was
/// ingested — as a governed Draft revision. Bulk imports stamp every identifier's <c>ValidFrom</c>
/// with the ingest time (an untrusted file is no authority for valid time), so a window before the
/// ingest date can only enter the golden record through this proposal: it must cite an Evidence
/// Vault reference and a justification, an independent second operator approves it through the
/// workbench maker-checker gate, and publish applies it as a governed amendment with the proposed
/// <see cref="ValidFrom"/>. The proposed identifier is never primary.
/// </summary>
public sealed record ProposeHistoricalIdentifierWindowRequest(
    Guid SecurityId,
    long ExpectedVersion,
    Meridian.Contracts.SecurityMaster.SecurityIdentifierKind Kind,
    string Value,
    string? Provider,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    string EvidenceReference,
    string Justification,
    string Actor,
    string? FundProfileId = null);

/// <summary>
/// Proposes a governed identifier change (Security Master review Priority 2): the identifier
/// <see cref="OldValue"/> of <see cref="Kind"/> is closed at <see cref="EffectiveAt"/> and
/// <see cref="NewValue"/> opens there with the same primacy, so a ticker rename (ABC → XYZ) or a CUSIP
/// change keeps the security's <c>SecurityId</c>. It is staged as a Draft revision and follows the
/// submit → approve → publish lifecycle with an independent reviewer; nothing changes until it is
/// approved and published. It must cite an Evidence Vault reference or the corporate action that
/// announced the change (<see cref="CorporateActionId"/>), which is recorded on the amendment.
/// </summary>
/// <summary>
/// Request to stage a new security as a governed creation draft (Security Master review Priority 3).
/// <c>Security</c> is the create request the published draft applies; its <c>SecurityId</c> is the id
/// the security will have (generated when empty). <c>Actor</c> is server-derived.
/// </summary>
public sealed record ProposeSecurityCreationRequest(
    Meridian.Contracts.SecurityMaster.CreateSecurityRequest Security,
    string? EvidenceReference,
    string Justification,
    string Actor,
    string? FundProfileId = null);

public sealed record ProposeSecurityIdentifierChangeRequest(
    Guid SecurityId,
    long ExpectedVersion,
    Meridian.Contracts.SecurityMaster.SecurityIdentifierKind Kind,
    string OldValue,
    string NewValue,
    string? Provider,
    DateTimeOffset EffectiveAt,
    string? EvidenceReference,
    Guid? CorporateActionId,
    string Justification,
    string Actor,
    string? FundProfileId = null);

/// <summary>
/// Records an operator's resolution of a Security Master source conflict. When
/// <see cref="ChosenWinnerSource"/> diverges from the policy winner, <see cref="AcknowledgePolicyDeviation"/>
/// must be set and the deviation is retained as the audited artifact.
/// </summary>
public sealed record ResolveSourceConflictRequest(
    Guid SecurityId,
    Guid ConflictId,
    long ExpectedVersion,
    string ChosenWinnerSource,
    string Actor,
    string Reason,
    bool AcknowledgePolicyDeviation = false,
    string? CorrelationId = null)
{
    /// <summary>The affected fund for a provider choice that stages a governed edit.</summary>
    public string? FundProfileId { get; init; }

    public bool DismissAsEquivalent { get; init; }
}

/// <summary>
/// For an individual draft, WorkflowId and ExpectedWorkflowVersion identify the source accounting
/// close. Use the submission result's dedicated workflow id and version for approval. Batch members
/// already have a prepared review. The server derives the evidence reference for every revision.
/// </summary>
public sealed record SubmitSecurityMasterRevisionRequest(
    Guid SecurityId,
    Guid RevisionId,
    string Actor,
    string? Note,
    string? FundProfileId = null,
    Guid? WorkflowId = null,
    long ExpectedWorkflowVersion = 0,
    string? Reviewer = null,
    string? ReportPackId = null);

/// <summary>
/// Discards a staged (Draft or Submitted) revision, transitioning it to Rejected and withdrawing
/// the staged override value it governs. This is the terminal path for abandoned drafts and
/// gate-rejected submissions: without it a staged sibling defers the security-level override
/// decision forever, leaving governed runs blocked behind a Pending overlay no revision can ever
/// approve.
/// </summary>
public sealed record DiscardSecurityMasterRevisionRequest(
    Guid SecurityId,
    Guid RevisionId,
    string Actor,
    string? Reason = null);

/// <summary>Approves a submitted revision through the operations-continuity approval gate.</summary>
public sealed record ApproveSecurityMasterRevisionRequest(
    Guid SecurityId,
    Guid RevisionId,
    Guid WorkflowId,
    long ExpectedWorkflowVersion,
    string Actor,
    string Reviewer,
    string Rationale,
    string ReportPackId,
    string? CorrelationId = null)
{
    public string? ImpactReceiptId { get; init; }

    /// <summary>
    /// The end date of a correction bounded by a later terms change, exactly as
    /// <see cref="SecurityCorrectionWindowDto.GovernsUntil"/> reported it. Required when there is one.
    /// </summary>
    public DateTimeOffset? AcknowledgedGovernsUntil { get; init; }
}

/// <summary>
/// Publishes an approved revision (durable append + downstream propagation).
/// <para>The downstream restatement impact is scoped to the fund captured on the draft revision (the
/// fund the edit was made under, if any). Publish deliberately carries no caller-supplied fund scope, so
/// a publisher cannot resolve impact for a fund the operator did not edit under. Publish-time re-scoping
/// and cross-fund (multi-held) expansion are a separate slice gated on tenant-scoped holdings discovery.</para>
/// </summary>
public sealed record PublishSecurityMasterRevisionRequest(
    Guid SecurityId,
    Guid RevisionId,
    string Actor,
    string ApproverActor,
    string? CorrelationId = null)
{
    public string? ImpactReceiptId { get; init; }

    /// <summary>
    /// The end date of a correction bounded by a later terms change, exactly as
    /// <see cref="SecurityCorrectionWindowDto.GovernsUntil"/> reported it. Required when there is one.
    /// </summary>
    public DateTimeOffset? AcknowledgedGovernsUntil { get; init; }
}

/// <summary>Result of a field edit / submit transition.</summary>
public sealed record SecurityMasterEditResultDto(
    Guid SecurityId,
    Guid RevisionId,
    long NewVersion,
    SecurityMasterRevisionStateDto State,
    SecurityMasterChangeHistoryItemDto ChangeEntry)
{
    /// <summary>After submission, use this revision's own approval workflow and NewVersion.</summary>
    public Guid? WorkflowId { get; init; }
}

/// <summary>Result of a governed source-conflict resolution, including any policy deviation.</summary>
public sealed record SecurityMasterConflictResolutionDto(
    Guid ConflictId,
    string PolicyWinnerSource,
    string ChosenWinnerSource,
    bool IsPolicyDeviation,
    string Reason,
    long NewVersion)
{
    /// <summary>
    /// Set when the chosen source's value is not the current canonical value: instead of refusing, the
    /// workbench staged this pending draft carrying that value (review D3). The conflict stays open and
    /// resolves to <see cref="ChosenWinnerSource"/> when the draft is approved and published.
    /// </summary>
    public Guid? PendingRevisionId { get; init; }
}

/// <summary>
/// Result of publishing a revision. When the edit affects a hard-closed period with report-pack
/// exposure, <see cref="RestatementRequired"/> is set and <see cref="RestatementCandidates"/> carries
/// the report packs an operator may restate via the governed report-pack lifecycle.
/// </summary>
public sealed record SecurityMasterPublishResultDto(
    Guid SecurityId,
    Guid RevisionId,
    long NewVersion,
    bool RestatementRequired,
    IReadOnlyList<RestatementCandidateDto> RestatementCandidates,
    IReadOnlyList<string> InvalidatedProjections,
    // What publication did to the canonical (golden) record; null when no handler reported it.
    SecurityMasterCanonicalMergeOutcomeDto? CanonicalMerge = null);

/// <summary>What publishing an approved revision did to the canonical (golden) record.</summary>
public enum SecurityMasterCanonicalMergeOutcomeKind
{
    /// <summary>The revision changes no asset-specific term (an annotation path, or a clear).</summary>
    NotApplicable,

    /// <summary>The approved value stays an overlay annotation; the canonical terms are unchanged.</summary>
    OverlayOnly,

    /// <summary>The canonical terms already held the approved value; no amendment was appended.</summary>
    AlreadyCanonical,

    /// <summary>The approved value was merged into the canonical terms.</summary>
    Merged
}

/// <summary>
/// The canonical-merge outcome of a publish, with an operator-facing explanation and, when the
/// canonical record was read or amended, its version.
/// </summary>
public sealed record SecurityMasterCanonicalMergeOutcomeDto(
    SecurityMasterCanonicalMergeOutcomeKind Outcome,
    string Detail,
    long? CanonicalVersion);

/// <summary>
/// A report pack proposed for restatement because an upstream reference-data edit affected a
/// closed period it consumed. The operator approves the restatement via the existing report-pack path.
/// </summary>
public sealed record RestatementCandidateDto(
    Guid ReportId,
    Guid PriorVersionReportId,
    string PeriodLabel,
    string Summary,
    IReadOnlyList<ReportPackChangedLineDto> ChangedLines);

/// <summary>
/// Deterministic conflict-authority decision: the default winner the policy computes, the rule that
/// selected it, and whether the conflict remains eligible for bulk resolution.
/// </summary>
public sealed record SecurityMasterConflictAuthorityDecision(
    string PolicyWinnerSource,
    string Rule,
    string Rationale,
    bool IsBulkEligible);

/// <summary>
/// Domain event raised after a revision is durably published. Carries the affected ledger books so
/// period-aware propagation can resolve each book's lock status from the authoritative ledger period.
/// </summary>
public sealed record SecurityMasterRevisionPublishedEvent(
    Guid SecurityId,
    Guid RevisionId,
    long Version,
    DateTimeOffset EffectiveFrom,
    IReadOnlyList<string> ChangedFields,
    SecurityMasterDownstreamImpactDto DownstreamImpact,
    IReadOnlyList<Guid> AffectedLedgerBookIds,
    string Actor,
    string? CorrelationId);

/// <summary>
/// One governed revision awaiting action, across securities (review P5/D1 review inbox). The drafter
/// is <see cref="Actor"/>; under the Institutional profile a different principal must approve.
/// </summary>
public sealed record SecurityMasterPendingRevisionDto(
    Guid RevisionId,
    Guid SecurityId,
    SecurityMasterRevisionStateDto State,
    string Actor,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? FieldPath,
    string? FieldValue,
    string? Justification,
    string? FundProfileId,
    long? BaseVersion,
    double AgeHours)
{
    /// <summary>
    /// Set when this revision is a review D3 "Use B" draft: the conflict it adopts a candidate for. The
    /// conflict stays open until this draft publishes.
    /// </summary>
    public Guid? ConflictId { get; init; }

    /// <summary>The source whose value the "Use B" draft adopts; null for ordinary revisions.</summary>
    public string? ConflictCandidateSource { get; init; }

    /// <summary>One line describing a proposed new security, whose <see cref="FieldValue"/> is a whole document.</summary>
    public string? ProposedSummary { get; init; }

    /// <summary>When the change takes effect, as the drafter stated it.</summary>
    public DateTimeOffset? EffectiveFrom { get; init; }

    /// <summary>The approval workflow the revision was submitted to; null for a Draft.</summary>
    public Guid? WorkflowId { get; init; }

    /// <summary>Who drafted the revision. The row's <see cref="Actor"/> is whoever last moved it.</summary>
    public string? DraftedBy { get; init; }

    /// <summary>The impact receipt retained with the approval, which publication must reuse.</summary>
    public string? ImpactReceiptId { get; init; }
}
