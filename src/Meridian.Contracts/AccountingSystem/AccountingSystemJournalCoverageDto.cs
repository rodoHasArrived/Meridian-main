namespace Meridian.Contracts.AccountingSystem;

/// <summary>
/// Adapter receipt for a complete accrual-ledger read, bound to the retained company and import hash.
/// Gross controls preserve offsetting activity even when the ending balance is unchanged.
/// </summary>
public sealed record AccountingSystemJournalCoverageDto(
    string Source, DateOnly Start, DateOnly End, string Currency,
    int JournalCount, int LineCount, decimal TotalDebits, decimal TotalCredits)
{
    public static AccountingSystemJournalCoverageDto FromRead(string source, DateOnly start, DateOnly end,
        string currency, IReadOnlyList<AccountingSystemJournalEntryDto> journals)
        => new(source, start, end, currency, journals.Count, journals.Sum(j => j.Lines.Count),
            journals.Sum(j => j.Lines.Sum(l => l.Debit)), journals.Sum(j => j.Lines.Sum(l => l.Credit)));
}
