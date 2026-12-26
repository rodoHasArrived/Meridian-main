using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>One disposition per accepted event. A workbench status alone cannot prove a journal posted.</summary>
internal sealed class ClassificationDisposition(ClassificationPopulation population,
    IReadOnlyList<ManualJournalEntryDraftDto> drafts, IReadOnlyList<LedgerJournalEntryRecord> posted)
{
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

    internal ClassificationDecision Evaluate(AcceptedFinancialTransaction source)
    {
        var decision = _classifier.Evaluate(source);
        var claim = decision.Recognition;
        var reviews = _reviews[source.EconomicId];
        var last = reviews.LastOrDefault();
        if (last?.Review is { Action: ClassificationReviewAction.ApproveExclusion or ClassificationReviewAction.RequestExclusion } review
            && TransactionClassifier.SameRevision(review.Source, source) && review.PolicyId == population.Book.AccountingPolicyId
            && CanExclude(claim))
        {
            var request = reviews.SkipLast(1).LastOrDefault();
            var approved = review.Action == ClassificationReviewAction.ApproveExclusion &&
                request?.Review is { Action: ClassificationReviewAction.RequestExclusion } pending &&
                TransactionClassifier.SameRevision(pending.Source, source) && pending.PolicyId == review.PolicyId &&
                !string.Equals(request.Actor.Trim(), last.Actor.Trim(), StringComparison.OrdinalIgnoreCase);
            return new(source, approved ? ClassificationStatus.Excluded : ClassificationStatus.ExclusionPending,
                last.Rationale, Review: last, Recognition: claim);
        }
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

    internal bool CanExclude(StatementRecognition? claim)
    {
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
