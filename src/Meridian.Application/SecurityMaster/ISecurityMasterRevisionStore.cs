using System.Collections.Concurrent;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Durable lifecycle state for a governed Security Master passport revision
/// (<see cref="SecurityMasterRevisionStateDto"/>: Draft → Submitted → Approved → Published / Rejected).
/// The store is the authority a publish consults to confirm a revision was actually approved through
/// the governed gate, so an arbitrary revision id can never trigger downstream publish side effects.
/// </summary>
public interface ISecurityMasterRevisionStore
{
    /// <summary>Retain withdrawal evidence separately from the proposal and original approval.</summary>
    Task<SecurityMasterRevisionRecord> WithdrawBlockedIdentifierAsync(
        Guid revisionId, string actor, string reason,
        SecurityMasterRevisionStateDto expected = SecurityMasterRevisionStateDto.Approved, CancellationToken ct = default)
        => throw new SecurityMasterRevisionStateException(revisionId, "withdrawals require an audit-capable revision store.");

    /// <summary>Creates a new <see cref="SecurityMasterRevisionStateDto.Draft"/> revision for a security.</summary>
    Task<SecurityMasterRevisionRecord> CreateDraftAsync(Guid securityId, string actor, CancellationToken ct = default);

    /// <summary>
    /// Creates a Draft revision carrying the field-edit metadata (path, effective date, justification,
    /// and the optional fund-profile scope) so a later publish can emit the correct effective-from and
    /// changed-field set, and resolve the scoped downstream impact, for period-aware / restatement
    /// analysis instead of defaulting to publish time and an unscoped (empty) impact.
    /// </summary>
    Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId,
        string actor,
        string fieldPath,
        DateTimeOffset fieldEffectiveFrom,
        string fieldJustification,
        string? fundProfileId = null,
        SecurityMasterRevisionFieldValue? fieldValue = null,
        CancellationToken ct = default);

    /// <summary>
    /// Creates a field-edit Draft that also records the canonical state the proposal was drafted
    /// against (<paramref name="fieldBase"/>), so publish can refuse it if that field changed since.
    /// Stores that do not persist the base fall back to the overload without it.
    /// </summary>
    Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId,
        string actor,
        string fieldPath,
        DateTimeOffset fieldEffectiveFrom,
        string fieldJustification,
        string? fundProfileId,
        SecurityMasterRevisionFieldValue? fieldValue,
        SecurityMasterRevisionFieldBase fieldBase,
        CancellationToken ct = default)
        => CreateDraftAsync(securityId, actor, fieldPath, fieldEffectiveFrom, fieldJustification, fundProfileId, fieldValue, ct);

    /// <summary>Creates a repair draft retaining its immutable maker, evidence and batch identity.</summary>
    Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId, string actor, string fieldPath, DateTimeOffset fieldEffectiveFrom,
        string fieldJustification, string? fundProfileId, SecurityMasterRevisionFieldValue fieldValue,
        SecurityMasterRevisionFieldBase fieldBase, SecurityMasterRevisionDraftContext context,
        CancellationToken ct = default)
        => throw new NotSupportedException("This revision store does not retain governed repair context.");

    /// <summary>Binds immutable reviewed evidence, with an exact-retry and state/version guard.</summary>
    Task<SecurityMasterRevisionRecord> BindImpactPreviewAsync(
        Guid revisionId, Guid securityId, SecurityMasterRevisionStateDto expectedState,
        string receiptId, long canonicalVersion, CancellationToken ct = default)
        => throw new NotSupportedException("This revision store does not retain impact approval evidence.");

    /// <summary>Returns the revision, or <c>null</c> when no revision with that id exists.</summary>
    Task<SecurityMasterRevisionRecord?> GetAsync(Guid revisionId, CancellationToken ct = default);

    /// <summary>
    /// All revisions recorded for one security, in no guaranteed order. Used by the approval seam
    /// to decide whether a security-level override decision would co-approve values staged by
    /// OTHER, not-yet-approved revisions.
    /// </summary>
    Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListBySecurityAsync(Guid securityId, CancellationToken ct = default);

    /// <summary>
    /// Revisions in any of <paramref name="states"/> across ALL securities, oldest first, at most
    /// <paramref name="limit"/>. Feeds the review inbox (review P5/D1): a reviewer other than the
    /// drafter must be able to find a colleague's submitted draft.
    /// </summary>
    Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListByStatesAsync(
        IReadOnlyCollection<SecurityMasterRevisionStateDto> states, int limit, CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<SecurityMasterRevisionRecord>>(
            new NotSupportedException("This revision store does not support cross-security listing."));

    /// <summary>
    /// Atomically transitions a revision from <paramref name="expected"/> to <paramref name="next"/>.
    /// Throws <see cref="SecurityMasterRevisionStateException"/> when the revision is missing or its
    /// current state is not <paramref name="expected"/> (a concurrent or out-of-order transition).
    /// When <paramref name="workflowIdForSubmit"/> is supplied on a Draft→Submitted transition, it is
    /// durably bound to the revision so approval can be restricted to that same workflow lane.
    /// </summary>
    Task<SecurityMasterRevisionRecord> TransitionAsync(
        Guid revisionId,
        SecurityMasterRevisionStateDto expected,
        SecurityMasterRevisionStateDto next,
        string actor,
        Guid? workflowIdForSubmit = null,
        CancellationToken ct = default);
}

