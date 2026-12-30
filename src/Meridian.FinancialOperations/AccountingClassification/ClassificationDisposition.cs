using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

/// <summary>One disposition per accepted event. A workbench status alone cannot prove a journal posted.</summary>
internal sealed class ClassificationDisposition(ClassificationPopulation population,
    IReadOnlyList<ManualJournalEntryDraftDto> drafts, IReadOnlyList<LedgerJournalEntryRecord> posted)
{
    internal ClassificationPopulation Population => population;
    internal StatementTradeLedger Trades { get; } = new(population, posted);
    private readonly ClassificationDuplicates _duplicates = new(population);
    private readonly TransactionClassifier _classifier = population.Classifier;
    private readonly IReadOnlyDictionary<Guid, ManualJournalEntryDraftDto> _drafts = drafts
        .Where(d => d.FundProfileId == population.Subject.FundProfileId && d.LedgerBookId == population.Subject.LedgerBookId &&
            d.TenantId == population.Subject.TenantId && d.CompanyId == population.Subject.CompanyId &&
            Guid.TryParse(d.EntityId, out var entity) && entity == population.Subject.EntityId)
        .ToDictionary(d => d.JournalEntryId);
    private readonly IReadOnlyDictionary<Guid, LedgerJournalEntryRecord> _posted = posted.ToDictionary(j => j.Entry.JournalEntryId);
    private readonly ILookup<string, ClassificationChange> _reviews = population.History.Changes
        .Where(c => c.Review?.PeriodId == population.Period.PeriodId).ToLookup(c => c.Review!.Source.EconomicId);

    internal ManualJournalEntryDraftDto? Draft(Guid id) => _drafts.GetValueOrDefault(id);
    internal LedgerJournalEntryRecord? Journal(Guid id) => _posted.GetValueOrDefault(id);

    internal ClassificationDecision Evaluate(AcceptedFinancialTransaction source) => Hold(EvaluateEvent(source));

    /// <summary>Unresolved matches from other imports. An approved copy no longer competes with the activity it repeats.</summary>
    internal IReadOnlyList<AcceptedFinancialTransaction> Duplicates(AcceptedFinancialTransaction source) =>
        IsApprovedCopy(source) ? [] : _duplicates.Matches(source).Where(m => !IsApprovedCopy(m)).ToArray();

    /// <summary>Activity that could still reach the ledger waits until every match has a decision.</summary>
    internal ClassificationDecision Hold(ClassificationDecision decision)
    {
        if (decision.Status is not (ClassificationStatus.Unmatched or ClassificationStatus.Ambiguous or ClassificationStatus.Classified
                or ClassificationStatus.Reserved or ClassificationStatus.AwaitingApproval) ||
            Duplicates(decision.Source) is not { Count: > 0 } matches)
            return decision;
        return decision with { Status = ClassificationStatus.PossibleDuplicate, Explanation = Describe(matches) };
    }

    internal static string Describe(IReadOnlyList<AcceptedFinancialTransaction> matches) =>
        $"{matches.Count} accepted activit{(matches.Count == 1 ? "y" : "ies")} from another import " +
        $"{(matches.Count == 1 ? "has" : "have")} the same amount, currency and date, including {Label(matches[0])}. " +
        "Exclude the copy or confirm that both occurred.";

    private static string Label(AcceptedFinancialTransaction source) =>
        $"{source.Institution} {source.Record.ExternalTransactionId ?? source.EconomicId}";

    private bool IsApprovedCopy(AcceptedFinancialTransaction source) =>
        _reviews[source.EconomicId].LastOrDefault()?.Review is
        { Action: ClassificationReviewAction.ApproveExclusion, CounterpartyEconomicId: not null } &&
        EvaluateEvent(source).Status == ClassificationStatus.Excluded;

    internal static bool Approved(AcceptedFinancialTransaction source, IEnumerable<ClassificationChange> reviews,
        ClassificationChange last, ClassificationReview review)
    {
        var request = reviews.SkipLast(1).LastOrDefault();
        return review.Action == ClassificationReviewAction.ApproveExclusion &&
            request?.Review is { Action: ClassificationReviewAction.RequestExclusion } pending &&
            TransactionClassifier.SameRevision(pending.Source, source) && pending.PolicyId == review.PolicyId &&
            pending.CounterpartyEconomicId == review.CounterpartyEconomicId &&
            pending.CounterpartyRevisionId == review.CounterpartyRevisionId &&
            !string.Equals(request.Actor.Trim(), last.Actor.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private ClassificationDecision EvaluateEvent(AcceptedFinancialTransaction source)
    {
        // A posted journal is a fact, whatever was requested about the activity afterwards.
        var trade = Trades.Posted(source);
        if (trade is { Status: ClassificationStatus.Posted })
            return trade;
        var decision = _classifier.Evaluate(source);
        var claim = decision.Recognition;
        var reviews = _reviews[source.EconomicId];
        var last = reviews.LastOrDefault();
        if (last?.Review is { Action: ClassificationReviewAction.ApproveExclusion or ClassificationReviewAction.RequestExclusion } review
            && TransactionClassifier.SameRevision(review.Source, source) && review.PolicyId == population.Book.AccountingPolicyId
            && CanExclude(source, claim))
        {
            var kept = review.CounterpartyEconomicId is null ? null : population.Transactions.FirstOrDefault(t =>
                t.EconomicId == review.CounterpartyEconomicId && t.RevisionId == review.CounterpartyRevisionId);
            // Excluding a copy is only sound while the activity it repeats is still accounted for.
            if (review.CounterpartyEconomicId is not null && (kept is null || !StatementTradeLedger.CanRepeat(source, kept)))
                return new(source, ClassificationStatus.CorrectionRequired,
                    "The activity this row repeats changed or left the population. Review this activity again.",
                    Review: last, Recognition: claim);
            var approved = Approved(source, reviews, last, review);
            return new(source, approved ? ClassificationStatus.Excluded : ClassificationStatus.ExclusionPending,
                kept is null ? last.Rationale : $"Copy of {Label(kept)}. {last.Rationale}", Review: last, Recognition: claim);
        }
        if (trade is not null)
            return trade;
        if ((claim?.Treatment ?? decision.Treatment) == StatementTreatment.Commission && Trades.IncludesCharge(source))
            return decision with { Status = ClassificationStatus.CorrectionRequired, Explanation = StatementTradeLedger.ChargeConflict };
        if (claim is null && decision.Review is null && decision.Status == ClassificationStatus.Unsupported &&
            Trades.Matched(source) is { } order)
            return order;
        if (claim is null || decision.Status == ClassificationStatus.CorrectionRequired)
            return decision;
        if (claim.FundProfileId != population.Subject.FundProfileId || claim.LedgerBookId != population.Book.LedgerBookId ||
            claim.OrganizationId != population.OrganizationId)
            return decision with
            {
                Status = ClassificationStatus.CorrectionRequired,
                Explanation = "The reporting scope changed. Review the original reservation before closing."
            };
        var draft = Draft(claim.JournalEntryId);
        var receipt = Journal(claim.JournalEntryId);
        if (draft is null && receipt is null)
            return decision with { Explanation = "The event is reserved. Resume preparation to recover its workbench draft." };
        if (draft is not null && ClassificationDraftGuard.Matches(claim, draft))
        {
            if (receipt is not null && ClassificationDraftGuard.Posted(claim, receipt) &&
                draft.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked)
                return decision with { Status = ClassificationStatus.Posted };
            if (receipt is null && ClassificationLedger.Pending(draft))
                return decision with
                {
                    Status = ClassificationStatus.AwaitingApproval,
                    Explanation = $"Workbench status is {draft.Status}. Complete independent review and posting."
                };
            if (receipt is null && draft.Status == ManualJournalEntryStatusDto.Rejected)
                return decision with { Status = ClassificationStatus.Rejected, Explanation = "The workbench rejected this reservation. Resolve the rejection with supporting evidence." };
        }
        return decision with
        {
            Status = ClassificationStatus.CorrectionRequired,
            Explanation = "Review the retained journal and any current reversal, rebook or interrupted posting before clearing this event."
        };
    }

    internal bool CanExclude(AcceptedFinancialTransaction source, StatementRecognition? claim)
    {
        if (!Trades.CanExclude(source))
            return false;
        if (claim is null)
            return true;
        var draft = Draft(claim.JournalEntryId);
        var receipt = Journal(claim.JournalEntryId);
        if (receipt is null)
            return draft is null || draft.Status == ManualJournalEntryStatusDto.Rejected;
        if (draft is null || !ClassificationDraftGuard.Posted(claim, receipt))
            return false;
        var correction = draft.Status switch
        {
            ManualJournalEntryStatusDto.Reversed => draft.Reversal?.ReversalJournalEntryId,
            ManualJournalEntryStatusDto.Rebooked => draft.Rebook?.RebookJournalEntryId,
            _ => null
        };
        return correction is { } id && Draft(id)?.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked &&
            Journal(id)?.Entry.Metadata.IdempotencyKey == $"statement-correction|{claim.JournalEntryId:D}|{id:D}";
    }
}
