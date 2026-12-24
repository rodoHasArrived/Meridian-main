using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Loan cash is already posted by the loan book, under the loan. The bank line only says which bank account
/// it reached, so the journal moves that cash and leaves the loan's balances alone.
/// </summary>
public static partial class BankJournalProposalPolicy
{
    public static string LoanSettlementId(OpenLoanCash cash)
    {
        ArgumentNullException.ThrowIfNull(cash);
        return $"{BankSettlementOption.LoanPrefix}{cash.JournalEntryId:D}";
    }

    public static string PossibleMoveReason(LedgerJournalEntryRecord recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        return $"Posted journal {recorded.Entry.JournalEntryId:D} moves the same amount for a loan without naming the activity, and may already record this cash. Review that journal first.";
    }

    public static string UnnamedMoveReason(LedgerJournalEntryRecord unnamed)
    {
        ArgumentNullException.ThrowIfNull(unnamed);
        return $"Posted journal {unnamed.Entry.JournalEntryId:D} moved loan cash without naming the loan, so what is left of the recorded activity is not known. Review that journal first.";
    }

    /// <summary>Every recorded loan activity whose cash this deposit or payment could be.</summary>
    public static BankJournalReview EvaluateLoanCash(ReconciliationBreakQueueItem item, StatementRunWorkflowResult result,
        AccountingConfigurationWorkspaceDto chart, IReadOnlyList<LedgerJournalEntryRecord> posted, Guid? accountEntityId)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentNullException.ThrowIfNull(posted);
        if (Verify(item, result, out var signed) is { } blocked)
            return BankJournalReview.Block(blocked);
        if (!IsDeposit(item) && !IsPayment(item))
            return BankJournalReview.Block(NotEligible);
        var evidence = item.StatementEvidence!;
        var bank = evidence.Match.BankActivity!;
        var movement = bank.Classifications![0];
        if (VerifyChart(item, bank.Currency, chart, out var book) is { } chartBlocked)
            return BankJournalReview.Block(chartBlocked);

        var amount = Math.Abs(signed);
        if (LoanCashSettlements.FindPossibleMove(posted, signed, movement.BookingDate) is { } recorded)
            return BankJournalReview.Block(PossibleMoveReason(recorded)) with { PossibleDuplicate = true };
        var open = LoanCashSettlements.FindOpen(posted).Where(cash => Math.Sign(cash.OpenAmount) == Math.Sign(signed) &&
                Math.Abs(cash.OpenAmount) >= amount && (cash.Currency is null || cash.Currency == bank.Currency) &&
                cash.RecordedOn <= movement.BookingDate && cash.RecordedOn >= movement.BookingDate.AddDays(-LoanCashSettlements.OfferDays))
            // An equal amount near the booking date is the likeliest match. The reviewer still chooses.
            .OrderBy(cash => Math.Abs(cash.OpenAmount) != amount).ThenByDescending(cash => cash.RecordedOn).ThenBy(cash => cash.JournalEntryId).ToArray();
        if (open.Length == 0)
            return BankJournalReview.Block(signed > 0m
                ? "If this is a loan repayment, record it in the loan book first."
                : "If this is a loan drawdown, record it in the loan book first.");
        var unnamed = open.Select(cash => LoanCashSettlements.FindUnnamedMove(posted, cash, movement.BookingDate)).ToArray();
        open = open.Where((_, index) => unnamed[index] is null).ToArray();
        if (open.Length == 0)
            return BankJournalReview.Block(UnnamedMoveReason(unnamed[0]!));
        if (!OwnsBook(BookEntity(book.FundStructureNodeKind, book.FundStructureNodeId), accountEntityId))
            return BankJournalReview.Block("The recorded loan activity belongs to another legal entity than this bank account.");

