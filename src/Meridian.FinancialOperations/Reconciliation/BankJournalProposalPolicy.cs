using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed record BankJournalReview(BankJournalProposal? Proposal, string? BlockedReason)
{
    /// <summary>The verified statement's own key for the bank account the proposal books.</summary>
    public string? ExternalAccountId { get; init; }

    /// <summary>The cash may already be recorded, so no other explanation may be offered either.</summary>
    public bool PossibleDuplicate { get; init; }

    public static BankJournalReview Block(string reason) => new(null, reason);
}

/// <summary>Eligibility and exact double-entry terms for one verified missing bank movement.</summary>
public static partial class BankJournalProposalPolicy
{
    private const string Stale = "The retained comparison is incomplete or has changed. Resume the bank statement report and review its latest cases.";
    private const string NotEligible = "A single missing ledger movement with a confirmed bank transaction ID and a supported fee, interest, transfer, deposit or payment type is required.";

    public static BankJournalReview Evaluate(ReconciliationBreakQueueItem item, StatementRunWorkflowResult result,
        AccountingConfigurationWorkspaceDto chart)
    {
        if (Verify(item, result, out var signed) is { } blocked)
            return BankJournalReview.Block(blocked);
        if (IsTransfer(item) || IsDeposit(item) || IsPayment(item))
            return BankJournalReview.Block(NotEligible);
        return Build(item, item.StatementEvidence!, result.BankEvidenceDigest!, signed, chart) with { ExternalAccountId = result.Import.ExternalAccountId };
    }

    /// <summary>Why this case is not one current, bank-confirmed movement missing from the ledger, or null when it is.</summary>
    private static string? Verify(ReconciliationBreakQueueItem item, StatementRunWorkflowResult result, out decimal signed)
    {
        signed = default;
        if (item.StatementEvidence is not { Match.BankActivity: not null } evidence ||
            string.IsNullOrWhiteSpace(item.TenantId) || string.IsNullOrWhiteSpace(item.CompanyId) ||
            string.IsNullOrWhiteSpace(item.SourceBreakId) || item.SourceType != "statement" ||
            item.SourceImportId != evidence.RunId || string.IsNullOrWhiteSpace(evidence.RunId) ||
            item.Status is not (ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview) ||
            item.Disposition is not null || item.ManualMatchGroup is not null ||
            item.Lineage is { } lineage && (lineage.ClearedAt is not null || lineage.ClearedByRunId is not null ||
                lineage.LastObservedRunId != evidence.RunId || lineage.ObservationState is not ("New" or "Aging" or "Recurring") ||
                lineage.Regrouping is not null) ||
            (item.EvidenceLinks ?? []).Any(link => link.StartsWith("ledger-event:", StringComparison.OrdinalIgnoreCase)) ||
            evidence.Match is not { Tier: "Unmatched", LedgerAllocations.Count: 0, BankActivity.Status: "Confirmed" })
            return NotEligible;
        if (result.Import.AccountingScope is not { } scope || !IsCurrent(item, evidence, result, scope))
            return Stale;
        var import = result.Import;
        if (!IsSupported(evidence.Match, out var amount) ||
            item.Variance != 0 && Math.Abs(item.Variance) != Math.Abs(amount))
            return NotEligible;

        var allocation = evidence.Match.SourceAllocations[0];
        DateOnly?[] dates = [allocation.RecordDate, allocation.SettlementDate, evidence.Match.BankActivity.Feed[0].BookingDate];
        if (allocation.RecordDate < import.StatementPeriodStart || allocation.RecordDate > import.StatementPeriodEnd ||
            result.CaseMatchEvidence!.Values.SelectMany(m => m.LedgerAllocations).Any(other =>
                string.Equals(other.ExternalTransactionId, allocation.ExternalTransactionId, StringComparison.OrdinalIgnoreCase) ||
                other.TransactionType is not null && other.Currency == allocation.Currency && Equal(other.Amount, amount) &&
                (dates.Contains(other.RecordDate) || dates.Contains(other.SettlementDate))))
            return "Review the statement dates and possible competing ledger entries before recording cash.";

        signed = amount;
        return null;
    }

