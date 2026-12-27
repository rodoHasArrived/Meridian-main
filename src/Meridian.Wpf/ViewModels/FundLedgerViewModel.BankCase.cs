using Meridian.Contracts.Workstation;
using Meridian.Wpf.Models;

namespace Meridian.Wpf.ViewModels;

public sealed partial class FundLedgerViewModel
{
    private bool AllowsSelectedBreak(string action) =>
        SelectedBreakQueueItem is { } row && AllowsBreakCommand(row, _currentReconciliationDetail, action);

    internal static bool AllowsBreakCommand(FundReconciliationBreakQueueRow row, FundReconciliationDetailModel? detail, string action)
    {
        if (!row.HasBankEvidence)
            return row.Allows(action);
        return detail?.BankCase is { } current && current.BreakId == row.BreakId && current.Version == row.Version &&
            current.PermittedCommands?.Any(command => command.Action == action && command.Enabled) == true;
    }

    // Statement cases are scoped by the queue, not by the strategy-run endpoint.
    // Preserve the authorized detail and do not turn bank/feed evidence into ledger match candidates.
    internal static FundReconciliationDetailModel? BankCaseDetail(
        FundReconciliationBreakQueueRow row, ReconciliationBreakQueueItem? bank, string fundProfileId)
    {
        if (bank?.StatementEvidence?.Match.BankActivity is not { } evidence ||
            bank.BreakId != row.BreakId || bank.Version != row.Version || bank.RunId != row.RunId ||
            !string.Equals(bank.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
            return null;
        return new(FundReconciliationSourceType.BankStatement, row.BreakId, row.DisplayLabel,
            row.SourceObservationDetail + DescribeBankEvidence(evidence), row.StatusLabel,
            "Retained bank and statement comparison", row.LastUpdatedAtText, evidence.AccountId, Guid.Empty,
            bank.RunId, bank.BreakId, bank.PermittedCommands is not null, 1, 0, 1, bank.Variance, 0,
            bank.Reason, "This case concerns bank cash.", [], [], [], [])
        {
            BankCase = bank,
            BreakAmountDisplayOverride = row.VarianceText
        };
    }

    internal static string DescribeBankProposal(ReconciliationBreakQueueItem item)
    {
        if (item.BankProposal is not { } proposal)
            return item.AdjustmentReview is { } journal
                ? $"Linked journal {journal.JournalEntryId:D} · {journal.Status} · {journal.BlockedReason}"
                : item.PermittedCommands?.FirstOrDefault(c => c.Action == "PrepareAdjustment")?.DisabledReason
                    ?? "Review the retained source before resolving this bank case.";
        var offset = proposal.CashSide == Meridian.Contracts.Ledger.AccountingTemplateLineSideDto.Debit ? "Credit" : "Debit";
        return $"{proposal.Category} · {proposal.AccountingDate:yyyy-MM-dd} · Suggested bank journal\n" +
            $"{proposal.CashSide} {proposal.Amount} {proposal.Currency} · {proposal.CashAccountPath}\n" +
            $"{offset} {proposal.Amount} {proposal.Currency} · Eligible accounts {string.Join(", ", proposal.OffsetAccountPaths)}\n" +
            (proposal.Counterpart is { } other ? $"Other side: {other.AccountName} · bank transaction {other.ExternalTransactionId}\n" : "") +
            "The statement and bank agree. No journal has been created.";
    }
}