/// <summary>
/// The exact overlay VALUE a field-edit revision governs — <c>null</c> models a staged CLEAR.
/// Wrapping the nullable value distinguishes "the edit recorded a clear" from "no value was
/// recorded at all" (legacy revisions predating value persistence), which discard-time restoration
/// must tell apart: a recorded clear restores by removing the key, while an unrecorded value is
/// unrecoverable and falls back to the fail-closed sibling handling.
/// </summary>
public sealed record SecurityMasterRevisionFieldValue(string? Value)
{
    public SecurityMasterCandidateDecision? CandidateDecision { get; init; }
    public SecurityImportMember? ImportMember { get; init; }
}

/// <summary>The source policy and operator choice at proposal time, retained across approval and publication.</summary>
public sealed record SecurityMasterCandidateDecision(Guid ConflictId, string Source, string Winner, string Rule,
    string Rationale, bool IsDeviation, string Reason);

/// <summary>
/// The canonical state a field-edit proposal was drafted against: the security version the edit was
/// staged at and a canonical snapshot of every stored key the approved merge would overwrite for that
/// field (<see cref="SecurityAssetTermsFieldSnapshot"/>).
/// </summary>
public sealed record SecurityMasterRevisionFieldBase(long BaseVersion, string FieldSnapshot);

public sealed record SecurityMasterRevisionDraftContext(Guid RepairBatchId, string EvidenceId, string EvidenceSha256);

/// <summary>Durable record of a passport revision's governed lifecycle state.</summary>
public sealed record SecurityMasterRevisionRecord(
    Guid RevisionId,
    Guid SecurityId,
    SecurityMasterRevisionStateDto State,
    string Actor,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? WorkflowId = null,
    string? FieldPath = null,
    DateTimeOffset? FieldEffectiveFrom = null,
    string? FieldJustification = null,
    string? FundProfileId = null,
    string? FieldValue = null,
    bool FieldValueRecorded = false,
    // The canonical base the proposal was drafted against; null on revisions recorded before the
    // base was captured (and on non-field drafts), which then publish without a stale check.
    long? BaseVersion = null,
    string? FieldBaseSnapshot = null)
{
    public string? IdentifierWithdrawalReason { get; init; }
    public SecurityMasterCandidateDecision? CandidateDecision { get; init; }
    public SecurityImportMember? ImportMember { get; init; }
    public string? DraftedBy { get; init; }
    public string? SubmittedBy { get; init; }
    public Guid? RepairBatchId { get; init; }
    public string? RepairEvidenceId { get; init; }
    public string? RepairEvidenceSha256 { get; init; }
    public string? ReviewedImpactReceiptId { get; init; }
    public long? ReviewedCanonicalVersion { get; init; }

    /// <summary>True when the revision recorded the canonical base its proposal was drafted against.</summary>
    public bool FieldBaseRecorded => BaseVersion is not null && FieldBaseSnapshot is not null;
}

/// <summary>
/// Raised when a revision lifecycle transition is attempted out of order — e.g. publishing a revision
/// that was never approved, or approving one that was never submitted. Endpoints map this to HTTP 409.
/// </summary>
public sealed class SecurityMasterRevisionStateException : Exception
{
    public SecurityMasterRevisionStateException(Guid revisionId, string detail)
        : base($"Security Master revision '{revisionId:D}' cannot transition: {detail}")
    {
        RevisionId = revisionId;
    }

    public Guid RevisionId { get; }
}

