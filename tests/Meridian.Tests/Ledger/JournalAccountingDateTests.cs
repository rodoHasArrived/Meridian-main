using FluentAssertions;
using Meridian.Ledger;

namespace Meridian.Tests.Ledger;

public sealed class JournalAccountingDateTests
{
    private static readonly DateTimeOffset YearEndEveningFill = new(2027, 1, 1, 0, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MonthEndWeekendFill = new(2027, 1, 30, 15, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("execution.trade-fill")]
    [InlineData("execution.trade-commission")]
    [InlineData("execution.trade-fee")]
    public void AutomaticFill_BelongsToItsTradeDate(string type)
    {
        JournalAccountingDate.For(Entry(YearEndEveningFill, new(2026, 12, 31), type)).Should().Be(new DateOnly(2026, 12, 31));
        JournalAccountingDate.For(Entry(MonthEndWeekendFill, new(2027, 2, 1), type)).Should().Be(new DateOnly(2027, 2, 1));
    }

    [Theory]
    [InlineData("execution.trade-fill", null)]
    [InlineData("execution.trade-fill", "HumanOperator")]
    [InlineData("synthetic.other", "AuthorizedSystem")]
    [InlineData(null, "AuthorizedSystem")]
    public void EveryOtherJournal_BelongsToItsUtcDay(string? type, string? origin)
        => JournalAccountingDate.For(Entry(YearEndEveningFill, new(2026, 12, 31), type, origin)).Should().Be(new DateOnly(2027, 1, 1));

    // The store refuses these dates when a fill is posted, so a journal carrying one was not placed by it.
    [Theory]
    [InlineData(2026, 12, 30)]
    [InlineData(2027, 1, 9)]
    public void DateAFillCouldNotHave_IsIgnored(int year, int month, int day)
        => JournalAccountingDate.For(Entry(YearEndEveningFill, new(year, month, day))).Should().Be(new DateOnly(2027, 1, 1));

    [Fact]
    public void ReversalOfAFill_BelongsToTheDayItWasPosted()
    {
        var reversal = LedgerJournalReversal.Reverse(Entry(YearEndEveningFill, new(2026, 12, 31)), Guid.NewGuid(),
            YearEndEveningFill.AddHours(1), "synthetic correction");

        reversal.Metadata.EffectiveDate.Should().Be(new DateOnly(2026, 12, 31), "it copies the fill's own metadata");
        JournalAccountingDate.For(reversal).Should().Be(new DateOnly(2027, 1, 1));
    }

    [Fact]
    public void Placement_MovesOnlyTheTimeOfAFillThatBelongsToAnotherDay()
    {
        var evening = Entry(YearEndEveningFill, new(2026, 12, 31));
        var placed = JournalAccountingDate.PlaceOnAccountingDate(evening);
        placed.Timestamp.Should().Be(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(-1));
        placed.Lines.Should().OnlyContain(line => line.Timestamp == placed.Timestamp);
        placed.Should().BeEquivalentTo(evening, options => options.Excluding(entry => entry.Timestamp).For(entry => entry.Lines)
            .Exclude(line => line.Timestamp));
        evening.Timestamp.Should().Be(YearEndEveningFill);

        // Statements without a control definition count the instant a period starts as opening.
        JournalAccountingDate.PlaceOnAccountingDate(Entry(MonthEndWeekendFill, new(2027, 2, 1))).Timestamp
            .Should().Be(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1));

        var sameDay = Entry(MonthEndWeekendFill, new(2027, 1, 30));
        JournalAccountingDate.PlaceOnAccountingDate(sameDay).Should().BeSameAs(sameDay);
    }

    private static JournalEntry Entry(DateTimeOffset at, DateOnly tradeDate, string? type = "execution.trade-fill",
        string? origin = "AuthorizedSystem")
    {
        var id = Guid.NewGuid();
        const string description = "Synthetic fill posting";
        var tags = new Dictionary<string, string>();
        if (type is not null)
            tags["sourceEventType"] = type;
        if (origin is not null)
            tags["automation.actionOrigin"] = origin;
        return new JournalEntry(id, at, description,
            [new LedgerEntry(Guid.NewGuid(), id, at, new("Assets:Investments", LedgerAccountType.Asset), 10m, 0m, description)
                { Memo = "synthetic memo" },
             new LedgerEntry(Guid.NewGuid(), id, at, new("Assets:Cash", LedgerAccountType.Asset), 0m, 10m, description)],
            new JournalEntryMetadata(EffectiveDate: tradeDate, Tags: tags));
    }
}
