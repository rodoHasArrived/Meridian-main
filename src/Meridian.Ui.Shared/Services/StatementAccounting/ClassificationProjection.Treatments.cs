using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

internal sealed partial class ClassificationProjectionService
{
    private static AutomatedJournalDraft CashPayment(AutomatedJournalEvent payment, ClassificationDecision decision,
        ClassificationLedger current, Guid? validating)
    {
        var accrual = AutomatedJournalDraftProjector.Project(payment with
        {
            Kind = decision.Treatment == StatementTreatment.Commission
                ? AutomatedJournalEventKind.CommissionAccrued : AutomatedJournalEventKind.WithholdingTaxAccrued
        });
        var expense = accrual.Lines.Single(l => l.debit > 0).account;
        var payable = accrual.Lines.Single(l => l.credit > 0).account;
        var cash = LedgerAccounts.CashAccount(payment.FinancialAccountId!);
        var related = decision.Review?.Review?.RelatedJournalEntryId;
        var outstanding = current.Posted.SelectMany(p => p.Entry.Lines)
            .Where(l => l.Account == payable).Sum(l => l.Credit - l.Debit);
        var accountPaths = current.Workspace.ChartOfAccounts.Where(n =>
            n.AccountName == payable.Name || n.AccountName == expense.Name).Select(n => n.Path).ToHashSet();
        if (current.Drafts.Any(d => d.JournalEntryId != validating && ClassificationLedger.Pending(d)
            && d.Lines.Any(l => l.LedgerAccountFinancialAccountId == payment.FinancialAccountId &&
                accountPaths.Contains(l.AccountPath)) && !ClassificationEvidence.IsProtected(d)))
            throw new InvalidOperationException("Review the pending fee or tax accrual before recording this payment.");
        if (related is { } prior)
        {
            var posted = current.Journal(prior);
            if (posted?.Entry.Metadata.EffectiveDate is not { } date || date > payment.EffectiveDate ||
                posted.Entry.Lines.Where(l => l.Account == payable).Sum(l => l.Credit - l.Debit) != payment.Amount ||
                posted.Entry.Lines.Where(l => l.Account == expense).Sum(l => l.Debit) != payment.Amount ||
                outstanding < payment.Amount ||
                current.Posted.Any(p => p.GlobalSequence > posted.GlobalSequence && p.Entry.Lines.Any(l =>
                    l.Account == payable && l.Debit > 0)) ||
                current.Draft(prior)?.TreasuryContext?.IdempotencyKey?.StartsWith(
                    DividendSettlementEventProducer.WithholdingAccrualKeyPrefix, StringComparison.OrdinalIgnoreCase) == true)
                throw new InvalidOperationException("Select one outstanding matching non-dividend accrual for this account and amount.");
        }
        else if (outstanding != 0 || current.Posted.Any(p => p.Entry.Metadata.EffectiveDate == payment.EffectiveDate &&
            p.Entry.Lines.Any(l => l.Account == expense && l.Debit == payment.Amount)))
            throw new InvalidOperationException("Verify an existing charge and identify the payable before recognizing another expense.");
        var kind = AutomatedJournalEventKind.StatementCashPayment;
        return accrual with
        {
            Event = payment with { Kind = kind },
            Metadata = accrual.Metadata with { ActivityType = kind.ToString() },
            Lines = [(related.HasValue ? payable : expense, payment.Amount, 0m, null), (cash, 0m, payment.Amount, null)]
        };
    }

