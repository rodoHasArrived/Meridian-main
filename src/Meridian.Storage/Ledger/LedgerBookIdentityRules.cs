using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>Why a ledger book's accounting identity was retained as a new revision.</summary>
public enum LedgerBookIdentityChangeKind
{
    /// <summary>The book was created with this identity.</summary>
    Created = 0,

    /// <summary>
    /// The identity the book held when identity history began (migration <c>V_ledger_091</c>).
    /// Earlier changes, if any, were not retained and are not reconstructed.
    /// </summary>
    LegacyBaseline = 1,

    /// <summary>The book's current accounting policy id or version changed. Retained postings keep their own stamp.</summary>
    PolicyRevised = 2,

    /// <summary>
    /// The basis, functional currency or reporting scope changed on a book that had no retained
    /// postings yet. Once a book has postings these fields are frozen.
    /// </summary>
    IdentityRevised = 3,
}

/// <summary>
/// One retained revision of a ledger book's accounting identity. Revisions are append-only: a
/// later revision never rewrites an earlier one, and postings keep the policy stamp they were made
/// under regardless of later revisions.
/// </summary>
public sealed record LedgerBookIdentityRevisionRecord(
    Guid LedgerBookId,
    int RevisionNo,
    LedgerBookIdentityChangeKind ChangeKind,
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
    /// <summary>For a governed policy revision, the first accounting date the new policy governs.</summary>
    public DateOnly? EffectiveFrom { get; init; }

    /// <summary>Who made a governed policy revision.</summary>
    public string? RevisedBy { get; init; }

    /// <summary>Why a governed policy revision was made.</summary>
    public string? Reason { get; init; }
}

/// <summary>Reads the retained identity revisions of a ledger book, oldest first.</summary>
public interface ILedgerBookIdentityHistory
{
    Task<IReadOnlyList<LedgerBookIdentityRevisionRecord>> ListLedgerBookIdentityRevisionsAsync(
        Guid ledgerBookId,
        CancellationToken ct = default);
}

/// <summary>
/// Decides whether a ledger book save is allowed and how it changes the book's accounting identity.
/// </summary>
/// <remarks>
/// A book's basis, functional currency, fund profile and fund-structure node are what its retained
/// postings were measured and classified under. Changing them after postings exist would relabel
/// those postings without restating them, so they are frozen once the book holds a journal. A new
/// book is created instead. Before the first posting the policy may be corrected by a plain save.
/// After it, the policy changes only through a governed, forward-only revision that states its
/// effective accounting date, actor and reason (<see cref="LedgerBookPolicyRevisionRules"/>); each
/// journal keeps the policy stamp it was posted under, and every revision is retained as evidence.
/// Display name and description are presentation only and are not identity.
/// </remarks>
public static class LedgerBookIdentityRules
{
    public const string FrozenCode = "ledger-book.identity-frozen";
    public const string IncompleteCode = "ledger-book.identity-incomplete";

