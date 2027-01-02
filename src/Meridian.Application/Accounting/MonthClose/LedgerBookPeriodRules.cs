using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;

namespace Meridian.Application.Accounting.MonthClose;

/// <summary>What belongs to a month of a book. The lock and the page that lists what a month needs share these.</summary>
public static class LedgerBookPeriodRules
{
    /// <summary>True when the account belonged to the book's owner at any time in the period, active now or not.</summary>
    public static bool IsMember(LedgerBookDto book, LedgerPeriodDto period, AccountSummaryDto account)
        => BelongsToBook(book, account) && DateOnly.FromDateTime(account.EffectiveFrom.UtcDateTime) <= period.EndDate
            && (account.EffectiveTo is null || account.EffectiveTo.Value > new DateTimeOffset(period.StartDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

    public static bool BelongsToBook(LedgerBookDto book, AccountSummaryDto account)
        => book.FundStructureNodeId != Guid.Empty
            && (!Guid.TryParse(book.FundProfileId, out var fund) || fund != Guid.Empty && account.FundId == fund)
            && (book.FundStructureNodeKind switch
            {
                FundStructureNodeKindDto.Account => book.FundStructureNodeId == account.AccountId,
                FundStructureNodeKindDto.Entity => book.FundStructureNodeId == account.EntityId,
                FundStructureNodeKindDto.Fund => book.FundStructureNodeId == account.FundId,
                FundStructureNodeKindDto.Sleeve => book.FundStructureNodeId == account.SleeveId,
                FundStructureNodeKindDto.Vehicle => book.FundStructureNodeId == account.VehicleId,
                _ => false
            });

    public static bool IsPending(ManualJournalEntryDraftDto draft, LedgerPeriodDto period)
        => BelongsToPeriod(draft, period)
            && draft.Status is not (ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked
                or ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked or ManualJournalEntryStatusDto.Rejected);

    public static bool BelongsToPeriod(ManualJournalEntryDraftDto draft, LedgerPeriodDto period)
        => draft.LedgerBookId == period.LedgerBookId
            && (MatchesPeriod(draft.PeriodId, period) || draft.AccountingDate >= period.StartDate && draft.AccountingDate <= period.EndDate);

    public static bool Balanced(LedgerPeriodSummaryDto summary)
        => summary.TotalDebits == summary.TotalCredits
            && summary.TrialBalance.Sum(line => line.DebitTotal) == summary.TotalDebits
            && summary.TrialBalance.Sum(line => line.CreditTotal) == summary.TotalCredits;

    public static bool MatchesPeriod(string? key, LedgerPeriodDto period)
        => Guid.TryParse(key, out var id) ? id == period.PeriodId : string.Equals(period.Label, key, StringComparison.OrdinalIgnoreCase);
}
