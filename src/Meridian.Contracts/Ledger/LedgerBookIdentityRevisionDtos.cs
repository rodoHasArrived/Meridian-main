using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// One retained revision of a ledger book's accounting identity: its basis, functional currency,
/// reporting scope and current accounting policy at that point. Revisions are append-only.
/// </summary>
/// <param name="ChangeKind">
/// <c>Created</c>, <c>LegacyBaseline</c> (the identity held when history began; earlier changes were
/// not retained), <c>PolicyRevised</c> or <c>IdentityRevised</c> (allowed only before the book held a posting).
/// </param>
/// <param name="RetainedJournalCount">Journals the book held when this revision was recorded.</param>
public sealed record LedgerBookIdentityRevisionDto(
    Guid LedgerBookId,
    int RevisionNo,
    string ChangeKind,
    string FundProfileId,
    Guid FundStructureNodeId,
    FundStructureNodeKindDto FundStructureNodeKind,
    string BaseCurrency,
    AccountingBasisKindDto AccountingBasis,
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    string? PriorAccountingPolicyId,
    string? PriorAccountingPolicyVersion,
    long RetainedJournalCount,
    DateTimeOffset RecordedAtUtc)
{
    /// <summary>
    /// For a governed policy revision, the first accounting date the new policy governs. Postings
    /// dated earlier stay under the prior policy. Null for revisions retained without one.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? EffectiveFrom { get; init; }

    /// <summary>Who made a governed policy revision. Null for revisions retained without one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RevisedBy { get; init; }

    /// <summary>Why a governed policy revision was made. Null for revisions retained without one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
}

/// <summary>The retained identity history of one ledger book, oldest revision first.</summary>
public sealed record LedgerBookIdentityHistoryDto(
    Guid LedgerBookId,
    string DisplayName,
    AccountingBasisKindDto AccountingBasis,
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    IReadOnlyList<LedgerBookIdentityRevisionDto> Revisions)
{
    public IReadOnlyList<LedgerBookIdentityRevisionDto> Revisions { get; init; } = Revisions ?? [];
}

/// <summary>
/// Request for a governed, forward-only revision of a ledger book's accounting policy. The actor is
/// taken from the authenticated caller, never from the request.
/// </summary>
/// <param name="ExpectedPolicyId">The policy id the caller reviewed as current; a stale view is refused.</param>
/// <param name="ExpectedPolicyVersion">The policy version the caller reviewed as current.</param>
/// <param name="EffectiveFrom">First accounting date the new policy governs. It must fall after every closed period and every retained posting of the book.</param>
public sealed record ReviseLedgerBookPolicyRequestDto(
    string ExpectedPolicyId,
    string ExpectedPolicyVersion,
    string PolicyId,
    string PolicyVersion,
    DateOnly EffectiveFrom,
    string Reason);
