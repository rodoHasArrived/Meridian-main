namespace Meridian.Storage.Ledger;

/// <summary>
/// A governed, forward-only revision of a ledger book's accounting policy. The new policy applies to
/// postings whose accounting date is on or after <paramref name="EffectiveFrom"/>; postings dated
/// earlier stay under the policy that was in force for them.
/// </summary>
/// <param name="ExpectedPolicyId">The policy id the caller believes is current; a stale view is refused.</param>
/// <param name="ExpectedPolicyVersion">The policy version the caller believes is current.</param>
public sealed record LedgerBookPolicyRevisionRequest(
    Guid LedgerBookId,
    string ExpectedPolicyId,
    string ExpectedPolicyVersion,
    string PolicyId,
    string PolicyVersion,
    DateOnly EffectiveFrom,
    string RevisedBy,
    string Reason);

/// <summary>The facts about a book that decide whether a policy revision may take effect on a date.</summary>
/// <param name="LatestClosedPeriodEnd">End date of the book's latest soft- or hard-closed period, if any.</param>
/// <param name="LatestPostingDate">Accounting date of the book's latest retained journal, if any.</param>
/// <param name="LatestGovernedEffectiveFrom">Effective date of the book's latest governed revision, if any.</param>
/// <param name="OpenPeriodStarts">
/// Start dates of the book's open accounting periods. When supplied, a revision must take effect on one
/// of them, so every period is governed by exactly one policy version.
/// </param>
/// <param name="PeriodRanges">
/// Date ranges of all of the book's accounting periods. When supplied, a revision may not take effect
/// strictly inside any of them: overlapping periods are allowed, so starting one period on the
/// effective date does not mean a longer overlapping period starts there too.
/// </param>
/// <param name="Today">
/// The current UTC accounting date. A revision may not take effect after it: the book's current policy
/// changes when the revision is saved, before the date it is meant to govern, and not every posting
/// producer resolves the policy in force on its accounting date.
/// </param>
public sealed record LedgerBookPolicyRevisionContext(
    DateOnly? LatestClosedPeriodEnd,
    DateOnly? LatestPostingDate,
    DateOnly? LatestGovernedEffectiveFrom,
    DateOnly? Today = null,
    IReadOnlyCollection<DateOnly>? OpenPeriodStarts = null,
    IReadOnlyCollection<(DateOnly Start, DateOnly End)>? PeriodRanges = null);

