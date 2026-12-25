using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// A deposit says that cash arrived, not why. It becomes a journal only when the reviewer links it to
/// a posted capital call that is still open for at least that amount.
/// </summary>
public static partial class BankJournalProposalPolicy
{
    private const string DepositCategory = "Deposit";
    private const string CapitalCallReceivable = "Capital Call Receivable";
    // The retained bank transaction is numeric(19,4).
    private const decimal MaxBankAmount = 999_999_999_999_999.9999m;

    public static bool IsDeposit(ReconciliationBreakQueueItem item) =>
        item.StatementEvidence?.Match.BankActivity?.Classifications is [{ Category: DepositCategory }];

    public static string CapitalCallSettlementId(PrivateCapitalCallDto call, PrivateCapitalCallLineDto line) =>
        $"capital-call:{Uri.EscapeDataString(call.CallId)}:{Uri.EscapeDataString(line.CommitmentId)}";

    /// <summary>The capital-call records this deposit may use, once its own evidence and chart are current.</summary>
    public static (PrivateCapitalScopeDto? Scope, string? BlockedReason) FindDepositScope(ReconciliationBreakQueueItem item,
        StatementRunWorkflowResult result, Guid? accountEntityId, AccountingConfigurationWorkspaceDto chart)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(chart);
        if (Verify(item, result, out var signed) is { } blocked)
            return (null, blocked);
        if (!IsDeposit(item))
            return (null, NotEligible);
        if (decimal.Round(signed, 4) != signed || signed > MaxBankAmount)
            return (null, "Capital-call cash is retained to four decimal places. Record this deposit manually.");
        var currency = item.StatementEvidence!.Match.BankActivity!.Currency;
        if (VerifyChart(item, currency, chart, out var book) is { } chartBlocked)
            return (null, chartBlocked);
        // Posting accepts capital calls only in the book of the legal entity that owns the cash.
        if (book.FundStructureNodeKind != FundStructureNodeKindDto.Entity || accountEntityId != book.FundStructureNodeId)
            return (null, "Capital-call deposits need a bank account and ledger book that belong to the same legal entity.");
        return (PrivateCapitalAuthorityRules.NormalizeScope(new(item.TenantId!, item.CompanyId!, book.FundStructureNodeId.ToString("D"),
            item.FundProfileId!, book.LedgerBookId, currency)), null);
    }

    /// <summary>Every open capital-call line this deposit could fund. Call after <see cref="FindDepositScope"/>.</summary>
    public static BankJournalReview EvaluateDeposit(ReconciliationBreakQueueItem item, StatementRunWorkflowResult result,
        AccountingConfigurationWorkspaceDto chart, PrivateCapitalScopeDto scope, IReadOnlyList<PrivateCapitalCallDto> calls)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(calls);
        if (Verify(item, result, out var signed) is { } blocked)
            return BankJournalReview.Block(blocked);
        var evidence = item.StatementEvidence!;
        var bank = evidence.Match.BankActivity!;
        var movement = bank.Classifications![0];
        if (VerifyChart(item, bank.Currency, chart, out var book) is { } chartBlocked)
            return BankJournalReview.Block(chartBlocked);

        var fits = calls.Where(call => call.Scope == scope && call.PlanHash == PrivateCapitalCallPlanHash.Compute(call) &&
                call.NoticeDate <= movement.BookingDate)
            .SelectMany(call => call.Lines.Where(line => line.IssuedAmount == line.Amount && line.OutstandingAmount >= signed)
                .Select(line => (Call: call, Line: line))).ToArray();
        var open = fits.Where(row => Guid.TryParse(row.Call.PeriodId, out var period) && period == result.Import.AccountingScope!.AccountingPeriodId)
            .OrderBy(row => row.Call.DueDate).ThenBy(row => row.Call.CallId, StringComparer.Ordinal)
            .ThenBy(row => row.Line.CommitmentId, StringComparer.Ordinal).ToArray();
        if (open.Length == 0)
            return BankJournalReview.Block(fits.Length > 0
                ? "The open capital calls that fit this deposit belong to another accounting period. A call and its funding must use the same period."
                : "No posted capital call has this much still open on the booking date. Post the call first, or identify another source for this deposit.");

        var nodes = ActiveNodes(chart);
        // Capital posting accepts one plain cash account, never a currency-specific name.
        var cash = CashNodes(nodes, bank).Where(node => node.AccountName == "Cash" && string.IsNullOrWhiteSpace(node.Symbol)).ToArray();
        var options = open.Select(row => (row.Call, row.Line, Node: ReceivableNode(nodes, row.Line.InvestorId))).ToArray();
        if (cash.Length != 1 || !HasUniqueNodes(chart, nodes) || options.Any(option => option.Node is null))
            return BankJournalReview.Block("Review the chart for one unambiguous Cash account and one Capital Call Receivable account.");

        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            Rule = "bank-capital-call-proposal-v1",
            item.TenantId,
            item.CompanyId,
            item.BreakId,
            item.AccountingPeriodId,
            evidence.RunId,
            evidence.MatchArtifactSha256,
            result.BankEvidenceDigest,
            item.SourceBreakId,
            Bank = bank,
            Scope = scope,
            book.AccountingPolicyId,
            book.AccountingPolicyVersion,
            chart.ConfigurationVersion,
            Cash = cash[0],
            Calls = options.Select(option => new { option.Call.CallId, option.Call.PlanHash, option.Line, option.Node })
        }));
        return new(new(fingerprint, movement.Category, movement.Rule, movement.LineId, bank.Feed[0].LineId, movement.BookingDate,
            signed.ToString(CultureInfo.InvariantCulture), bank.Currency, AccountingTemplateLineSideDto.Debit, cash[0].Path,
            options.Select(option => option.Node!.Path).Distinct(StringComparer.Ordinal).ToArray(), chart.ConfigurationVersion)
        {
            Settlements = options.Select(option => new BankSettlementOption(CapitalCallSettlementId(option.Call, option.Line), "Capital call",
                option.Call.CallId, option.Line.InvestorId, option.Call.DueDate,
                option.Line.OutstandingAmount.ToString(CultureInfo.InvariantCulture), option.Node!.Path)).ToArray()
        }, null)
        { ExternalAccountId = result.Import.ExternalAccountId };
    }

    // The investor's own receivable first, then the shared one, as the call's issuance resolved it.
    private static ChartOfAccountsNodeDto? ReceivableNode(ChartOfAccountsNodeDto[] nodes, string investorId)
    {
        var receivables = nodes.Where(node => node.AccountName.Equals(CapitalCallReceivable, StringComparison.OrdinalIgnoreCase) &&
            node.AccountType.Equals("Asset", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(node.Symbol)).ToArray();
        var own = receivables.Where(node => string.Equals(node.FinancialAccountId, investorId, StringComparison.OrdinalIgnoreCase)).ToArray();
        return (own.Length > 0 ? own : receivables.Where(node => string.IsNullOrWhiteSpace(node.FinancialAccountId)).ToArray()) is [var node] ? node : null;
    }
}
