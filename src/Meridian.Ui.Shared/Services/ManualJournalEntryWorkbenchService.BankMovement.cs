using System.Globalization;
using Meridian.Application.Reconciliation;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ManualJournalEntryWorkbenchService
{
    private const string BankMovementDuplicate = "manual-je.bank-movement-duplicate";
    private const string CapitalAuthorityRequired = "manual-je.capital-authority-required";
    private const string PayableChanged = "manual-je.bank-payable-changed";
    private const string PayableEntity = "manual-je.bank-payable-entity";
    private const string LoanCashChanged = "manual-je.bank-loan-changed";
    private const string LoanCashEntity = "manual-je.bank-loan-entity";
    private const string StatementLineTag = LoanCashSettlements.StatementLineTag;
    private readonly Lazy<IAccountQueryService?> _accountQueries;

    // A linked bank draft stays editable, but it cannot be submitted or posted as a different movement.
    private async Task ValidateBankMovementAsync(
        ManualJournalEntryDraftDto draft, Func<string, string?> accountName, List<AccountingConfigurationValidationIssueDto> issues, CancellationToken ct)
    {
        if (draft.BankMovement is not { } movement)
            return;
        // These checks stop a second posting. A posted entry must not lose its status to a later one.
        if (!IsPosted(draft))
        {
            // A rejected draft can be edited back to life after a later case recorded the same movement.
            var bookDrafts = await _draftStore.ListAsync(NormalizeFundProfileId(draft.FundProfileId), draft.LedgerBookId, ct,
                NormalizeOptional(draft.TenantId), NormalizeOptional(draft.CompanyId)).ConfigureAwait(false);
            if (movement.FindDuplicate(bookDrafts, draft.JournalEntryId) is { } recorded)
                issues.Add(Issue(BankMovementDuplicate, AccountingConfigurationValidationSeverityDto.Critical,
                    $"Journal {recorded.JournalEntryId:D} ({recorded.Status}) already records bank transaction {string.Join(" or ", movement.Sides.Select(side => side.ExternalTransactionId))}.",
                    "bankMovement", "Keep one journal for this bank transaction. Validate this draft, then reject it."));
            else
                // Either side of a transfer can already be in the ledger on its own.
                foreach (var side in movement.Sides)
                    await ValidateBankMovementIsNotPostedAsync(draft, side, accountName(side.CashAccountPath), issues, ct).ConfigureAwait(false);
        }
        if (movement.Payable is { } payable && !IsPosted(draft))
            await ValidatePayableAsync(draft, movement, payable, accountName(payable.AccountPath), issues, ct).ConfigureAwait(false);
        if (movement.LoanCash is { } loan && !IsPosted(draft))
            await ValidateLoanCashAsync(draft, movement, loan, issues, ct).ConfigureAwait(false);
        if (movement.FindDifference(draft) is { } difference)
            issues.Add(Issue("manual-je.bank-movement-changed", AccountingConfigurationValidationSeverityDto.Critical,
                difference, "bankMovement", "Restore the retained bank terms, or reject this draft and review the case."));
    }

    private static bool IsPosted(ManualJournalEntryDraftDto draft) => draft.Status is ManualJournalEntryStatusDto.Posted
        or ManualJournalEntryStatusDto.CloseLocked or ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked;

    // Posting repeats this inside its own transaction; here it reaches the reviewer before approval.
    private async Task ValidatePayableAsync(ManualJournalEntryDraftDto draft, BankMovementJournalSource movement, BankPayableSource payable,
        string? accountName, List<AccountingConfigurationValidationIssueDto> issues, CancellationToken ct)
    {
        if (_journalStore is null || draft.LedgerBookId is not { } bookId || !decimal.TryParse(movement.SignedAmount,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var signed))
            return;
        var posted = await BankJournalReviewAdapter.ReadPayableJournalsAsync(_journalStore, bookId, ct, draft.JournalEntryId).ConfigureAwait(false);
        if (PayableSettlements.FindPossiblePayment(posted, -signed, movement.BookingDate, draft.EntityId) is { } recorded)
            issues.Add(Issue(BankMovementDuplicate, AccountingConfigurationValidationSeverityDto.Critical,
                BankJournalProposalPolicy.PossiblePaymentReason(recorded),
                "bankMovement", "Validate this draft and reject it. If the posted journal is wrong, reverse it first."));
        var book = await _journalStore.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false);
        var open = PayableSettlements.FindOpen(posted).SingleOrDefault(row => row.JournalEntryId == payable.AccrualJournalEntryId && row.Account.Name == accountName &&
                row.Account.FinancialAccountId == payable.FinancialAccountId);
        if (open is null || open.OpenAmount < -signed)
            issues.Add(Issue(PayableChanged, AccountingConfigurationValidationSeverityDto.Critical,
                $"Accrual {payable.AccrualJournalEntryId:D} has {open?.OpenAmount ?? 0m:0.##########} left to pay, which does not cover this payment.",
                "bankMovement", "Review the accrual and its other payments, or reject this draft and review the case."));
        else if (_accountQueries.Value is not { } accounts || !BankJournalProposalPolicy.SharesEntity(open,
                     BankJournalProposalPolicy.BookEntity(book?.FundStructureNodeKind, book?.FundStructureNodeId),
                     (await accounts.GetAccountAsync(movement.FinancialAccountId, ct).ConfigureAwait(false))?.EntityId))
            issues.Add(Issue(PayableEntity, AccountingConfigurationValidationSeverityDto.Critical,
                $"Accrual {payable.AccrualJournalEntryId:D} and the bank account that paid it could not be confirmed as the same legal entity.",
                "bankMovement", "Check the legal entity of the bank account and the accrual, or reject this draft and record the payment by hand."));
    }

    private async Task ValidateLoanCashAsync(ManualJournalEntryDraftDto draft, BankMovementJournalSource movement, BankLoanCashSource loan,
        List<AccountingConfigurationValidationIssueDto> issues, CancellationToken ct)
    {
        if (_journalStore is null || draft.LedgerBookId is not { } bookId || !decimal.TryParse(movement.SignedAmount,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var signed))
            return;
        var posted = await BankJournalReviewAdapter.ReadLoanCashJournalsAsync(_journalStore, bookId, movement.BookingDate, ct, draft.JournalEntryId).ConfigureAwait(false);
        if (LoanCashSettlements.FindPossibleMove(posted, signed, movement.BookingDate) is { } recorded)
            issues.Add(Issue(BankMovementDuplicate, AccountingConfigurationValidationSeverityDto.Critical,
                BankJournalProposalPolicy.PossibleMoveReason(recorded),
                "bankMovement", "Validate this draft and reject it. If the posted journal is wrong, reverse it first."));
        var open = LoanCashSettlements.FindOpen(posted).SingleOrDefault(cash => cash.JournalEntryId == loan.LoanJournalEntryId);
        var book = await _journalStore.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false);
        if (signed > 0m && await FundedACallAsync(draft, movement, book, signed, ct).ConfigureAwait(false))
            issues.Add(Issue(BankMovementDuplicate, AccountingConfigurationValidationSeverityDto.Critical, PrivateCapitalPostingAuthority.DuplicateReceiptMessage,
                "bankMovement", "Check that funding. If it is this deposit, validate this draft and reject it."));
        if (open is null || Math.Sign(open.OpenAmount) != Math.Sign(signed) || Math.Abs(open.OpenAmount) < Math.Abs(signed))
            issues.Add(Issue(LoanCashChanged, AccountingConfigurationValidationSeverityDto.Critical,
                $"Loan journal {loan.LoanJournalEntryId:D} has {Math.Abs(open?.OpenAmount ?? 0m):0.##########} of its cash left to place, which does not cover this bank movement.",
                "bankMovement", "Review the loan activity and its other bank movements, or reject this draft and review the case."));
        else if (LoanCashSettlements.FindUnnamedMove(posted, open) is { } unnamed)
            issues.Add(Issue(LoanCashChanged, AccountingConfigurationValidationSeverityDto.Critical, BankJournalProposalPolicy.UnnamedMoveReason(unnamed),
                "bankMovement", "Reverse that journal and place its cash from the bank case, or reject this draft."));
        else if (_accountQueries.Value is not { } accounts || !BankJournalProposalPolicy.OwnsBook(
                     BankJournalProposalPolicy.BookEntity(book?.FundStructureNodeKind, book?.FundStructureNodeId),
                     (await accounts.GetAccountAsync(movement.FinancialAccountId, ct).ConfigureAwait(false))?.EntityId))
            issues.Add(Issue(LoanCashEntity, AccountingConfigurationValidationSeverityDto.Critical,
                "The loan book and this bank account could not be confirmed as the same legal entity.",
                "bankMovement", "Check the legal entity of the bank account, or reject this draft and review the case."));
    }

    // An uploaded bank observation of the same deposit may have funded a capital call since the case was reviewed.
    private async Task<bool> FundedACallAsync(ManualJournalEntryDraftDto draft, BankMovementJournalSource movement, LedgerBookRecord? book,
        decimal amount, CancellationToken ct)
    {
        if (_privateCapitalAuthorityStore is null || BankJournalProposalPolicy.BookEntity(book?.FundStructureNodeKind, book?.FundStructureNodeId) is not { } entity ||
            NormalizeOptional(draft.TenantId) is not { } tenant || NormalizeOptional(draft.CompanyId) is not { } company)
            return false;
        var scope = PrivateCapitalAuthorityRules.NormalizeScope(new(tenant, company, entity, draft.FundProfileId, book!.LedgerBookId, movement.Currency));
        return PrivateCapitalPostingAuthority.HasPossibleDuplicateReceipt(
            BankJournalReviewAdapter.StatementReceipt(scope, movement.BookingDate, movement.ValueDate, amount, movement.FinancialAccountId),
            await _privateCapitalAuthorityStore.ListPostingReceiptsAsync(scope, ct).ConfigureAwait(false),
            await ListBankTransactionsAsync(ct).ConfigureAwait(false));
    }

    // The cash can also reach the ledger outside this workbench, or as an ordinary journal, after the
    // proposal was saved. This applies the proposal's own competing-entry rule to the current ledger.
    private async Task ValidateBankMovementIsNotPostedAsync(ManualJournalEntryDraftDto draft, BankMovementJournalSource movement,
        string? cashAccountName, List<AccountingConfigurationValidationIssueDto> issues, CancellationToken ct)
    {
        if (_journalStore is null || draft.LedgerBookId is not { } bookId || !Guid.TryParse(draft.PeriodId, out var periodId) ||
            !decimal.TryParse(movement.SignedAmount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var signed) ||
            await _journalStore.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false) is not { } book ||
            await _journalStore.GetPeriodAsync(periodId, ct).ConfigureAwait(false) is not { } period)
            return; // The scope checks report a missing book or period, and posting requires both.

        DateOnly[] dates = [movement.BookingDate, movement.ValueDate];
        var account = movement.FinancialAccountId.ToString("D");
        var query = new InternalLedgerTransactionQuery(account, await BankAccountAliasesAsync(movement, account, ct).ConfigureAwait(false),
            dates.Append(period.StartDate).Min(), dates.Append(period.EndDate).Max(), book.BaseCurrency);
        var posted = (await _journalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId,
                EffectiveFrom: query.PeriodStart, EffectiveTo: query.PeriodEnd), ct).ConfigureAwait(false))
            .Where(record => record.Entry.JournalEntryId != draft.JournalEntryId).ToArray();
        var byReference = posted.ToDictionary(record => $"internal:journal:{record.Entry.JournalEntryId:D}");

        foreach (var entry in LedgerJournalInternalTransactionSource.ProjectPosted(posted, query))
        {
            var record = byReference[entry.EvidenceReference];
            var sameTransaction = string.Equals(entry.ExternalTransactionId, movement.ExternalTransactionId, StringComparison.OrdinalIgnoreCase);
            if (!sameTransaction && !SameCash(entry, record) || !await IsStandingAsync(record).ConfigureAwait(false))
                continue;
            issues.Add(Issue(BankMovementDuplicate, AccountingConfigurationValidationSeverityDto.Critical, sameTransaction
                    ? $"Posted journal {record.Entry.JournalEntryId:D} already records bank transaction {movement.ExternalTransactionId}."
                    : $"Posted journal {record.Entry.JournalEntryId:D} moves the same amount on this bank account on {entry.TradeDate:yyyy-MM-dd}.",
                "bankMovement", "Validate this draft and reject it, then resume the statement report. If the posted journal is wrong, reverse it first."));
            return;
        }

        // Cash posted without a bank account is invisible to the comparison, so it cannot be proved to be
        // this movement. Show it to the reviewer instead of refusing.
        foreach (var record in posted.Where(IsUnattributedCash))
        {
            var source = record.Entry;
            var attributed = record with
            {
                Entry = new JournalEntry(source.JournalEntryId, source.Timestamp, source.Description, source.Lines,
                    source.Metadata with { FinancialAccountId = account })
            };
            if (LedgerJournalInternalTransactionSource.ProjectPosted([attributed], query).FirstOrDefault(entry => SameCash(entry, record)) is not { } entry ||
                !await IsStandingAsync(record).ConfigureAwait(false))
                continue;
            issues.Add(Issue("manual-je.bank-movement-possible-duplicate", AccountingConfigurationValidationSeverityDto.Warning,
                $"Posted journal {record.Entry.JournalEntryId:D} moves the same cash amount on {entry.TradeDate:yyyy-MM-dd} but names no bank account.",
                "bankMovement", "Confirm that journal is a different movement before approving this one."));
            return;
        }

        bool SameCash(InternalLedgerTransaction entry, LedgerJournalEntryRecord record) =>
            entry.NetAmount == signed && string.Equals(entry.Currency, movement.Currency, StringComparison.OrdinalIgnoreCase) &&
            (dates.Contains(entry.TradeDate) || dates.Contains(entry.SettlementDate)) &&
            // An entry prepared from another verified statement line is a different movement of the same size.
            !(record.Entry.Metadata.Tags?.TryGetValue(StatementLineTag, out var line) == true && line != movement.StatementLineId.ToString("D"));

        bool IsUnattributedCash(LedgerJournalEntryRecord record) => cashAccountName is not null &&
            string.IsNullOrWhiteSpace(record.Entry.Metadata.FinancialAccountId) &&
            record.Entry.Lines.All(line => string.IsNullOrWhiteSpace(line.Account.FinancialAccountId)) &&
            record.Entry.Lines.Any(line => line.Account.Name == cashAccountName);

        // A workbench reversal carries only its source journal, so its lines decide whether it cancels one.
        async Task<bool> IsStandingAsync(LedgerJournalEntryRecord record)
        {
            // A reversal is not a movement of its own, whichever way the original was signed. Reversing a
            // reversal is: it puts the original back.
            if (await FindReversedAsync(record).ConfigureAwait(false) is { } reversed &&
                await FindReversedAsync(reversed).ConfigureAwait(false) is null)
                return false;
            var children = await _journalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId,
                SourceJournalEntryId: record.Entry.JournalEntryId), ct).ConfigureAwait(false);
            foreach (var child in children.Where(child => child.SourceJournalEntryId == record.Entry.JournalEntryId && Cancels(child, record)))
            {
                // A reversed reversal puts the original back.
                var undone = await _journalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId,
                    SourceJournalEntryId: child.Entry.JournalEntryId), ct).ConfigureAwait(false);
                if (!undone.Any(next => next.SourceJournalEntryId == child.Entry.JournalEntryId && Cancels(next, child)))
                    return false;
            }
            return true;
        }

        async Task<LedgerJournalEntryRecord?> FindReversedAsync(LedgerJournalEntryRecord record) =>
            record.SourceJournalEntryId is not { } sourceId ? null
                : (await _journalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId, JournalEntryId: sourceId), ct).ConfigureAwait(false))
                    .FirstOrDefault(source => source.Entry.JournalEntryId == sourceId && Cancels(record, source));

        static bool Cancels(LedgerJournalEntryRecord correction, LedgerJournalEntryRecord original)
        {
            static Dictionary<LedgerAccount, decimal> Net(LedgerJournalEntryRecord record) => record.Entry.Lines
                .GroupBy(line => line.Account).ToDictionary(group => group.Key, group => group.Sum(line => line.Debit - line.Credit));
            var before = Net(original);
            var after = Net(correction);
            return before.Count == after.Count && before.All(pair => after.TryGetValue(pair.Key, out var amount) && amount == -pair.Value);
        }
    }

    // Every name the statement comparison accepts for this account. Looking up fewer would let a journal
    // the comparison matches to this movement go unnoticed here.
    private async Task<IReadOnlyList<string>> BankAccountAliasesAsync(BankMovementJournalSource movement, string account, CancellationToken ct)
    {
        var retained = _accountQueries.Value is { } accounts
            ? await accounts.GetAccountAsync(movement.FinancialAccountId, ct).ConfigureAwait(false) : null;
        return new[] { account, retained?.LedgerReference, movement.ExternalAccountId }
            .Where(static alias => !string.IsNullOrWhiteSpace(alias)).Select(static alias => alias!.Trim()).ToArray();
    }

    // Movements that were settled or recorded another way can never be submitted or posted, so an
    // independent reviewer may reject the draft where it stands.
    private static ManualJournalEntryDraftDto RequireRejectable(ManualJournalEntryDraftDto draft) =>
        draft.Status is ManualJournalEntryStatusDto.Draft or ManualJournalEntryStatusDto.NeedsFix
            or ManualJournalEntryStatusDto.Approved &&
        draft.BankMovement is not null && draft.ValidationIssues.Any(static issue => issue.Code is BankMovementDuplicate or CapitalAuthorityRequired
            or PayableChanged or PayableEntity or LoanCashChanged or LoanCashEntity)
            ? draft
            : RequireStatus(draft, ManualJournalEntryStatusDto.Submitted, JournalEntryLifecycleActionDto.Reject);

    // The clone would otherwise reuse the posted adjustment's identity, and the ledger would refuse to post it.
    private static ManualJournalEntryDraftDto WithBreakCorrectionIdentity(ManualJournalEntryDraftDto correction) =>
        correction with
        {
            TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
            { IdempotencyKey = "recon-break-adjustment-correction|" + correction.JournalEntryId.ToString("D") }
        };

    // The statement comparison reads these to clear the movement by its bank identity.
    private static void AddBankMovementTags(Dictionary<string, string> tags, ManualJournalEntryDraftDto draft)
    {
        if (draft.BankMovement is not { } movement)
            return;
        AddMetadataTag(tags, "reconciliationBreakId", draft.ReconciliationBreakId);
        AddMetadataTag(tags, StatementLineTag, movement.StatementLineId.ToString("D"));
        AddMetadataTag(tags, "bankMovement.bankLineId", movement.BankLineId.ToString("D"));
        AddMetadataTag(tags, "bankMovement.proposalFingerprint", movement.ProposalFingerprint);
        AddMetadataTag(tags, "settlementDate", movement.ValueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        AddMetadataTag(tags, BankMovementJournalSource.TransactionTypeTag, movement.TransactionType);
        AddMetadataTag(tags, PayableSettlements.AccrualTag, movement.Payable?.AccrualJournalEntryId.ToString("D"));
        AddMetadataTag(tags, LoanCashSettlements.LoanJournalTag, movement.LoanCash?.LoanJournalEntryId.ToString("D"));
        if (movement.Counterpart is not { } other)
            return;
        void AddOther(string name, string? value) =>
            AddMetadataTag(tags, BankMovementJournalSource.AccountTag(other.FinancialAccountId, name), value);
        AddOther("externalTransactionId", other.ExternalTransactionId);
        AddOther("settlementDate", other.ValueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        AddOther(BankMovementJournalSource.TransactionTypeTag, other.TransactionType);
        AddOther("reconciliationBreakId", other.ReconciliationBreakId);
        AddOther("statementLineId", other.StatementLineId.ToString("D"));
        AddOther("bankLineId", other.BankLineId.ToString("D"));
    }
}