/// <summary>Stores that can apply a governed, effective-dated ledger book policy revision.</summary>
public interface ILedgerBookPolicyRevisionStore
{
    Task<LedgerBookRecord> ReviseLedgerBookPolicyAsync(
        LedgerBookPolicyRevisionRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// Rules for effective-dated ledger book policy revisions and for which policy version governs a
/// posting's accounting date.
/// </summary>
/// <remarks>
/// <para>
/// A revision is forward-only. It may not take effect on or before the end of a closed period, which
/// would change the methodology of a period already closed; and it may not take effect on or before
/// the date of a posting the book already holds, because that posting was made under the prior
/// version and would otherwise be attributed to the wrong one. Neither case restates anything:
/// the revision is refused and the operator chooses a later date or reopens the period through its
/// own governed workflow.
/// </para>
/// <para>
/// The version in force on a date is resolved from governed revisions (those with an effective
/// date). A date before the first governed revision is under that revision's prior policy. A book
/// with no governed revision is under its current policy, exactly as before this rule existed.
/// Revisions retained without an effective date (creation, legacy baseline, pre-posting corrections)
/// do not split the timeline.
/// </para>
/// </remarks>
public static class LedgerBookPolicyRevisionRules
{
    public const string RequestInvalidCode = "ledger-book.policy-revision-invalid";
    public const string StaleCode = "ledger-book.policy-revision-stale";
    public const string BackdatedCode = "ledger-book.policy-revision-backdated";
    public const string GovernedCode = "ledger-book.policy-revision-governed";
    public const string FutureDatedCode = "ledger-book.policy-revision-future-dated";
    public const string NotPeriodStartCode = "ledger-book.policy-revision-not-period-start";

    /// <summary>Refuses a revision that is incomplete, stale, a no-op, or would apply to history.</summary>
    public static void Validate(LedgerBookPolicyRevisionRequest request, LedgerBookRecord book, LedgerBookPolicyRevisionContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(context);

        if (request.LedgerBookId == Guid.Empty || request.LedgerBookId != book.LedgerBookId)
            throw Invalid("the revision must name the ledger book being revised");
        if (string.IsNullOrWhiteSpace(request.PolicyId) || string.IsNullOrWhiteSpace(request.PolicyVersion))
            throw Invalid("a new accounting policy id and version are required");
        if (string.IsNullOrWhiteSpace(request.RevisedBy))
            throw Invalid("the actor making the revision is required");
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw Invalid("a reason for the revision is required");
        if (request.EffectiveFrom == default)
            throw Invalid("an effective-from accounting date is required");

        if (!Same(request.ExpectedPolicyId, book.AccountingPolicyId) || !Same(request.ExpectedPolicyVersion, book.AccountingPolicyVersion))
        {
            throw new LedgerBookValidationException(
                $"{StaleCode}: ledger book '{book.LedgerBookId:D}' is now under policy '{book.AccountingPolicyId}/{book.AccountingPolicyVersion}', " +
                $"not '{request.ExpectedPolicyId}/{request.ExpectedPolicyVersion}'. Refresh and review the current policy before revising it.");
        }

        if (Same(request.PolicyId, book.AccountingPolicyId) && Same(request.PolicyVersion, book.AccountingPolicyVersion))
            throw Invalid("the requested policy is already the book's current policy");

        if (context.Today is { } today && request.EffectiveFrom > today)
        {
            throw new LedgerBookValidationException(
                $"{FutureDatedCode}: the revision would take effect on {request.EffectiveFrom:yyyy-MM-dd}, after today ({today:yyyy-MM-dd}). " +
                "The book's current policy changes when the revision is saved, before the date it is meant to govern, and not every " +
                "posting producer resolves the policy in force on its accounting date. Revise the policy on or after its effective date.");
        }

        if (context.OpenPeriodStarts is { } starts && !starts.Contains(request.EffectiveFrom))
        {
            throw new LedgerBookValidationException(
                $"{NotPeriodStartCode}: a policy revision takes effect at the start of an open accounting period of the book, so that each " +
                $"period is governed by one policy version; {request.EffectiveFrom:yyyy-MM-dd} is not the start of an open period.");
        }

        var straddled = context.PeriodRanges?
            .Where(range => range.Start < request.EffectiveFrom && request.EffectiveFrom <= range.End)
            .OrderBy(static range => range.Start)
            .Select(static range => ((DateOnly Start, DateOnly End)?)range)
            .FirstOrDefault();
        if (straddled is var (start, end))
        {
            throw new LedgerBookValidationException(
                $"{NotPeriodStartCode}: {request.EffectiveFrom:yyyy-MM-dd} falls inside the book's accounting period " +
                $"{start:yyyy-MM-dd} to {end:yyyy-MM-dd}, which would then be governed by two policy versions. Revise the policy " +
                "from a date no period of the book spans.");
        }

        if (context.LatestClosedPeriodEnd is { } closedEnd && request.EffectiveFrom <= closedEnd)
        {
            throw new LedgerBookValidationException(
                $"{BackdatedCode}: the revision would take effect on {request.EffectiveFrom:yyyy-MM-dd}, inside a closed period ending " +
                $"{closedEnd:yyyy-MM-dd}. Closed periods keep the methodology they were closed under; choose a later date.");
        }

        if (context.LatestPostingDate is { } posted && request.EffectiveFrom <= posted)
        {
            throw new LedgerBookValidationException(
                $"{BackdatedCode}: the book already holds a posting dated {posted:yyyy-MM-dd}, made under the current policy. " +
                $"A revision effective on or before that date would misattribute it; choose a date after {posted:yyyy-MM-dd}.");
        }

        if (context.LatestGovernedEffectiveFrom is { } previous && request.EffectiveFrom <= previous)
        {
            throw new LedgerBookValidationException(
                $"{BackdatedCode}: the current policy took effect on {previous:yyyy-MM-dd}; a later revision must take effect after it.");
        }
    }

    /// <summary>
    /// The policy id and version in force for a posting dated <paramref name="accountingDate"/>,
    /// from the book's retained revisions.
    /// </summary>
    public static (string PolicyId, string PolicyVersion) ResolveInForce(
        LedgerBookRecord book,
        IReadOnlyList<LedgerBookIdentityRevisionRecord> revisions,
        DateOnly accountingDate)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(revisions);

        var governed = revisions
            .Where(revision => revision.LedgerBookId == book.LedgerBookId && revision.EffectiveFrom is not null)
            .OrderBy(static revision => revision.RevisionNo)
            .ToArray();
        if (governed.Length == 0)
            return (book.AccountingPolicyId, book.AccountingPolicyVersion);

        var inForce = governed.LastOrDefault(revision => revision.EffectiveFrom!.Value <= accountingDate);
        if (inForce is not null)
            return (inForce.AccountingPolicyId, inForce.AccountingPolicyVersion);

        var first = governed[0];
        if (string.IsNullOrWhiteSpace(first.PriorAccountingPolicyId) || string.IsNullOrWhiteSpace(first.PriorAccountingPolicyVersion))
            throw new InvalidDataException($"Ledger book '{book.LedgerBookId:D}' governed revision {first.RevisionNo} has no retained prior policy.");
        return (first.PriorAccountingPolicyId, first.PriorAccountingPolicyVersion);
    }

    /// <summary>The book with the policy in force on <paramref name="accountingDate"/> in place of its current policy.</summary>
    public static LedgerBookRecord InForceBook(
        LedgerBookRecord book,
        IReadOnlyList<LedgerBookIdentityRevisionRecord> revisions,
        DateOnly accountingDate)
    {
        var (policyId, policyVersion) = ResolveInForce(book, revisions, accountingDate);
        return book with { AccountingPolicyId = policyId, AccountingPolicyVersion = policyVersion };
    }

    private static bool Same(string? left, string? right)
        => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static LedgerBookValidationException Invalid(string what)
        => new($"{RequestInvalidCode}: {what}.");
}
