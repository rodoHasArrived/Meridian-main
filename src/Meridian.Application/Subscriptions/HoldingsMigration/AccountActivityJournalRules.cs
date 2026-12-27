using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Accounts = Meridian.Application.Subscriptions.HoldingsMigration.AccountActivityJournalAccounts;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

internal sealed record ActivityJournalLine(string Account, bool IsDebit, decimal Amount);

/// <summary>
/// The journal one retained transaction implies. Cash is always the source's own net amount, and an
/// amount the source did not state is never derived: the transaction is held instead.
/// </summary>
internal static class AccountActivityJournalRules
{
    public static (IReadOnlyList<ActivityJournalLine> Lines, ActivityJournalFinding? Held) Convert(StagedActivityRow row)
    {
        static (IReadOnlyList<ActivityJournalLine>, ActivityJournalFinding?) Hold(string code, string message) => ([], new(code, message));

        if (row.ActivityType is AccountActivityType.TransferIn or AccountActivityType.TransferOut)
            return Hold("CostBasisNotStated", "A security transfer states units, not their cost. Bring its lots in through the open-lot exchange.");
        if (row.NetCashAmount is not { } net)
            return Hold("CashNotStated", "The transaction states no net cash amount.");
        if (row.JournalPreview is { } measured)
        {
            // The register keeps the measurements of a revision but not its proposed lines, so propose them again.
            var preview = MeasuredActivityJournal.Preview(measured.Classification, measured.Cash, measured.Components, row.GrossAmount, row.Fees);
            return preview.ReviewReason is { } reason
                ? Hold("MeasurementsNeedReview", reason)
                : (preview.JournalLines.Select(line => new ActivityJournalLine(MeasuredAccount(line, preview.Classification),
                    line.Side == AccountingTemplateLineSideDto.Debit, line.Amount)).ToArray(), null);
        }

        var cash = new ActivityJournalLine(Accounts.Cash, net > 0m, Math.Abs(net));
        IReadOnlyList<ActivityJournalLine>? lines = row.ActivityType switch
        {
            AccountActivityType.Deposit => [cash, new(Accounts.Contributions, false, net)],
            AccountActivityType.Withdrawal => [new(Accounts.Withdrawals, true, -net), cash],
            AccountActivityType.Fee => [new(Accounts.AccountFees, true, -net), cash],
            AccountActivityType.Buy when row.GrossAmount is { } gross
                => [new(Accounts.Securities, true, gross), new(Accounts.TradingCosts, true, row.Fees ?? 0m), cash],
            AccountActivityType.Sell when row.GrossAmount is { } gross
                => [cash, new(Accounts.TradingCosts, true, row.Fees ?? 0m), new(Accounts.SaleProceedsClearing, false, gross)],
            AccountActivityType.Dividend when row.GrossAmount is { } gross
                => [cash, new(Accounts.IncomeCharges, true, row.Fees ?? 0m), new(Accounts.DividendIncome, false, gross)],
            AccountActivityType.Interest when row.GrossAmount is { } gross
                => [cash, new(Accounts.IncomeCharges, true, row.Fees ?? 0m), new(Accounts.InterestIncome, false, gross)],
            _ => null
        };
        if (lines is null)
            return Hold("AmountsNotStated", "The transaction does not state the amounts a journal needs.");
        var used = lines.Where(line => line.Amount != 0m).ToArray();
        if (used.Length == 0)
            return Hold("NoAmount", "Every amount is zero, so there is nothing to record.");
        var difference = used.Sum(line => line.IsDebit ? line.Amount : -line.Amount);
        if (difference != 0m)
            return row.Fees is null
                ? Hold("ChargesNotStated", $"Net cash and gross amount differ by {Math.Abs(difference):0.############################} and the source states no fees. State the fees and submit a higher revision.")
                : Hold("AmountsDoNotBalance", "The stated gross, fees and net cash do not balance.");
        return (used, null);
    }

    private static string MeasuredAccount(GeneratedPostingLineDto line, string classification) => line.EconomicComponentId switch
    {
        null => Accounts.Cash,
        AccountingEconomicComponents.Principal => classification == MeasuredActivityJournal.Purchase ? Accounts.Securities : Accounts.LoanPrincipal,
        AccountingEconomicComponents.AccruedInterest => Accounts.AccruedInterest,
        AccountingEconomicComponents.Interest => Accounts.InterestIncome,
        AccountingEconomicComponents.WithholdingTax => Accounts.WithholdingTax,
        AccountingEconomicComponents.Commission or AccountingEconomicComponents.Fee
            => classification == MeasuredActivityJournal.Purchase ? Accounts.TradingCosts : Accounts.AccountFees,
        var other => throw new InvalidOperationException($"Component '{other}' has no journal account.")
    };
}
