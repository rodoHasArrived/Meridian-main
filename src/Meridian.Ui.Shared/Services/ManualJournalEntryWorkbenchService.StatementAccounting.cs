using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ManualJournalEntryWorkbenchService
{
    private readonly Func<IStatementClassificationDraftGuard?>? _classificationGuard;

    private static void EnsureClassificationSaveAuthority(SaveManualJournalEntryDraftRequest request,
        ManualJournalEntryDraftDto? existing, bool trusted)
    {
        if (ClassificationEvidence.IsProtected(existing) || (!trusted &&
            (ClassificationEvidence.IsProtected(request.Draft) || request.EvidenceLinks?.Any(ClassificationEvidence.IsLink) == true)))
            throw new InvalidOperationException("Statement drafts are prepared from retained activity and cannot be edited or relinked manually.");
    }

    private Task ValidateStatementAccountingAsync(ManualJournalEntryDraftDto draft, CancellationToken ct)
    {
        if (!ClassificationEvidence.IsProtected(draft))
            return Task.CompletedTask;
        var guard = _classificationGuard?.Invoke()
            ?? throw new InvalidOperationException("The statement accounting authority is unavailable.");
        return guard.ValidateAsync(draft, ct);
    }

    // A correction links to the original journal. Its own independent identity cannot claim the source event again.
    private static ManualJournalEntryDraftDto CorrectStatementDraft(ManualJournalEntryDraftDto posted,
        ManualJournalEntryDraftDto correction)
    {
        var source = $"manual-journal://{posted.JournalEntryId:D}";
        return correction with
        {
            TreasuryContext = new(correction.AccountingDate, $"statement-correction|{posted.JournalEntryId:D}|{correction.JournalEntryId:D}"),
            EvidenceLinks = correction.EvidenceLinks.Where(link => !ClassificationEvidence.IsLink(link))
                .Append(source).Distinct().ToArray(),
            Lines = correction.Lines.Select(line => ClassificationEvidence.IsLink(line.EvidenceLink)
                ? line with { EvidenceLink = source } : line).ToArray()
        };
    }
}
