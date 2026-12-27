namespace Meridian.Ledger;

/// <summary>Journal-level attribution under the same rules as the statement roll-forwards.</summary>
public sealed record LedgerJournalStatementActivity(
    LedgerCashFlowStatement Cash, LedgerPartnersCapitalStatement Capital, bool IsClosingTransfer);

public static partial class LedgerFinancialStatementBuilder
{
    /// <summary>
    /// Projects one already scoped report journal from zero opening balances. Cash classification,
    /// capital allocations, attributed fees and closing transfers use the statement builder itself.
    /// This does not post a journal or change any ledger balance.
    /// </summary>
    public static LedgerJournalStatementActivity ProjectJournalActivity(
        JournalEntry journal, LedgerLineDimensionSet? dimensions, LedgerStatementControlDefinition? cashFxControl)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var balances = journal.Lines.Where(line => MatchesScope(line, null, dimensions))
            .GroupBy(line => line.Account)
            .ToDictionary(group => group.Key, group => Ledger.CalculateNetBalance(
                group.Key, group.Sum(line => line.Debit), group.Sum(line => line.Credit)));
        var period = new PeriodInputs(journal.Timestamp, journal.Timestamp,
            new Dictionary<LedgerAccount, decimal>(), balances, [journal]);
        return new(BuildCashFlowStatement(period, null, dimensions, cashFxControl),
            BuildPartnersCapitalStatement(period, null, dimensions, NetIncomeOf(balances)),
            IsClosingTransfer(journal, null, dimensions));
    }
}
