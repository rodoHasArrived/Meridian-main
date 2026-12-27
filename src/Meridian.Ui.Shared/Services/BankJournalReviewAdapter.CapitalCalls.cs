using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

internal sealed partial class BankJournalReviewAdapter
{
    private const string CapitalUnavailable = "Capital-call records or their bank evidence store are unavailable, so this deposit cannot be linked to a call.";

    private async Task<BankJournalReview> ReviewDepositAsync(ReconciliationBreakQueueItem item, StatementRunWorkflowResult run,
        AccountingConfigurationWorkspaceDto chart, CancellationToken ct)
    {
        var (scope, calls, blocked) = await ReadCallsAsync(item, run, chart, ct).ConfigureAwait(false);
        return scope is null ? BankJournalReview.Block(blocked!) with { PossibleDuplicate = blocked == PrivateCapitalPostingAuthority.DuplicateReceiptMessage } : BankJournalProposalPolicy.EvaluateDeposit(item, run, chart, scope, calls);
    }

    private async Task<(PrivateCapitalScopeDto? Scope, IReadOnlyList<PrivateCapitalCallDto> Calls, string? BlockedReason)> ReadCallsAsync(
        ReconciliationBreakQueueItem item, StatementRunWorkflowResult run, AccountingConfigurationWorkspaceDto chart, CancellationToken ct)
    {
        if (accounts is null || capital is null || banking is null)
            return (null, [], CapitalUnavailable);
        var account = await accounts.GetAccountAsync(item.StatementEvidence!.Match.BankActivity!.AccountId, ct).ConfigureAwait(false);
        var (scope, blocked) = BankJournalProposalPolicy.FindDepositScope(item, run, account?.EntityId, chart);
        if (scope is null)
            return (null, [], blocked);
        var movement = item.StatementEvidence.Match.BankActivity!.Classifications![0];
        var amount = decimal.Parse(movement.Amount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        var line = StatementReceipt(scope, movement.BookingDate, movement.ValueDate, amount, item.StatementEvidence.Match.BankActivity!.AccountId);
        if (PrivateCapitalPostingAuthority.HasPossibleDuplicateReceipt(line, await capital.ListPostingReceiptsAsync(scope, ct).ConfigureAwait(false),
                await banking.GetBankTransactionsAsync(line.EntityId, ct).ConfigureAwait(false)))
            return (null, [], PrivateCapitalPostingAuthority.DuplicateReceiptMessage);
        return (scope, await capital.ListCallsAsync(scope, ct).ConfigureAwait(false), null);
    }

    /// <summary>This statement line as capital-call evidence, to compare with funding that was evidenced another way.</summary>
    internal static BankTransactionDto StatementReceipt(PrivateCapitalScopeDto scope, DateOnly booking, DateOnly value, decimal amount, Guid financialAccountId) =>
        new(Guid.Empty, Guid.Parse(scope.EntityId), "CapitalCallFunding", booking, booking, value, amount, scope.Currency, JsonSerializer.Serialize(new
        {
            kind = PrivateCapitalPostingAuthority.StatementEvidenceKind,
            financialAccountId = financialAccountId.ToString("D")
        }), DateTimeOffset.UnixEpoch, false);

    /// <summary>Turns the reviewer's chosen open item into posting terms. It creates no payment and posts no cash.</summary>
    internal Task<BankSettlementTerms> PrepareSettlementAsync(ReconciliationBreakQueueItem item, BankSettlementOption option,
        BankMovementJournalSource movement, string actor, CancellationToken ct) => BankSettlementOption.IsPayable(option.Id)
        ? PreparePaymentAsync(item, option, movement, ct)
        : BankSettlementOption.IsLoan(option.Id) ? PrepareLoanCashAsync(item, option, movement, ct) : PrepareFundingAsync(item, option, movement, actor, ct);

    /// <summary>The confirmed statement line becomes the retained bank evidence, which posting reads again.</summary>
    private async Task<BankSettlementTerms> PrepareFundingAsync(ReconciliationBreakQueueItem item, BankSettlementOption option,
        BankMovementJournalSource movement, string actor, CancellationToken ct)
    {
        const string changed = "The capital call changed after the proposal was shown. Reload the case and review the current proposal.";
        var (run, blocked) = await ReadRunAsync(item, item.StatementEvidence!, ct).ConfigureAwait(false);
        if (run is null)
            throw new ReconciliationBreakAdjustmentConflictException(blocked!);
        var chart = await configuration!.GetWorkspaceAsync(item.FundProfileId!, item.LedgerBookId!.Value, ct,
            item.TenantId, item.CompanyId).ConfigureAwait(false);
        var (scope, calls, callsBlocked) = await ReadCallsAsync(item, run, chart, ct).ConfigureAwait(false);
        if (scope is null)
            throw new ReconciliationBreakAdjustmentConflictException(callsBlocked!);
        var amount = decimal.Parse(movement.SignedAmount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        var chosen = calls.SelectMany(call => call.Lines.Select(line => (Call: call, Line: line)))
            .Where(row => BankJournalProposalPolicy.CapitalCallSettlementId(row.Call, row.Line) == option.Id).ToArray();
        if (chosen is not [var (call, line)] || line.OutstandingAmount < amount)
            throw new ReconciliationBreakAdjustmentConflictException(changed);

        var source = await RetainBankMovementAsync(scope, item, movement, amount, actor, ct).ConfigureAwait(false);
        // The receipt follows the bank's own transaction, so a corrected amount or date still funds only once.
        var receiptId = "bank-" + BankIdentity(scope, movement).ToString("D");
        var commitment = new InvestorCommitment(line.CommitmentId, scope.FundProfileId, scope.LedgerBookId, line.CapitalAccountId,
            line.InvestorId, scope.Currency, line.IssuedAmount, call.NoticeDate, null, CommitmentStatus.Active);
        var authority = new PrivateCapitalPostingAuthorityDto(scope, call.CallId, line.CommitmentId, line.CommitmentRevision, call.PlanHash,
            "Funding", amount, movement.BookingDate, receiptId, source.BankTransactionId.ToString("D"),
            PrivateCapitalPostingAuthority.BankTransactionHash(source))
        { CashFinancialAccountId = movement.FinancialAccountId };
        var draft = PrivateCapitalPostingAuthority.Bind(CapitalCallDraftFactory.BuildCapitalCallFundingDraft(commitment, line.InstallmentId, amount,
            movement.BookingDate, source.RecordedAt, movement.FinancialAccountId.ToString("D"), fundingReceiptId: receiptId),
            authority, line.InvestorId, line.CapitalAccountId);
        var receivable = draft.Lines.Single(entry => entry.credit > 0m);
        return new(call.PeriodId, scope.EntityId, ManualJournalEntryTypeDto.CapitalCall, new TreasuryLedgerContextDto(
                EffectiveDate: movement.BookingDate,
                IdempotencyKey: draft.Metadata.IdempotencyKey,
                FundEventId: draft.Metadata.FundEventId,
                FundEventType: draft.Metadata.FundEventType,
                CapitalAccountId: draft.Metadata.CapitalAccountId,
                InvestorId: draft.Metadata.InvestorId,
                SettlementReference: movement.ExternalTransactionId),
            LedgerDimensionMapper.ToDto(receivable.dimensions)!, receivable.account.FinancialAccountId!, draft.Description)
        { PrivateCapitalAuthorityJson = PrivateCapitalPostingAuthority.Serialize(authority) };
    }

    private static Guid BankIdentity(PrivateCapitalScopeDto scope, BankMovementJournalSource movement, params string[] terms) =>
        new(Meridian.Contracts.Integrity.Sha256Digest.ComputeBytesUtf8(string.Join('|', [PrivateCapitalPostingAuthority.StatementEvidenceKind,
            scope.TenantId, scope.CompanyId, movement.FinancialAccountId.ToString("D"), movement.ExternalTransactionId.ToUpperInvariant(), .. terms])).AsSpan(0, 16));

    // Each version of a bank transaction has one retained record, whichever case or save reaches it first.
    // A journal binds to that record's hash, so later evidence can never rewrite what a reviewer approved.
    private async Task<BankTransactionDto> RetainBankMovementAsync(PrivateCapitalScopeDto scope, ReconciliationBreakQueueItem item,
        BankMovementJournalSource movement, decimal amount, string actor, CancellationToken ct)
    {
        var id = BankIdentity(scope, movement, amount.ToString("0.0000", CultureInfo.InvariantCulture), movement.Currency,
            movement.BookingDate.ToString("O", CultureInfo.InvariantCulture), movement.ValueDate.ToString("O", CultureInfo.InvariantCulture));
        var now = clock.GetUtcNow();
        var bank = item.StatementEvidence!.Match.BankActivity!;
        var expected = new BankTransactionDto(id, Guid.Parse(scope.EntityId), "CapitalCallFunding", movement.BookingDate, movement.BookingDate,
            movement.ValueDate, amount, movement.Currency, JsonSerializer.Serialize(new
            {
                kind = PrivateCapitalPostingAuthority.StatementEvidenceKind,
                tenantId = scope.TenantId,
                companyId = scope.CompanyId,
                financialAccountId = movement.FinancialAccountId.ToString("D"),
                externalTransactionId = movement.ExternalTransactionId,
                reconciliationBreakId = item.BreakId,
                statementLineId = movement.StatementLineId.ToString("D"),
                statementReceiptId = bank.StatementReceiptId.ToString("D"),
                bankLineId = movement.BankLineId.ToString("D"),
                bankReceiptId = bank.Feed[0].ReceiptId.ToString("D")
            }), new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero), false, actor);
        if (await FindAsync().ConfigureAwait(false) is not { } retained)
        {
            await banking!.InsertBankTransactionAsync(expected, ct).ConfigureAwait(false);
            retained = await FindAsync().ConfigureAwait(false)
                ?? throw new ReconciliationBreakAdjustmentConflictException("The bank evidence was not saved. Try again.");
        }
        return !retained.IsVoided && PrivateCapitalPostingAuthority.StatementAccount(retained) == movement.FinancialAccountId &&
            retained with { ExternalRef = expected.ExternalRef, RecordedAt = expected.RecordedAt, RecordedBy = expected.RecordedBy } == expected
            ? retained
            : throw new ReconciliationBreakAdjustmentConflictException(
                $"Bank transaction {movement.ExternalTransactionId} is already retained with other terms, or was voided. Review the earlier evidence first.");

        // The identity is global, so look across entities rather than only in this one.
        async Task<BankTransactionDto?> FindAsync() => (await banking!.GetBankTransactionsAsync(null, ct).ConfigureAwait(false))
            .SingleOrDefault(row => row.BankTransactionId == id);
    }
}