    private static bool IsCurrent(ReconciliationBreakQueueItem item, RetainedStatementCaseEvidence evidence,
        StatementRunWorkflowResult result, StatementAccountingScope scope)
    {
        var import = result.Import;
        var bank = evidence.Match.BankActivity!;
        return result.BankReview is { Current: true, Digest.Length: > 0 } review &&
            review.ReceiptId == bank.StatementReceiptId && import.ExpectedBankStatementReceiptId == review.ReceiptId &&
            import.ImportId == evidence.RunId && Guid.TryParse(item.FundAccountId, out var accountId) &&
            accountId == bank.AccountId && Guid.TryParse(import.FundAccountId, out var sourceId) && sourceId == accountId &&
            item.LedgerBookId == scope.LedgerBookId && item.FundProfileId == scope.FundProfileId &&
            item.AsOfDate == scope.AsOfDate && Guid.TryParse(item.AccountingPeriodId, out var period) && period == scope.AccountingPeriodId &&
            result.ExecutedTolerancePolicy == evidence.TolerancePolicy &&
            Sha256Digest.FixedEquals(result.MatchArtifactSha256, evidence.MatchArtifactSha256) &&
            result.Breaks.Any(b => b.BreakId == item.SourceBreakId && b.ImportId == import.ImportId &&
                b.BreakCode == "BANK_LEDGER_MISSING" && b.Classification is null && b.Status is "Open" or "InReview") &&
            result.CaseMatchEvidence?.GetValueOrDefault(item.SourceBreakId!) is { } match &&
            JsonSerializer.Serialize(match) == JsonSerializer.Serialize(evidence.Match);
    }

    private static bool IsSupported(RetainedStatementMatchEvidence match, out decimal signed)
    {
        signed = default;
        if (match is not
            {
                Tier: "Unmatched", AmountMeasure: "Net amount", LedgerAllocations.Count: 0,
                SourceAllocations: [var source], Residuals.Count: 0, BankActivity:
                {
                    Status: "Confirmed",
                    Rule: "bank-transaction-id-v1", CandidateCount: 1, StatementLineIds: [var lineId],
                    Classifications: [var movement], Feed: [var booked], LedgerEntryIds.Count: 0
                } bank
            } ||
            string.IsNullOrWhiteSpace(source.ExternalTransactionId) || string.IsNullOrWhiteSpace(source.TransactionType) ||
            source.ExternalTransactionId != source.ExternalTransactionId.Trim() || source.Instrument is not null ||
            !Equal(source.Quantity, 0) || bank.Currency != source.Currency ||
            lineId == Guid.Empty || bank.AccountId == Guid.Empty || bank.StatementReceiptId == Guid.Empty ||
            bank.StatementRevision <= 0 || booked.Revision <= 0 || booked.LineId == Guid.Empty || booked.ReceiptId == Guid.Empty ||
            movement.LineId != lineId || movement.BookingDate != source.RecordDate || movement.ValueDate != source.SettlementDate ||
            !TryAmount(movement.Amount, out signed) || signed == 0 || !Equal(source.Amount, signed) ||
            !Equal(bank.StatementTotal, signed) || !Equal(bank.FeedTotal, signed) || !Equal(booked.Amount, signed) || !Equal(bank.Residual, 0))
            return false;
        // The classifier always asks for review of a transfer. The other account's own statement is that review.
        return (movement.ReviewRequired, movement.Category, movement.Rule) is (true, "Transfer", "bank-class-transfer-v1") ||
            // A deposit or payment is only cash. The reviewer names the open item it settles.
            (movement.ReviewRequired, movement.Category, movement.Rule, Math.Sign(signed)) is (true, DepositCategory, "bank-class-settlement-v1", 1) or (true, PaymentCategory, "bank-class-settlement-v1", -1) ||
            !movement.ReviewRequired && (movement.Category, movement.Rule, Math.Sign(signed)) is
            ("Bank fee", "bank-class-fee-v1", -1) or ("Interest expense", "bank-class-interest-v1", -1) or
            ("Interest income", "bank-class-interest-v1", 1);
    }

    private static bool Equal(string? text, decimal expected) => TryAmount(text, out var amount) && amount == expected;