    private async Task<AutomatedJournalDraft> ShortCarryAsync(ClassificationPopulation population,
        ClassificationDecision decision, string actor, DateTimeOffset at, CancellationToken ct)
    {
        var instruction = decision.Review?.Review?.ShortCarry;
        var kind = decision.Treatment == StatementTreatment.BorrowFee ? ShortCarryKind.BorrowFee : ShortCarryKind.PaymentInLieu;
        if (instruction is null || instruction.Kind != kind || instruction.Currency != population.Book.BaseCurrency ||
            instruction.FunctionalCurrency != population.Book.BaseCurrency)
            throw new InvalidOperationException("Review the exact lot, lender terms, evidence and book currency for the carrying charge.");
        var s = population.Subject;
        var lot = (await ledger.GetTaxLotsByIdsAsync(s.LedgerBookId, [instruction.TaxLotRecordId], ct)
            .ConfigureAwait(false)).SingleOrDefault();
        var row = decision.Source.Record;
        if (lot is null || lot.LedgerBookId != s.LedgerBookId || lot.TaxLotRecordId != instruction.TaxLotRecordId ||
            lot.SecurityId != row.SecurityId || !string.Equals(lot.Account.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(lot.Account.FinancialAccountId, out var account) || account != s.FundAccountId ||
            lot.AcquiredDate > instruction.AccrualStart)
            throw new InvalidOperationException("The selected short lot does not match the statement account, instrument or dates.");
        ShortCarryPostingGuard.RequireLot(instruction, lot.ToOpenLot());
        return ShortCarryDraftBuilder.BuildDraft(instruction, lot.Account, lot.SecurityId, at, actor);
    }

    private async Task<(AutomatedJournalDraft, ClassificationPopulation, ClassificationDecision)> TransferAsync(
        ClassificationPopulation population, ClassificationDecision decision, AutomatedJournalEvent payment,
        Guid? validating, CancellationToken ct)
    {
        var review = decision.Review?.Review;
        var s = population.Subject;
        var original = decision.Source;
        if (original.Record.CashAmount >= 0 || review?.CounterpartyAccountId is not { } account ||
            account == Guid.Empty || account == s.FundAccountId || string.IsNullOrWhiteSpace(review.CounterpartyEconomicId) ||
            string.IsNullOrWhiteSpace(review.CounterpartyRevisionId))
            throw new InvalidOperationException("Prepare from the outflow after pairing both reviewed sides of this transfer.");
        var destination = await populations.LoadAsync(s with { FundAccountId = account }, population.Period.PeriodId, ct)
            .ConfigureAwait(false);
        if (!destination.Open || destination.CoverageIssues.Count != 0 || destination.Book != population.Book)
            throw new InvalidOperationException("The receiving account must have complete evidence in this same open book and period.");
        var receiving = destination.Current(review.CounterpartyEconomicId, review.CounterpartyRevisionId);
        var other = destination.Classifier.Evaluate(receiving, revalidate: validating.HasValue);
        var reverse = other.Review?.Review;
        if (other.Status != ClassificationStatus.Classified || other.Treatment != StatementTreatment.InternalTransfer ||
            reverse?.CounterpartyAccountId != s.FundAccountId || reverse.CounterpartyEconomicId != original.EconomicId ||
            reverse.CounterpartyRevisionId != original.RevisionId || receiving.Record.TradeDate != original.Record.TradeDate ||
            receiving.Record.CashAmount != payment.Amount || receiving.Record.Currency != original.Record.Currency ||
            receiving.EconomicId == original.EconomicId ||
            validating.HasValue && !destination.History.Changes.Any(c => c.Claim?.JournalEntryId == validating &&
                TransactionClassifier.SameRevision(c.Claim!.Source, receiving)))
            throw new InvalidOperationException("The reciprocal review, dates, currency, amount or receiving revision does not match.");
        var transfer = payment with { Kind = AutomatedJournalEventKind.InternalCashTransfer };
        var metadata = new JournalEntryMetadata(ActivityType: transfer.Kind.ToString(),
            EffectiveDate: transfer.EffectiveDate, IdempotencyKey: transfer.IdempotencyKey);
        return (new(transfer, transfer.Description!,
            [(LedgerAccounts.CashAccount(account.ToString("D")), payment.Amount, 0m, null),
             (LedgerAccounts.CashAccount(payment.FinancialAccountId!), 0m, payment.Amount, null)], metadata), destination, other);
    }

    private async Task<(AutomatedJournalDraft, IReadOnlyDictionary<string, AutomatedJournalEvidenceAssessmentDto>?)>
        DividendAsync(ClassificationPopulation population, ClassificationDecision decision, ClassificationLedger current,
            string actor, DateTimeOffset at, Guid? validating, CancellationToken ct)
    {
        var s = population.Subject;
        var row = decision.Source.Record;
        var account = s.FundAccountId.ToString("D");
        var currency = population.Book.BaseCurrency;
        var date = row.TradeDate;
        AutomatedJournalEventProduction result;
        var declaration = decision.Treatment == StatementTreatment.DividendDeclaration;
        if (declaration)
        {
            if (positions is null || dividends is null)
                throw new InvalidOperationException("Dividend position or corporate-action authority is unavailable.");
            var run = decision.Review?.Review?.PositionRunId ?? decision.Source.RunId;
            var holding = await positions.ResolveAsync(new(
                decision.Source.EconomicId, AutomatedJournalScheduleKind.DividendCapture, s.FundProfileId, s.LedgerBookId,
                population.Period.PeriodId.ToString("D"), s.EntityId.ToString("D"), currency, date, date,
                date, TimeOnly.MinValue, "UTC", actor, TenantId: s.TenantId, CompanyId: s.CompanyId,
                PositionSnapshotScopes: [new(run, account)]), at, ct).ConfigureAwait(false);
            if (!holding.IsReady)
                throw new InvalidOperationException("Select a retained position run with verified ex-date holdings.");
            var samples = holding.Positions.Where(p => string.Equals(p.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase)
                && p.FinancialAccountId == account).ToArray();
            result = await dividends.ProduceAsync(new(samples, currency, date, date, at), ct).ConfigureAwait(false);
        }
        else
        {
            if (settlements is null)
                throw new InvalidOperationException("Dividend settlement authority is unavailable.");
            result = await settlements.EvaluateAsync(new(s.FundProfileId, currency, date, date, at, s.LedgerBookId,
                s.EntityId.ToString("D"), s.TenantId, s.CompanyId), validating, ct).ConfigureAwait(false);
        }

        var kind = declaration ? AutomatedJournalEventKind.DividendDeclared : AutomatedJournalEventKind.DividendReceived;
        var matching = result.Events.Where(e => e.Kind == kind && e.FinancialAccountId == account &&
            e.Amount == row.CashAmount && e.SecurityId == row.SecurityId && e.EffectiveDate == date &&
            string.Equals(e.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matching.Length != 1 || result.EvidenceAssessments.GetValueOrDefault(matching[0].IdempotencyKey!)?.RequiresInvestigation == true)
            throw new InvalidOperationException("Verify exactly one current corporate action, entitlement, date and amount with sufficient evidence.");
        var journalEvent = matching[0];
        var draft = AutomatedJournalDraftProjector.Project(journalEvent);
        if (!declaration)
        {
            var accrual = journalEvent.EvidenceReferences.SingleOrDefault(r => r.Kind == "journal-entry");
            var priorId = accrual?.Uri.Split('/').LastOrDefault();
            if (!Guid.TryParse(priorId, out var id) || current.Journal(id) is not { } prior)
                throw new InvalidOperationException("The posted dividend accrual is missing from this account.");
            var withheld = result.Events.SingleOrDefault(e => e.Kind == AutomatedJournalEventKind.DividendWithholdingSettled &&
                e.FinancialAccountId == account && e.SourceEventId == journalEvent.SourceEventId);
            // Net receipt and withholding form one draft. Neither half can be approved independently.
            if (withheld is not null)
            {
                if (current.Drafts.Any(d => d.TreasuryContext?.IdempotencyKey == withheld.IdempotencyKey))
                    throw new InvalidOperationException("The withholding settlement already has a draft or journal.");
                var leg = AutomatedJournalDraftProjector.Project(withheld);
                var payable = leg.Lines.Single(l => l.debit > 0).account;
                if (current.Posted.SelectMany(p => p.Entry.Lines).Where(l => l.Account == payable)
                    .Sum(l => l.Credit - l.Debit) < withheld.Amount)
                    throw new InvalidOperationException("Dividend withholding exceeds the posted payable.");
                draft = draft with { Lines = draft.Lines.Concat(leg.Lines).ToArray() };
            }
            var receivable = draft.Lines.First(l => l.credit > 0).account;
            if (prior.Entry.Lines.Where(l => l.Account == receivable).Sum(l => l.Debit) != draft.TotalCredits ||
                current.Posted.SelectMany(p => p.Entry.Lines).Where(l => l.Account == receivable)
                    .Sum(l => l.Debit - l.Credit) < draft.TotalCredits)
                throw new InvalidOperationException("The receipt does not clear an outstanding posted dividend receivable.");
        }
        return (draft, result.EvidenceAssessments);
    }
}
