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
    DateTimeOffset RecordedAtUtc);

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
