using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Ledger;

/// <summary>
/// The required-events close check asks about the period each posting belongs to, so an automatic fill is
/// checked in the period of its exchange trade date. Both books and their declarations are synthetic.
/// </summary>
public sealed class LedgerPeriodRequiredEventGateTests
{
    private const string Fund = "synthetic-gate-fund";
    private const string FillType = "execution.trade-fill";
    private static readonly Guid Entity = Guid.Parse("7d4f3c8e-0000-4000-8000-0000000000d1");
    private static readonly DateTimeOffset Recorded = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    // 19:30 New York on 31 December, already 1 January in UTC.
    private static readonly DateTimeOffset YearEndEveningFill = new(2027, 1, 1, 0, 30, 0, TimeSpan.Zero);
    // The last Saturday of January; the next session is Monday 1 February.
    private static readonly DateTimeOffset MonthEndWeekendFill = new(2027, 1, 30, 15, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(FillType)]
    [InlineData("execution.trade-commission")]
    [InlineData("execution.trade-fee")]
    public async Task YearEndEveningFill_BlocksDecemberAndNotJanuary(string type)
    {
        var books = new Books(type);
        books.Post(books.Paper, YearEndEveningFill, new(2026, 12, 31), type);

        await books.Close(2026, 12).Should().ThrowAsync<LedgerBookValidationException>()
            .WithMessage($"{LedgerPeriodRequiredEventGate.MissingCode}*{type}*on 2026-12-31*");
        await books.Close(2027, 1).Should().NotThrowAsync("the fill belongs to December");
    }

    [Fact]
    public async Task MonthEndWeekendFill_BlocksFebruaryAndNotJanuary()
    {
        var books = new Books(FillType);
        books.Post(books.Paper, MonthEndWeekendFill, new(2027, 2, 1), FillType);

        await books.Close(2027, 1).Should().NotThrowAsync("the fill belongs to the next session, in February");
        await books.Close(2027, 2).Should().ThrowAsync<LedgerBookValidationException>().WithMessage("*on 2027-02-01*");
    }

    [Fact]
    public async Task YearEndEveningFill_PostedInBothBooks_DoesNotBlockDecember()
    {
        var books = new Books(FillType);
        var fill = Guid.NewGuid();
        books.Post(books.Paper, YearEndEveningFill, new(2026, 12, 31), FillType, fill: fill);
        books.Post(books.Closing, YearEndEveningFill, new(2026, 12, 31), FillType, fill: fill);

        await books.Close(2026, 12).Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(null, FillType)]
    [InlineData("AuthorizedSystem", "synthetic.other")]
    public async Task EveryOtherJournal_StaysOnItsUtcDay(string? origin, string type)
    {
        var books = new Books(type);
        books.Post(books.Paper, YearEndEveningFill, new(2026, 12, 31), type, origin);

        await books.Close(2026, 12).Should().NotThrowAsync();
        await books.Close(2027, 1).Should().ThrowAsync<LedgerBookValidationException>().WithMessage("*on 2027-01-01*");
    }

    // A reversal copies the fill's tags and trade date but is posted on its own day, so a January
    // reversal does not cancel the December fill before December closes.
    [Fact]
    public async Task ReversalOfAFill_CountsFromTheDayItWasPosted()
    {
        var books = new Books(FillType);
        var original = books.Post(books.Paper, YearEndEveningFill, new(2026, 12, 31), FillType);
        books.Reverse(books.Paper, original, YearEndEveningFill.AddHours(1));

        await books.Close(2026, 12).Should().ThrowAsync<LedgerBookValidationException>().WithMessage("*on 2026-12-31*");
        await books.Close(2027, 1).Should().NotThrowAsync();
    }

    private sealed class Books
    {
        private readonly ILedgerJournalStore _store = Substitute.For<ILedgerJournalStore, ILedgerBookEventRecognitionStore,
            ILedgerBookIdentityHistory>();
        private readonly List<LedgerJournalEntryRecord> _records = [];
        private readonly List<LedgerAccountingPeriod> _periods = [];