        var nodes = ActiveNodes(chart);
        var cashNodes = CashNodes(nodes, bank);
        var options = open.Select(cash => (Cash: cash, Node: LoanCashNode(nodes, cash))).Where(option => option.Node is not null).ToArray();
        if (cashNodes.Length != 1 || !HasUniqueNodes(chart, nodes) || options.Length == 0)
            return BankJournalReview.Block("Review the chart for one unambiguous cash account for this bank account and one for the loan's cash.");

        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            Rule = "bank-loan-cash-proposal-v1",
            item.TenantId,
            item.CompanyId,
            item.BreakId,
            item.AccountingPeriodId,
            evidence.RunId,
            evidence.MatchArtifactSha256,
            result.BankEvidenceDigest,
            item.SourceBreakId,
            Bank = bank,
            book.LedgerBookId,
            book.AccountingPolicyId,
            book.AccountingPolicyVersion,
            chart.ConfigurationVersion,
            Cash = cashNodes[0],
            Loans = options.Select(option => new { option.Cash, option.Node })
        }));
        return new(new(fingerprint, movement.Category, movement.Rule, movement.LineId, bank.Feed[0].LineId, movement.BookingDate,
            amount.ToString(CultureInfo.InvariantCulture), bank.Currency,
            signed > 0m ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit, cashNodes[0].Path,
            options.Select(option => option.Node!.Path).Distinct(StringComparer.Ordinal).ToArray(), chart.ConfigurationVersion)
        {
            Settlements = options.Select(option => new BankSettlementOption(LoanSettlementId(option.Cash), BankSettlementOption.LoanKind,
                option.Cash.Description, option.Cash.Loan, option.Cash.RecordedOn,
                Math.Abs(option.Cash.OpenAmount).ToString("0.##########", CultureInfo.InvariantCulture), option.Node!.Path)).ToArray()
        }, null)
        { ExternalAccountId = result.Import.ExternalAccountId };
    }

    /// <summary>Whether this bank account may hold the book's cash. A book above the entity is left to the reviewer.</summary>
    public static bool OwnsBook(string? bookEntityId, Guid? accountEntityId) =>
        bookEntityId is null || Guid.TryParse(bookEntityId, out var id) && id == accountEntityId;

    /// <summary>
    /// One proposal from two possible explanations of the same cash. Cash that may already be recorded stays
    /// blocked whatever else could explain it.
    /// </summary>
    public static BankJournalReview Combine(BankJournalReview review, BankJournalReview loans)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(loans);
        if (review.PossibleDuplicate)
            return review;
        if (loans.PossibleDuplicate)
            return loans;
        if (loans.Proposal is not { } loan)
            return review.Proposal is not null || review.BlockedReason == loans.BlockedReason ? review
                : BankJournalReview.Block($"{review.BlockedReason} {loans.BlockedReason}");
        if (review.Proposal is not { } proposal)
            return loans;
        return review with
        {
            Proposal = proposal with
            {
                Fingerprint = Sha256Digest.ComputeUtf8($"{proposal.Fingerprint}|{loan.Fingerprint}"),
                OffsetAccountPaths = proposal.OffsetAccountPaths.Union(loan.OffsetAccountPaths, StringComparer.Ordinal).ToArray(),
                Settlements = [.. proposal.Settlements!, .. loan.Settlements!]
            }
        };
    }

    // The loan's own chart account first, then the shared one, as the loan book resolved it.
    private static ChartOfAccountsNodeDto? LoanCashNode(ChartOfAccountsNodeDto[] nodes, OpenLoanCash cash)
    {
        var named = nodes.Where(node => node.AccountName == cash.Account.Name &&
            node.AccountType.Equals("Asset", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(node.Symbol)).ToArray();
        var own = named.Where(node => string.Equals(node.FinancialAccountId, cash.Account.FinancialAccountId, StringComparison.OrdinalIgnoreCase)).ToArray();
        return (own.Length > 0 ? own : named.Where(node => string.IsNullOrWhiteSpace(node.FinancialAccountId)).ToArray()) is [var node] ? node : null;
    }
}
