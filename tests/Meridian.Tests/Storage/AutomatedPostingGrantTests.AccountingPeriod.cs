using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed partial class AutomatedPostingGrantTests
{
    // 19:30 New York on 31 December, already 1 January in UTC.
    private static readonly DateTimeOffset YearEndEveningFill = new(2027, 1, 1, 0, 30, 0, TimeSpan.Zero);
    // The last Saturday of January; the next session is Monday 1 February.
    private static readonly DateTimeOffset MonthEndWeekendFill = new(2027, 1, 30, 15, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("execution.trade-fill")]
    [InlineData("execution.trade-commission")]
    [InlineData("execution.trade-fee")]
    public void AutomaticFill_BelongsToThePeriodOfItsTradeDate(string source)
    {
        var evening = FillWrite(YearEndEveningFill, new(2026, 12, 31), source);
        Post(evening, December2026).Should().NotThrow("the New York session was still 31 December");
        Post(evening, January2027).Should().Throw<LedgerValidationException>().WithMessage("*2026-12-31*outside*");

        var weekend = FillWrite(MonthEndWeekendFill, new(2027, 2, 1), source);
        Post(weekend, February2027).Should().NotThrow("a weekend fill belongs to the next session");
        Post(weekend, January2027).Should().Throw<LedgerValidationException>().WithMessage("*2027-02-01*outside*");
    }

    [Fact]
    public void OtherJournals_StillBelongToThePeriodOfTheirUtcDay()
    {
        // An operator's journal carrying the same dates as the evening fill keeps the UTC rule.
        var manual = WithCommand(FillWrite(YearEndEveningFill, new(2026, 12, 31)),
            command => command with { ActionOrigin = OperationsActionOriginDto.HumanOperator, AutomationGrant = null });
        Post(manual, December2026).Should().Throw<LedgerValidationException>().WithMessage("*posting date '2027-01-01'*outside*");

        var otherSource = WithCommand(FillWrite(YearEndEveningFill, new(2026, 12, 31)),
            command => command with { SourceEventType = "synthetic.other" });
        Post(otherSource, December2026).Should().Throw<LedgerValidationException>().WithMessage("*posting date '2027-01-01'*outside*");
    }

    [Theory]
    [InlineData(2026, 12, 30)]
    [InlineData(2027, 1, 9)]
    public void AutomaticFill_CannotNameADateItsFillCouldNotHave(int year, int month, int day)
        => Post(FillWrite(YearEndEveningFill, new(year, month, day)), month == 12 ? December2026 : January2027)
            .Should().Throw<LedgerValidationException>().WithMessage("*not a possible exchange trade date*");

    [Fact]
    public void AutomaticFill_RefusesATradeDateThatDiffersFromItsCommand()
    {
        var write = WithCommand(FillWrite(YearEndEveningFill, new(2026, 12, 31)),
            command => command with { EffectiveDate = new(2027, 1, 1) });
        Post(write, December2026).Should().Throw<LedgerValidationException>().WithMessage("*differs from its posting command date*");
    }

    private static LedgerAccountingPeriod December2026 => Month(2026, 12);
    private static LedgerAccountingPeriod January2027 => Month(2027, 1);
    private static LedgerAccountingPeriod February2027 => Month(2027, 2);

    private static Action Post(LedgerJournalEntryWrite write, LedgerAccountingPeriod period)
        => () => LedgerPeriodPostingGuard.Validate(write, period);

    private static LedgerAccountingPeriod Month(int year, int month) => new(Guid.NewGuid(), Guid.NewGuid(), year, month,
        $"{year}-{month:00}", new(year, month, 1), new(year, month, DateTime.DaysInMonth(year, month)), "Open", Timestamp, null, 1);

    private static LedgerJournalEntryWrite FillWrite(DateTimeOffset at, DateOnly tradeDate, string source = "execution.trade-fill")
    {
        // Cash-only lines keep the unit case on dates; the workflow test posts real securities lines.
        var write = BuildWrite();
        var id = write.Entry.JournalEntryId;
        var lines = new[]
        {
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CommissionExpenseFor(AccountId), 100m, 0m, write.Entry.Description),
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CashAccount(AccountId), 0m, 100m, write.Entry.Description)
        };
        return write with
        {
            Entry = new JournalEntry(id, at, write.Entry.Description, lines,
                write.Entry.Metadata with { ActivityType = source, Symbol = null, EffectiveDate = tradeDate }),
            PostingCommand = write.PostingCommand! with { SourceEventType = source, EffectiveDate = tradeDate, PostingDate = at }
        };
    }
}
