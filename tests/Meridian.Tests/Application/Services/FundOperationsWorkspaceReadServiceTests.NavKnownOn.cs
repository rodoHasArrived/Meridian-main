using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed partial class FundOperationsWorkspaceReadServiceTests
{
    private static readonly DateOnly NavDate = new(2026, 11, 30);
    private static readonly DateOnly KnownOn = new(2026, 12, 5);
    private static readonly DateTimeOffset NavDay = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A Primary book, and a builder for a journal that adds <c>amount</c> of cash (negative reverses it).</summary>
    private static (LedgerBookRecord Book, Func<decimal, DateTimeOffset, DateTimeOffset, LedgerJournalEntryRecord> Record) KnownOnLedger(string fund, string currency = "USD")
    {
        var book = new LedgerBookRecord(Guid.NewGuid(), fund, Guid.NewGuid(), FundStructureNodeKindDto.Fund,
            "Primary operations ledger", currency, NavDay.AddYears(-1), NavDay);
        var sequence = 0L;
        return (book, (amount, accountingAt, recordedAt) => BuildDurableRecord(
            book.LedgerBookId, Guid.NewGuid(), accountingAt, ++sequence, $"journal {sequence}",
            (new LedgerAccount("Assets:Cash", LedgerAccountType.Asset), Math.Max(amount, 0m), Math.Max(-amount, 0m)),
            (new LedgerAccount("Equity:Capital", LedgerAccountType.Equity), Math.Max(-amount, 0m), Math.Max(amount, 0m)))
            with
        { CreatedAt = recordedAt });
    }

    private static Task<FundNavKnownOnDto> KnownOnAsync(ILedgerJournalStore? store, DateOnly? navDate = null, DateOnly? knownOn = null, bool includeJournals = true, string? currency = null) =>
        CreateNavComparisonService(new StrategyRunStore(), store)
            .GetNavKnownOnAsync("durable-fund", navDate ?? NavDate, knownOn ?? KnownOn, currency, includeJournals);

    [Fact]
    public async Task GetNavKnownOnAsync_DifferenceIsExactlyTheJournalsRecordedLater()
    {
        var (book, record) = KnownOnLedger("durable-fund");
        var store = new ReadOnlyFundLedgerJournalStore(book,
            [
                record(1_000m, NavDay, NavDay),
                record(50m, NavDay, new DateTimeOffset(2026, 12, 5, 23, 59, 59, TimeSpan.Zero)),
                record(7.25m, NavDay, new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)),
                record(-3m, NavDay, Later),
                // Recorded later but dated after the NAV date: no part of this NAV.
                record(500m, NavDay.AddDays(1), Later)
            ], stampsRecordingTime: true, provesCommitVisibility: true);

        var result = await KnownOnAsync(store);

        result.Comparison.Status.Should().Be(PeriodComparisonStatus.Ready);
        result.Comparison.Basis.Should().Be("Posted ledger, configured Primary projection");
        var total = result.Comparison.Lines.Single(static line => line.IsTotal);
        (total.Current, total.Prior, total.Change).Should().Be((1_054.25m, 1_050m, 4.25m));
        result.Comparison.Current.End.Should().Be(NavDate);
        result.Comparison.Baseline!.End.Should().Be(NavDate);
        result.LateJournalCount.Should().Be(2);
        result.LateJournals.Select(static journal => (journal.Description, journal.TotalDebits)).Should().Equal(("journal 4", 3m), ("journal 3", 7.25m));
        result.LateJournals[0].RecordedAt.Should().Be(Later);
        result.LateJournalsWithheld.Should().BeFalse();
        result.Comparison.Notes.Should().Contain(static note => note.Contains("not the NAV that was reported or approved", StringComparison.Ordinal));
        store.QueryCount.Should().Be(1, "both sides must come from the same rows");
    }

    [Fact]
    public async Task GetNavKnownOnAsync_ALateJournalAndItsReversalAreListedAlthoughNavDidNotMove()
    {
        var (book, record) = KnownOnLedger("durable-fund");
        var store = new ReadOnlyFundLedgerJournalStore(book,
            [record(1_000m, NavDay, NavDay), record(80m, NavDay, Later), record(-80m, NavDay, Later.AddHours(1))], stampsRecordingTime: true, provesCommitVisibility: true);

        var result = await KnownOnAsync(store);

        result.Comparison.Lines.Single(static line => line.IsTotal).Change.Should().Be(0m);
        result.LateJournalCount.Should().Be(2);
        result.LateJournals.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetNavKnownOnAsync_KnownOnTodayGivesTwoIdenticalSides()
    {
        var (book, record) = KnownOnLedger("durable-fund");
        var store = new ReadOnlyFundLedgerJournalStore(book,
            [record(1_000m, NavDay, NavDay), record(80m, NavDay, DateTimeOffset.UtcNow)], stampsRecordingTime: true, provesCommitVisibility: true);

        var result = await KnownOnAsync(store, knownOn: DateOnly.FromDateTime(DateTime.UtcNow));

        result.Comparison.Lines.Should().NotBeEmpty().And.OnlyContain(static line => line.Change == 0m);
        result.LateJournalCount.Should().Be(0);
    }

    [Fact]
    public async Task GetNavKnownOnAsync_NothingRecordedByThenIsUnavailableNotZero()
    {
        var (book, record) = KnownOnLedger("durable-fund");

        var result = await KnownOnAsync(new ReadOnlyFundLedgerJournalStore(book, [record(1_000m, NavDay, Later)], stampsRecordingTime: true, provesCommitVisibility: true));

        result.Comparison.Status.Should().Be(PeriodComparisonStatus.Unavailable);
        result.Comparison.Reason.Should().Be("No journals dated on or before the NAV date had been recorded by Dec 5, 2026.");
        result.Comparison.Lines.Should().BeEmpty();
        result.LateJournalCount.Should().Be(1);
    }

    [Fact]
    public async Task GetNavKnownOnAsync_TransactionStartCannotProveVisibilityAtMidnight()
    {
        var (book, record) = KnownOnLedger("durable-fund");
        var started = new DateTimeOffset(2026, 12, 5, 23, 59, 59, TimeSpan.Zero);
        var store = new ReadOnlyFundLedgerJournalStore(book,
            [record(1_000m, NavDay, started)], stampsRecordingTime: true);

        var result = await KnownOnAsync(store);

        result.Comparison.Status.Should().Be(PeriodComparisonStatus.Unavailable);
        result.Comparison.Reason.Should().Contain("committed by the cutoff");
        result.Comparison.Lines.Should().BeEmpty();
        result.LateJournalCount.Should().BeNull();
        result.LateJournals.Should().BeEmpty();
        store.QueryCount.Should().Be(0);
    }

    [Fact]
    public async Task GetNavKnownOnAsync_NeedsAStoreThatStampsRecordingTimes()
    {
        var (book, record) = KnownOnLedger("durable-fund");

        var noLedger = await KnownOnAsync(null);
        var unstamped = await KnownOnAsync(new ReadOnlyFundLedgerJournalStore(book, [record(1_000m, NavDay, NavDay)]));
        var missingTime = await KnownOnAsync(new ReadOnlyFundLedgerJournalStore(book,
            [record(1_000m, NavDay, NavDay), record(5m, NavDay, default)], stampsRecordingTime: true, provesCommitVisibility: true));

        noLedger.Comparison.Reason.Should().Be("This needs the posted ledger. Strategy-run journals do not keep the time they were recorded.");
        noLedger.Comparison.Basis.Should().BeNull("no ledger was read");
        unstamped.Comparison.Reason.Should().Contain("does not keep a reliable time");
        missingTime.Comparison.Reason.Should().Contain("has no recording time");
        foreach (var result in new[] { noLedger, unstamped, missingTime })
        {
            result.Comparison.Status.Should().Be(PeriodComparisonStatus.Unavailable);
            result.Comparison.Lines.Should().BeEmpty();
            result.LateJournalCount.Should().BeNull("the count is unknown, not zero");
        }
    }

    [Fact]
    public async Task GetNavKnownOnAsync_RefusesFutureDatesAndNotesAKnownOnBeforeTheNavDate()
    {
        var (book, record) = KnownOnLedger("durable-fund");
        var store = new ReadOnlyFundLedgerJournalStore(book, [record(1_000m, NavDay.AddDays(-20), NavDay.AddDays(-20))], stampsRecordingTime: true, provesCommitVisibility: true);
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        (await KnownOnAsync(store, navDate: tomorrow)).Comparison.Status.Should().Be(PeriodComparisonStatus.Incompatible);
        (await KnownOnAsync(store, knownOn: tomorrow)).Comparison.Status.Should().Be(PeriodComparisonStatus.Incompatible);
        var early = await KnownOnAsync(store, knownOn: new DateOnly(2026, 11, 20));

        early.Comparison.Status.Should().Be(PeriodComparisonStatus.Ready);
        early.Comparison.Notes.Should().Contain("Nov 20, 2026 is before the NAV date, so later activity in the period had not happened yet.");
    }

    [Fact]
    public async Task GetNavKnownOnAsync_StatesTheBooksCurrencyAndRefusesAnother()
    {
        var (book, record) = KnownOnLedger("durable-fund", "eur");
        var store = new ReadOnlyFundLedgerJournalStore(book, [record(1_000m, NavDay, NavDay), record(50m, NavDay, Later)], stampsRecordingTime: true, provesCommitVisibility: true);

        var unstated = await KnownOnAsync(store);
        var confirmed = await KnownOnAsync(store, currency: " eur ");
        var other = await KnownOnAsync(store, currency: "USD");

        foreach (var result in new[] { unstated, confirmed })
        {
            result.Comparison.Status.Should().Be(PeriodComparisonStatus.Ready);
            result.Comparison.Currency.Should().Be("EUR");
            result.Comparison.Lines.Single(static line => line.IsTotal).Current.Should().Be(1_050m);
        }

        other.Comparison.Status.Should().Be(PeriodComparisonStatus.Unavailable);
        other.Comparison.Reason.Should().Be("The ledger is kept in EUR, not the requested currency. Figures are not converted.");
        other.Comparison.Lines.Should().BeEmpty();
        other.LateJournalCount.Should().BeNull();
    }

    [Theory]
    [InlineData("EUR", "USD", "(EUR, USD)")]
    [InlineData("USD", " ", "does not state its currency")]
    [InlineData(" ", " ", "does not state its currency")]
    public async Task GetNavKnownOnAsync_DoesNotAddBooksWithoutOneSharedCurrency(string first, string second, string reason)
    {
        var (book, record) = KnownOnLedger("durable-fund", first);
        var (secondBook, secondRecord) = KnownOnLedger("durable-fund", second);

        var result = await KnownOnAsync(new ReadOnlyFundLedgerJournalStore(book,
            [record(1_000m, NavDay, NavDay), secondRecord(200m, NavDay, NavDay)], stampsRecordingTime: true, secondBook, provesCommitVisibility: true));

        result.Comparison.Status.Should().Be(PeriodComparisonStatus.Unavailable);
        result.Comparison.Reason.Should().Contain(reason);
        result.Comparison.Currency.Should().BeNull();
        result.Comparison.Lines.Should().BeEmpty();
        result.LateJournalCount.Should().BeNull();
    }

    [Fact]
    public async Task GetNavKnownOnAsync_AddsBooksThatShareACurrencyAndIgnoresABookWithoutJournals()
    {
        var (book, record) = KnownOnLedger("durable-fund", "EUR");
        var (sameCurrency, secondRecord) = KnownOnLedger("durable-fund", "EUR");
        var (empty, _) = KnownOnLedger("durable-fund", "USD");
        var first = record(1_000m, NavDay, NavDay);

        var shared = await KnownOnAsync(new ReadOnlyFundLedgerJournalStore(book, [first, secondRecord(200m, NavDay, NavDay)], stampsRecordingTime: true, sameCurrency, provesCommitVisibility: true));
        var withEmpty = await KnownOnAsync(new ReadOnlyFundLedgerJournalStore(book, [first], stampsRecordingTime: true, empty, provesCommitVisibility: true));

        (shared.Comparison.Currency, shared.Comparison.Lines.Single(static line => line.IsTotal).Current).Should().Be(("EUR", 1_200m));
        (withEmpty.Comparison.Currency, withEmpty.Comparison.Lines.Single(static line => line.IsTotal).Current).Should().Be(("EUR", 1_000m));
    }

    [Fact]
    public async Task GetNavKnownOnAsync_OneBookWithoutACurrencyLeavesItUnstated()
    {
        var (book, record) = KnownOnLedger("durable-fund", " ");
        var store = new ReadOnlyFundLedgerJournalStore(book, [record(1_000m, NavDay, NavDay)], stampsRecordingTime: true, provesCommitVisibility: true);

        var result = await KnownOnAsync(store);

        result.Comparison.Status.Should().Be(PeriodComparisonStatus.Ready);
        result.Comparison.Currency.Should().BeNull();
        (await KnownOnAsync(store, currency: "USD")).Comparison.Status.Should().Be(PeriodComparisonStatus.Unavailable);
    }

    [Fact]
    public async Task GetNavKnownOnAsync_MarksBothSidesPartialOnlyWhenTheNavDateIsToday()
    {
        var (book, record) = KnownOnLedger("durable-fund");
        var store = new ReadOnlyFundLedgerJournalStore(book, [record(1_000m, NavDay, NavDay)], stampsRecordingTime: true, provesCommitVisibility: true);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var unfinished = await KnownOnAsync(store, navDate: today, knownOn: today);
        var finished = await KnownOnAsync(store, knownOn: today);

        (unfinished.Comparison.Current.IsPartial, unfinished.Comparison.Baseline!.IsPartial).Should().Be((true, true));
        (finished.Comparison.Current.IsPartial, finished.Comparison.Baseline!.IsPartial).Should().Be((false, false));
    }

    [Fact]
    public async Task GetNavKnownOnAsync_CapsTheListAndWithholdsItWithoutLedgerAccess()
    {
        var (book, record) = KnownOnLedger("durable-fund");
        var records = Enumerable.Range(0, 101).Select(index => record(1m, NavDay, Later.AddMinutes(index))).Prepend(record(1_000m, NavDay, NavDay)).ToArray();
        var store = new ReadOnlyFundLedgerJournalStore(book, records, stampsRecordingTime: true, provesCommitVisibility: true);

        var full = await KnownOnAsync(store);
        var withheld = await KnownOnAsync(store, includeJournals: false);

        full.LateJournalCount.Should().Be(101);
        full.LateJournals.Should().HaveCount(100);
        full.LateJournals[0].RecordedAt.Should().Be(Later.AddMinutes(100), "the newest are kept");
        withheld.LateJournalCount.Should().Be(101);
        withheld.LateJournals.Should().BeEmpty();
        withheld.LateJournalsWithheld.Should().BeTrue();
        withheld.Comparison.Lines.Should().BeEquivalentTo(full.Comparison.Lines);
    }
}