    /// <summary>Refuses a book whose accounting identity is missing or unsupported.</summary>
    public static void EnsureComplete(LedgerBookRecord book)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (book.LedgerBookId == Guid.Empty)
            throw new ArgumentException("Ledger book id is required.", nameof(book));
        if (string.IsNullOrWhiteSpace(book.FundProfileId))
            throw Incomplete("a fund profile");
        if (book.FundStructureNodeId == Guid.Empty)
            throw Incomplete("a fund-structure node");
        if (!Enum.IsDefined(book.FundStructureNodeKind))
            throw Incomplete("a supported fund-structure node kind");
        if (string.IsNullOrWhiteSpace(book.BaseCurrency))
            throw Incomplete("a functional currency");
        if (!Enum.IsDefined(book.AccountingBasis))
            throw Incomplete("a supported accounting basis");
        if (string.IsNullOrWhiteSpace(book.AccountingPolicyId) || string.IsNullOrWhiteSpace(book.AccountingPolicyVersion))
            throw Incomplete("an accounting policy id and version");
    }

    /// <summary>
    /// Classifies a save of <paramref name="proposed"/> over the retained <paramref name="existing"/>
    /// book. Returns <see langword="null"/> when the accounting identity is unchanged (for example a
    /// rename), and throws when a frozen field or the policy would change on a book that holds postings.
    /// </summary>
    public static LedgerBookIdentityChangeKind? Classify(
        LedgerBookRecord? existing,
        LedgerBookRecord proposed,
        long retainedJournalCount)
    {
        EnsureComplete(proposed);
        if (existing is null)
            return LedgerBookIdentityChangeKind.Created;
        if (existing.LedgerBookId != proposed.LedgerBookId)
            throw new ArgumentException("The retained and proposed ledger books must be the same book.", nameof(proposed));
        if (retainedJournalCount < 0)
            throw new ArgumentOutOfRangeException(nameof(retainedJournalCount));

        var frozenChanges = FrozenChanges(existing, proposed);
        if (frozenChanges.Count > 0)
        {
            if (retainedJournalCount > 0)
            {
                throw new LedgerBookValidationException(
                    $"{FrozenCode}: ledger book '{existing.LedgerBookId:D}' holds {retainedJournalCount} retained " +
                    $"journal(s), so its {string.Join(", ", frozenChanges)} cannot change. Those postings were made under " +
                    "the current identity; create a separate ledger book for the other representation instead.");
            }

            return LedgerBookIdentityChangeKind.IdentityRevised;
        }

        if (!PolicyChanged(existing, proposed))
            return null;

        // Once the book holds postings, a policy change must say from which accounting date it
        // applies, who made it and why; a plain save cannot supply that, so it is refused.
        if (retainedJournalCount > 0)
        {
            throw new LedgerBookValidationException(
                $"{LedgerBookPolicyRevisionRules.GovernedCode}: ledger book '{existing.LedgerBookId:D}' holds {retainedJournalCount} retained " +
                "journal(s), so its accounting policy changes only through a governed, effective-dated policy revision.");
        }

        return LedgerBookIdentityChangeKind.PolicyRevised;
    }

    /// <summary>The frozen identity fields that differ between the two books, in a stable order.</summary>
    public static IReadOnlyList<string> FrozenChanges(LedgerBookRecord existing, LedgerBookRecord proposed)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(proposed);
        var changes = new List<string>();
        if (!string.Equals(existing.FundProfileId?.Trim(), proposed.FundProfileId?.Trim(), StringComparison.OrdinalIgnoreCase))
            changes.Add("fund profile");
        if (existing.FundStructureNodeId != proposed.FundStructureNodeId)
            changes.Add("fund-structure node");
        if (existing.FundStructureNodeKind != proposed.FundStructureNodeKind)
            changes.Add("fund-structure node kind");
        if (!string.Equals(existing.BaseCurrency?.Trim(), proposed.BaseCurrency?.Trim(), StringComparison.OrdinalIgnoreCase))
            changes.Add("functional currency");
        if (existing.AccountingBasis != proposed.AccountingBasis)
            changes.Add("accounting basis");
        return changes;
    }

    /// <summary>Whether the proposed save changes the book's accounting policy id or version.</summary>
    public static bool PolicyDiffers(LedgerBookRecord existing, LedgerBookRecord proposed)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(proposed);
        return PolicyChanged(existing, proposed);
    }

    private static bool PolicyChanged(LedgerBookRecord existing, LedgerBookRecord proposed)
        => !string.Equals(existing.AccountingPolicyId?.Trim(), proposed.AccountingPolicyId?.Trim(), StringComparison.Ordinal)
           || !string.Equals(existing.AccountingPolicyVersion?.Trim(), proposed.AccountingPolicyVersion?.Trim(), StringComparison.Ordinal);

    private static LedgerBookValidationException Incomplete(string missing)
        => new($"{IncompleteCode}: a ledger book requires {missing}. The basis and policy are not inferred.");

    /// <summary>Maps a retained revision to its API shape.</summary>
    public static LedgerBookIdentityRevisionDto ToDto(LedgerBookIdentityRevisionRecord revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        return new LedgerBookIdentityRevisionDto(
            revision.LedgerBookId,
            revision.RevisionNo,
            revision.ChangeKind.ToString(),
            revision.FundProfileId,
            revision.FundStructureNodeId,
            revision.FundStructureNodeKind,
            revision.BaseCurrency,
            revision.AccountingBasis,
            revision.AccountingPolicyId,
            revision.AccountingPolicyVersion,
            revision.PriorAccountingPolicyId,
            revision.PriorAccountingPolicyVersion,
            revision.RetainedJournalCount,
            revision.RecordedAtUtc)
        {
            EffectiveFrom = revision.EffectiveFrom,
            RevisedBy = revision.RevisedBy,
            Reason = revision.Reason
        };
    }
}