        public Books(string requiredType)
        {
            _store.ListLedgerBooksAsync(Fund, Entity, Arg.Any<FundStructureNodeKindDto?>(), Arg.Any<CancellationToken>())
                .Returns([Paper, Closing]);
            foreach (var book in new[] { Paper, Closing })
            {
                _periods.AddRange([Month(book, 2026, 12), Month(book, 2027, 1), Month(book, 2027, 2)]);
                _store.ListPeriodsAsync(book.LedgerBookId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
                    .Returns(_periods.Where(period => period.LedgerBookId == book.LedgerBookId).ToArray());
                ((ILedgerBookIdentityHistory)_store).ListLedgerBookIdentityRevisionsAsync(book.LedgerBookId, Arg.Any<CancellationToken>())
                    .Returns([]);
                ((ILedgerBookEventRecognitionStore)_store).ListEventRecognitionDeclarationsAsync(book.LedgerBookId, Arg.Any<CancellationToken>())
                    .Returns([new(book.LedgerBookId, "synthetic-policy", "v1", [requiredType], "synthetic-controller",
                        "Synthetic declaration", Recorded)]);
            }

            // The ledger store filters journals by when they occurred, as here.
            _store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var query = call.Arg<LedgerJournalEntryQuery>();
                return _records.Where(record => record.AggregateId == query.LedgerBookId
                    && (query.OccurredTo is null || record.Entry.Timestamp <= query.OccurredTo)).ToArray();
            });
        }

        public LedgerBookRecord Paper { get; } = Book(AccountingBasisKindDto.Primary);
        public LedgerBookRecord Closing { get; } = Book(AccountingBasisKindDto.Gaap);

        public Func<Task> Close(int year, int month) => () => LedgerPeriodRequiredEventGate.EnsureRequiredEventsPostedAsync(
            _store, Closing, Period(Closing, new(year, month, 1)), CancellationToken.None);

        public LedgerJournalEntryRecord Post(LedgerBookRecord book, DateTimeOffset at, DateOnly tradeDate, string type,
            string? origin = "AuthorizedSystem", Guid? fill = null)
        {
            var id = Guid.NewGuid();
            const string description = "Synthetic fill posting";
            var tags = new Dictionary<string, string> { [LedgerEconomicEventCoverage.SourceEventTypeTag] = type };
            if (origin is not null)
                tags["automation.actionOrigin"] = origin;
            return Add(book, new JournalEntry(id, at, description,
                [new LedgerEntry(Guid.NewGuid(), id, at, new("Assets:Investments", LedgerAccountType.Asset), 10m, 0m, description),
                 new LedgerEntry(Guid.NewGuid(), id, at, new("Assets:Cash", LedgerAccountType.Asset), 0m, 10m, description)],
                new JournalEntryMetadata(FillId: fill ?? Guid.NewGuid(), EffectiveDate: tradeDate, Tags: tags)), tradeDate);
        }

        public void Reverse(LedgerBookRecord book, LedgerJournalEntryRecord original, DateTimeOffset at)
            => Add(book, LedgerJournalReversal.Reverse(original.Entry, Guid.NewGuid(), at, "synthetic correction"),
                DateOnly.FromDateTime(at.UtcDateTime), original.Entry.JournalEntryId);

        private LedgerJournalEntryRecord Add(LedgerBookRecord book, JournalEntry entry, DateOnly periodDate, Guid? corrects = null)
        {
            var record = new LedgerJournalEntryRecord(entry, book.LedgerBookId, Period(book, periodDate).PeriodId, Guid.NewGuid(), null,
                _records.Count + 1, entry.Timestamp, book.AccountingBasis, book.AccountingPolicyId, book.AccountingPolicyVersion,
                SourceEventId: Guid.NewGuid(), SourceJournalEntryId: corrects,
                PostingKind: corrects is null ? LedgerPostingKindDto.Originating : LedgerPostingKindDto.Adjustment);
            _records.Add(record);
            return record;
        }

        private LedgerAccountingPeriod Period(LedgerBookRecord book, DateOnly date) => _periods.Single(period =>
            period.LedgerBookId == book.LedgerBookId && period.StartDate <= date && date <= period.EndDate);

        private static LedgerBookRecord Book(AccountingBasisKindDto basis)
            => new(Guid.NewGuid(), Fund, Entity, FundStructureNodeKindDto.Entity, $"Synthetic {basis} book", "USD", Recorded, Recorded,
                AccountingBasis: basis, AccountingPolicyId: "synthetic-policy", AccountingPolicyVersion: "v1");

        private static LedgerAccountingPeriod Month(LedgerBookRecord book, int year, int month) => new(Guid.NewGuid(), book.LedgerBookId,
            year, month, $"{year}-{month:00}", new(year, month, 1), new(year, month, DateTime.DaysInMonth(year, month)), "Open",
            Recorded, null, 1);
    }
}