/// <summary>
/// Process-local revision lifecycle store. Mirrors the in-memory posture of
/// <c>SecurityMasterConflictService</c>; the durable Postgres-backed implementation is wired in the
/// subsequent slice. State transitions are compare-and-set so concurrent lifecycle calls are safe.
/// </summary>
public sealed class InMemorySecurityMasterRevisionStore(TimeProvider? timeProvider = null) : ISecurityMasterRevisionStore
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, SecurityMasterRevisionRecord> _revisions = new();

    public Task<SecurityMasterRevisionRecord> CreateDraftAsync(Guid securityId, string actor, CancellationToken ct = default)
        => CreateDraftCore(securityId, actor, fieldPath: null, fieldEffectiveFrom: null, fieldJustification: null, fundProfileId: null, fieldValue: null);

    public Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId,
        string actor,
        string fieldPath,
        DateTimeOffset fieldEffectiveFrom,
        string fieldJustification,
        string? fundProfileId = null,
        SecurityMasterRevisionFieldValue? fieldValue = null,
        CancellationToken ct = default)
        => CreateDraftCore(securityId, actor, fieldPath, fieldEffectiveFrom, fieldJustification, fundProfileId, fieldValue);

    public Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId,
        string actor,
        string fieldPath,
        DateTimeOffset fieldEffectiveFrom,
        string fieldJustification,
        string? fundProfileId,
        SecurityMasterRevisionFieldValue? fieldValue,
        SecurityMasterRevisionFieldBase fieldBase,
        CancellationToken ct = default)
        => CreateDraftCore(securityId, actor, fieldPath, fieldEffectiveFrom, fieldJustification, fundProfileId, fieldValue, fieldBase);

    public Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId, string actor, string fieldPath, DateTimeOffset fieldEffectiveFrom,
        string fieldJustification, string? fundProfileId, SecurityMasterRevisionFieldValue fieldValue,
        SecurityMasterRevisionFieldBase fieldBase, SecurityMasterRevisionDraftContext context,
        CancellationToken ct = default)
        => CreateDraftCore(securityId, actor, fieldPath, fieldEffectiveFrom, fieldJustification, fundProfileId, fieldValue, fieldBase, context);

    private Task<SecurityMasterRevisionRecord> CreateDraftCore(
        Guid securityId,
        string actor,
        string? fieldPath,
        DateTimeOffset? fieldEffectiveFrom,
        string? fieldJustification,
        string? fundProfileId,
        SecurityMasterRevisionFieldValue? fieldValue,
        SecurityMasterRevisionFieldBase? fieldBase = null,
        SecurityMasterRevisionDraftContext? context = null)
    {
        var now = _timeProvider.GetUtcNow();
        var record = new SecurityMasterRevisionRecord(
            RevisionId: Guid.NewGuid(),
            SecurityId: securityId,
            State: SecurityMasterRevisionStateDto.Draft,
            Actor: actor,
            CreatedAt: now,
            UpdatedAt: now,
            WorkflowId: null,
            FieldPath: fieldPath,
            FieldEffectiveFrom: fieldEffectiveFrom,
            FieldJustification: fieldJustification,
            FundProfileId: string.IsNullOrWhiteSpace(fundProfileId) ? null : fundProfileId.Trim(),
            FieldValue: fieldValue?.Value,
            FieldValueRecorded: fieldValue is not null,
            BaseVersion: fieldBase?.BaseVersion,
            FieldBaseSnapshot: fieldBase?.FieldSnapshot)
        {
            DraftedBy = actor,
            CandidateDecision = fieldValue?.CandidateDecision,
            ImportMember = fieldValue?.ImportMember,
            RepairBatchId = context?.RepairBatchId,
            RepairEvidenceId = context?.EvidenceId,
            RepairEvidenceSha256 = context?.EvidenceSha256
        };
        _revisions[record.RevisionId] = record;
        return Task.FromResult(record);
    }

    public Task<SecurityMasterRevisionRecord?> GetAsync(Guid revisionId, CancellationToken ct = default)
    {
        _revisions.TryGetValue(revisionId, out var record);
        return Task.FromResult(record);
    }

    public Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListBySecurityAsync(Guid securityId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SecurityMasterRevisionRecord>>(
            _revisions.Values.Where(record => record.SecurityId == securityId).ToArray());

    public Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListByStatesAsync(
        IReadOnlyCollection<SecurityMasterRevisionStateDto> states, int limit, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SecurityMasterRevisionRecord>>(
            _revisions.Values
                .Where(record => states.Contains(record.State))
                .OrderBy(static record => record.UpdatedAt)
                .ThenBy(static record => record.RevisionId)
                .Take(Math.Max(1, limit))
                .ToArray());

    public Task<SecurityMasterRevisionRecord> WithdrawBlockedIdentifierAsync(
        Guid revisionId, string actor, string reason,
        SecurityMasterRevisionStateDto expected = SecurityMasterRevisionStateDto.Approved, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (expected is not (SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved))
            throw new SecurityMasterRevisionStateException(revisionId, "only a pending identifier change or restore can be withdrawn.");
        return TransitionCore(revisionId, expected, SecurityMasterRevisionStateDto.Rejected,
            actor, null, reason.Trim());
    }

    public Task<SecurityMasterRevisionRecord> TransitionAsync(
        Guid revisionId,
        SecurityMasterRevisionStateDto expected,
        SecurityMasterRevisionStateDto next,
        string actor,
        Guid? workflowIdForSubmit = null,
        CancellationToken ct = default)
        => TransitionCore(revisionId, expected, next, actor, workflowIdForSubmit, null);

    private Task<SecurityMasterRevisionRecord> TransitionCore(Guid revisionId, SecurityMasterRevisionStateDto expected,
        SecurityMasterRevisionStateDto next, string actor, Guid? workflowIdForSubmit, string? withdrawalReason)
    {
        if (!_revisions.TryGetValue(revisionId, out var existing))
        {
            throw new SecurityMasterRevisionStateException(
                revisionId, $"no such revision (expected state {expected}).");
        }

        if (withdrawalReason is not null && !SecurityLifecycleProposal.IsWithdrawalCandidate(existing))
            throw new SecurityMasterRevisionStateException(revisionId, "only identifier changes and restores can be withdrawn.");
        if (existing.State != expected)
        {
            throw new SecurityMasterRevisionStateException(
                revisionId, $"expected state {expected} but the revision is {existing.State}.");
        }

        // Bind the submitting workflow only on the Draft→Submitted transition; other transitions
        // preserve the existing binding so approval can be restricted to the same lane.
        var workflowId = next == SecurityMasterRevisionStateDto.Submitted && workflowIdForSubmit.HasValue
            ? workflowIdForSubmit
            : existing.WorkflowId;
        var updated = existing with
        {
            State = next,
            Actor = actor,
            UpdatedAt = _timeProvider.GetUtcNow(),
            WorkflowId = workflowId,
            IdentifierWithdrawalReason = withdrawalReason ?? existing.IdentifierWithdrawalReason,
            SubmittedBy = next == SecurityMasterRevisionStateDto.Submitted ? existing.SubmittedBy ?? actor : existing.SubmittedBy
        };

        // Compare-and-set: only the caller whose view still matches the stored record wins; a
        // concurrent transition that already advanced the revision loses and is rejected.
        if (!_revisions.TryUpdate(revisionId, updated, existing))
        {
            throw new SecurityMasterRevisionStateException(
                revisionId, $"the revision changed concurrently (expected state {expected}).");
        }

        return Task.FromResult(updated);
    }

    public Task<SecurityMasterRevisionRecord> BindImpactPreviewAsync(
        Guid revisionId, Guid securityId, SecurityMasterRevisionStateDto expectedState,
        string receiptId, long canonicalVersion, CancellationToken ct = default)
    {
        if (!Meridian.Contracts.Integrity.Sha256Digest.IsCanonical(receiptId) || canonicalVersion < 1)
            throw new ArgumentException("A canonical impact receipt digest and positive canonical version are required.");
        if (!_revisions.TryGetValue(revisionId, out var record) || record.SecurityId != securityId
            || record.State != expectedState)
            throw new SecurityMasterRevisionStateException(revisionId, "The revision changed before evidence binding.");
        if (record.ReviewedImpactReceiptId is not null)
        {
            if (record.ReviewedImpactReceiptId == receiptId && record.ReviewedCanonicalVersion == canonicalVersion)
                return Task.FromResult(record);
            throw new SecurityMasterRevisionStateException(revisionId, "Different impact evidence is already bound.");
        }
        var updated = record with { ReviewedImpactReceiptId = receiptId, ReviewedCanonicalVersion = canonicalVersion };
        if (!_revisions.TryUpdate(revisionId, updated, record))
            throw new SecurityMasterRevisionStateException(revisionId, "The revision changed before evidence binding.");
        return Task.FromResult(updated);
    }
}
