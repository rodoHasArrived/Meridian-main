using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// A payment says that cash left, not why. It becomes a journal only when the reviewer links it to the
/// posted accrual it pays, so the expense is never recorded a second time.
/// </summary>
public static partial class BankJournalProposalPolicy
{
    private const string PaymentCategory = "Payment";

    public static bool IsPayment(ReconciliationBreakQueueItem item) =>
        item.StatementEvidence?.Match.BankActivity?.Classifications is [{ Category: PaymentCategory }];

    public static string PayableSettlementId(OpenPayable payable) =>
        $"{BankSettlementOption.PayablePrefix}{payable.JournalEntryId:D}:{Uri.EscapeDataString(payable.Account.Name)}:{Uri.EscapeDataString(payable.Account.FinancialAccountId ?? "")}";

    /// <summary>Every posted accrual this payment could settle.</summary>
    public static BankJournalReview EvaluatePayment(ReconciliationBreakQueueItem item, StatementRunWorkflowResult result,
        AccountingConfigurationWorkspaceDto chart, IReadOnlyList<OpenPayable> payables)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentNullException.ThrowIfNull(payables);
        if (Verify(item, result, out var signed) is { } blocked)
            return BankJournalReview.Block(blocked);
        if (!IsPayment(item))
            return BankJournalReview.Block(NotEligible);
        var evidence = item.StatementEvidence!;
        var bank = evidence.Match.BankActivity!;
        var movement = bank.Classifications![0];
        if (VerifyChart(item, bank.Currency, chart, out var book) is { } chartBlocked)
            return BankJournalReview.Block(chartBlocked);

        var amount = Math.Abs(signed);
        var open = payables.Where(payable => payable.AccruedOn <= movement.BookingDate && payable.OpenAmount >= amount &&
            payable.Account is { Symbol: null, SecurityId: null }).ToArray();
        if (open.Length == 0)
            return BankJournalReview.Block("No posted fee or expense accrual has this much left to pay on the booking date. Post the accrual first, or identify what this payment settled.");

        var nodes = ActiveNodes(chart);
        var cash = CashNodes(nodes, bank);
        var options = open.Select(payable => (Payable: payable, Node: PayableNode(nodes, payable))).ToArray();
        if (cash.Length != 1 || !HasUniqueNodes(chart, nodes) || options.Any(option => option.Node is null))
            return BankJournalReview.Block("Review the chart for one unambiguous cash account and one account for each payable.");

        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            Rule = "bank-payable-proposal-v1",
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
            Cash = cash[0],
            Payables = options.Select(option => new { Id = PayableSettlementId(option.Payable), option.Payable.AccruedOn, option.Payable.OpenAmount, option.Node })
        }));
        return new(new(fingerprint, movement.Category, movement.Rule, movement.LineId, bank.Feed[0].LineId, movement.BookingDate,
            amount.ToString(CultureInfo.InvariantCulture), bank.Currency, AccountingTemplateLineSideDto.Credit, cash[0].Path,
            options.Select(option => option.Node!.Path).Distinct(StringComparer.Ordinal).ToArray(), chart.ConfigurationVersion)
        {
            Settlements = options.Select(option => new BankSettlementOption(PayableSettlementId(option.Payable), BankSettlementOption.PayableKind,
                option.Payable.Description, option.Payable.Account.Name, option.Payable.AccruedOn,
                option.Payable.OpenAmount.ToString("0.##########", CultureInfo.InvariantCulture), option.Node!.Path)).ToArray()
        }, null)
        { ExternalAccountId = result.Import.ExternalAccountId };
    }

    // The payable's own chart account first, then the shared one, as the accrual resolved it.
    private static ChartOfAccountsNodeDto? PayableNode(ChartOfAccountsNodeDto[] nodes, OpenPayable payable)
    {
        var named = nodes.Where(node => node.AccountName == payable.Account.Name &&
            node.AccountType.Equals("Liability", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(node.Symbol)).ToArray();
        var own = named.Where(node => !string.IsNullOrWhiteSpace(node.FinancialAccountId) &&
            string.Equals(node.FinancialAccountId, payable.Account.FinancialAccountId, StringComparison.OrdinalIgnoreCase)).ToArray();
        return (own.Length > 0 ? own : named.Where(node => string.IsNullOrWhiteSpace(node.FinancialAccountId)).ToArray()) is [var node] ? node : null;
    }
}