    private static bool TryAmount(string? text, out decimal amount) =>
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);

    private static BankJournalReview Build(ReconciliationBreakQueueItem item, RetainedStatementCaseEvidence evidence,
        string populationDigest, decimal signed, AccountingConfigurationWorkspaceDto chart)
    {
        var bank = evidence.Match.BankActivity!;
        var movement = bank.Classifications![0];
        if (VerifyChart(item, bank.Currency, chart, out var book) is { } blocked)
            return BankJournalReview.Block(blocked);

        var nodes = ActiveNodes(chart);
        var cash = CashNodes(nodes, bank);
        var offsets = nodes.Where(n => string.IsNullOrWhiteSpace(n.FinancialAccountId) && string.IsNullOrWhiteSpace(n.Symbol) &&
            (signed > 0 ? n.AccountType.ToUpperInvariant() is "REVENUE" or "INCOME" : n.AccountType.Equals("Expense", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(n => n.Path, StringComparer.Ordinal).ToArray();
        if (cash.Length != 1 || offsets.Length == 0 || !HasUniqueNodes(chart, nodes))
            return BankJournalReview.Block("Review the chart for one unambiguous cash account and eligible offset accounts.");

        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            Rule = "bank-journal-proposal-v1",
            item.TenantId,
            item.CompanyId,
            item.BreakId,
            item.AccountingPeriodId,
            evidence.RunId,
            evidence.MatchArtifactSha256,
            populationDigest,
            item.SourceBreakId,
            bank.AccountId,
            bank.StatementReceiptId,
            bank.StatementRevision,
            movement,
            Feed = bank.Feed[0],
            book.LedgerBookId,
            book.AccountingPolicyId,
            book.AccountingPolicyVersion,
            chart.ConfigurationVersion,
            Cash = cash[0],
            Offsets = offsets
        }));
        return new(new(fingerprint, movement.Category, movement.Rule, movement.LineId, bank.Feed[0].LineId, movement.BookingDate,
            Math.Abs(signed).ToString(CultureInfo.InvariantCulture), bank.Currency,
            signed > 0 ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit,
            cash[0].Path, offsets.Select(n => n.Path).ToArray(), chart.ConfigurationVersion), null);
    }

    private static string? VerifyChart(ReconciliationBreakQueueItem item, string currency, AccountingConfigurationWorkspaceDto chart,
        out LedgerBookDto book)
    {
        var books = chart.LedgerBooks.Where(b => b.LedgerBookId == item.LedgerBookId).ToArray();
        book = books.Length == 1 ? books[0] : null!;
        return chart.Status != AccountingConfigurationStatusDto.Active || chart.FundProfileId != item.FundProfileId ||
            chart.ValidationIssues.Any(i => i.Severity == AccountingConfigurationValidationSeverityDto.Critical) ||
            chart.TenantId != item.TenantId || chart.CompanyId != item.CompanyId || chart.LedgerBookId != item.LedgerBookId ||
            string.IsNullOrWhiteSpace(chart.ConfigurationVersion) || book is not { AccountingBasis: AccountingBasisKindDto.Primary } ||
            book.FundProfileId != item.FundProfileId || book.BaseCurrency != currency
            ? "An active primary book and chart in the statement currency are required. Review FX separately." : null;
    }

    private static ChartOfAccountsNodeDto[] ActiveNodes(AccountingConfigurationWorkspaceDto chart) =>
        chart.ChartOfAccounts.Where(n => !n.IsArchived && n.IntercompanyRole is null &&
            !string.IsNullOrWhiteSpace(n.Path) && !string.IsNullOrWhiteSpace(n.NodeId)).ToArray();

    private static ChartOfAccountsNodeDto[] CashNodes(ChartOfAccountsNodeDto[] nodes, BankActivityMatchEvidence bank) =>
        nodes.Where(n => n.AccountType.Equals("Asset", StringComparison.OrdinalIgnoreCase) &&
            (n.AccountName == "Cash" || n.AccountName == $"Cash ({bank.Currency})") &&
            (string.IsNullOrWhiteSpace(n.Symbol) || n.Symbol == bank.Currency) &&
            (string.IsNullOrWhiteSpace(n.FinancialAccountId) || Guid.TryParse(n.FinancialAccountId, out var id) && id == bank.AccountId)).ToArray();

    private static bool HasUniqueNodes(AccountingConfigurationWorkspaceDto chart, ChartOfAccountsNodeDto[] nodes) =>
        nodes.Select(n => n.NodeId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == nodes.Length &&
        chart.ChartOfAccounts.Select(n => n.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() == chart.ChartOfAccounts.Count;
}
