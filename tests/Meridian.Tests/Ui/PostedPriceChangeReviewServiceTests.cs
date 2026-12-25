using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The "prices changed after posting" review: exactly the changed prices, what each posted, and when an
/// accepted change comes back. Failure modes under guard: an unreadable source reading as "nothing
/// changed", an unknown period reading as open, and an old acceptance hiding a newer revision.
/// </summary>
public sealed class PostedPriceChangeReviewServiceTests : TempDirectoryTestBase
{
    private const string Fund = "fund-alpha";
    private static readonly Guid BookId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly DateOnly Day = new(2026, 7, 15);
    private static readonly DateTimeOffset Now = new(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly PostedPriceReviewScope Scope = new("tenant-1", "company-1");

    private readonly IManualJournalEntryDraftStore _drafts = Substitute.For<IManualJournalEntryDraftStore>();
    private readonly IMarkPriceSource _prices = Substitute.For<IMarkPriceSource>();
    private readonly ILedgerJournalStore _ledger = Substitute.For<ILedgerJournalStore>();

    public PostedPriceChangeReviewServiceTests()
    {
        _ledger.GetLedgerBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(
            BookId, Fund, Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Alpha primary", "USD", Now, Now));
        PeriodIs("Open");
    }

    [Fact]
    public async Task Read_ListsExactlyTheChangedPrices_LargestFirstWithinEachCurrency_AndSavesNothing()
    {
        Posted(Journal("AAPL", 100m, 250m), Journal("MSFT", 50m, 900m), Journal("SAP", 80m, 400m, "EUR"), Journal("NVDA", 70m, 5_000m));
        PriceIs("AAPL", 101m);
        PriceIs("MSFT", 49m);
        PriceIs("SAP", 81m);
        PriceIs("NVDA", 70m);

        var report = await ReadAsync();

        report.IsComplete.Should().BeTrue(string.Join(" ", report.Problems));
        report.Changes.Select(static change => (change.Symbol, change.Currency, change.PostedAmount)).Should().Equal(
            ("SAP", "EUR", 400m), ("MSFT", "USD", 900m), ("AAPL", "USD", 250m));
        report.UnchangedCount.Should().Be(1, "NVDA did not change, so it is counted and not listed");
        report.BookName.Should().Be("Alpha primary");
        report.Changes[1].Should().BeEquivalentTo(new
        {
            PostedPrice = 50m,
            NewPrice = 49m,
            ValuationDate = Day,
            NewSource = "alpaca",
            SourcesDiffer = false,
            PeriodState = PostedPricePeriodState.Open,
            PeriodLabel = "July 2026",
            Review = (PostedPriceReview?)null
        });
        await _drafts.DidNotReceiveWithAnyArgs().SaveAsync(default!, default);
        await _drafts.DidNotReceiveWithAnyArgs().SaveBatchAsync(default!, default);
    }

    [Fact]
    public async Task Read_NewPriceFromAnotherProvider_SaysTheSourcesDiffer()
    {
        Posted(Journal("AAPL", 100m, 250m));
        PriceIs("AAPL", 101m, provider: "polygon");

        (await ReadAsync()).Changes.Single().Should().BeEquivalentTo(new { PostedSource = "alpaca", NewSource = "polygon", SourcesDiffer = true });
    }

    [Theory]
    [InlineData("SoftClosed", PostedPricePeriodState.SoftClosed)]
    [InlineData("HardClosed", PostedPricePeriodState.HardClosed)]
    public async Task Read_ClosedPeriod_IsReportedAsClosed(string status, PostedPricePeriodState expected)
    {
        Posted(Journal("AAPL", 100m, 250m));
        PriceIs("AAPL", 101m);
        PeriodIs(status);

        var report = await ReadAsync();

        report.IsComplete.Should().BeTrue();
        report.Changes.Single().PeriodState.Should().Be(expected);
    }

    [Fact]
    public async Task Read_JournalLockedByTheClose_IsNotReportedAsOpenOrAsAClosedPeriod()
    {
        Posted(Journal("AAPL", 100m, 250m) with { Status = ManualJournalEntryStatusDto.CloseLocked });
        PriceIs("AAPL", 101m);

        (await ReadAsync()).Changes.Single().PeriodState.Should().Be(PostedPricePeriodState.JournalLocked);
    }

    [Fact]
    public async Task Read_OverlappingPeriods_UsesThePeriodTheJournalNames()
    {
        var july = Period("July 2026", new(2026, 7, 1), new(2026, 7, 31), "Open");
        var quarter = Period("Q3 2026", new(2026, 7, 1), new(2026, 9, 30), "SoftClosed");
        PeriodsAre(july, quarter);
        Posted(Journal("AAPL", 100m, 250m) with { PeriodId = july.PeriodId.ToString("D") });
        PriceIs("AAPL", 101m);

        var report = await ReadAsync();

        report.IsComplete.Should().BeTrue(string.Join(" ", report.Problems));
        report.Changes.Single().Should().BeEquivalentTo(new { PeriodState = PostedPricePeriodState.Open, PeriodLabel = "July 2026" });

        // Without a usable period id, two covering periods are ambiguous; an id outside the book is never guessed.
        foreach (var periodId in new[] { "2026-07", Guid.NewGuid().ToString("D") })
        {
            Posted(Journal("AAPL", 100m, 250m) with { PeriodId = periodId });
            var unknown = await ReadAsync();
            unknown.IsComplete.Should().BeFalse();
            unknown.Changes.Single().PeriodState.Should().Be(PostedPricePeriodState.Unknown);
        }

        // The ledger refuses postings on dates another hard-closed period covers, so this is not open.
        PeriodsAre(july, quarter with { Status = "HardClosed" });
        Posted(Journal("AAPL", 100m, 250m) with { PeriodId = july.PeriodId.ToString("D") });
        (await ReadAsync()).Changes.Single().PeriodState.Should().Be(PostedPricePeriodState.DateLocked);
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Draft, PostedPriceCorrectionState.InProgress)]
    [InlineData(ManualJournalEntryStatusDto.Approved, PostedPriceCorrectionState.InProgress)]
    [InlineData(ManualJournalEntryStatusDto.Posted, PostedPriceCorrectionState.Posted)]
    [InlineData(ManualJournalEntryStatusDto.CloseLocked, PostedPriceCorrectionState.Posted)]
    [InlineData(ManualJournalEntryStatusDto.Rejected, null)]
    public async Task Read_PriorPeriodAdjustmentOfTheJournal_IsNamed_OnlyWhileItStands(
        ManualJournalEntryStatusDto status, PostedPriceCorrectionState? expected)
    {
        PeriodIs("HardClosed");
        var corrected = Journal("AAPL", 100m, 250m);
        var other = Journal("MSFT", 50m, 900m);
        var adjustment = Adjustment(corrected, status);
        Posted(corrected, other, adjustment);
        PriceIs("AAPL", 101m);
        PriceIs("MSFT", 51m);

        var report = await ReadAsync();

        report.Changes.Should().HaveCount(2, "a corrected price stays listed");
        report.Changes.Single(static change => change.Symbol == "MSFT").Correction.Should().BeNull();
        report.Changes.Single(static change => change.Symbol == "AAPL").Correction.Should().Be(
            expected is { } state ? new PostedPriceCorrection(adjustment.JournalEntryId, state, false, "2026-08") : null);
    }

    [Fact]
    public async Task Read_ReversalOfAnAdjustment_IsNotACorrection_AndAPeriodEndReversalIsMarkedAsRoutine()
    {
        PeriodIs("HardClosed");
        var journal = Journal("AAPL", 100m, 250m);
        var undone = Adjustment(journal, ManualJournalEntryStatusDto.Reversed);
        var undoing = Adjustment(journal, ManualJournalEntryStatusDto.Posted);
        undoing = undoing with { PriorPeriodAdjustmentSource = undoing.PriorPeriodAdjustmentSource! with { Correction = new(undone.JournalEntryId, true, "Wrong") }, ReversalOfJournalEntryId = undone.JournalEntryId };
        PriceIs("AAPL", 101m);

        Posted(journal, undone, undoing);
        (await ReadAsync()).Changes.Single().Correction.Should().BeNull();

        Posted(journal, Adjustment(journal, ManualJournalEntryStatusDto.Posted, periodEndReversal: true));
        var routine = (await ReadAsync()).Changes.Single();
        routine.Correction!.IsPeriodEndReversal.Should().BeTrue();
        (await AcceptAsync(routine)).ChangeKey.Should().Be(routine.ChangeKey);
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Draft)]
    [InlineData(ManualJournalEntryStatusDto.Approved)]
    [InlineData(ManualJournalEntryStatusDto.Rejected)]
    public async Task Read_AdjustmentWhoseReversalHasNotPosted_StillStands(ManualJournalEntryStatusDto reversal)
    {
        // Starting a reversal marks the adjustment Reversed at once, and a rejected reversal leaves it so.
        PeriodIs("HardClosed");
        var journal = Journal("AAPL", 100m, 250m);
        var adjustment = Adjustment(journal, ManualJournalEntryStatusDto.Reversed);
        var undoing = Adjustment(journal, reversal);
        undoing = undoing with { PriorPeriodAdjustmentSource = undoing.PriorPeriodAdjustmentSource! with { Correction = new(adjustment.JournalEntryId, true, "Wrong") }, ReversalOfJournalEntryId = adjustment.JournalEntryId };
        Posted(journal, adjustment, undoing);
        PriceIs("AAPL", 101m);

        var change = (await ReadAsync()).Changes.Single();

        change.Correction.Should().Be(new PostedPriceCorrection(adjustment.JournalEntryId, PostedPriceCorrectionState.Posted, false, "2026-08", IsBeingUndone: true));
        await FluentActions.Invoking(() => AcceptAsync(change)).Should().ThrowAsync<ArgumentException>().WithMessage("*already corrected*");
    }

    [Fact]
    public async Task Read_AdjustmentWhoseReversalWasItselfReversed_IsBackInForce()
    {
        PeriodIs("HardClosed");
        var journal = Journal("AAPL", 100m, 250m);
        var adjustment = Adjustment(journal, ManualJournalEntryStatusDto.Reversed);
        var undoing = Undo(adjustment, ManualJournalEntryStatusDto.Reversed);
        PriceIs("AAPL", 101m);

        Posted(journal, adjustment, undoing, Undo(undoing, ManualJournalEntryStatusDto.Posted));
        (await ReadAsync()).Changes.Single().Correction.Should().Be(
            new PostedPriceCorrection(adjustment.JournalEntryId, PostedPriceCorrectionState.Posted, false, "2026-08"));

        // Until the second reversal posts, the first one still cancels the adjustment.
        Posted(journal, adjustment, undoing, Undo(undoing, ManualJournalEntryStatusDto.Draft));
        (await ReadAsync()).Changes.Single().Correction.Should().BeNull();

        ManualJournalEntryDraftDto Undo(ManualJournalEntryDraftDto of, ManualJournalEntryStatusDto status)
        {
            var draft = Adjustment(journal, status);
            return draft with { PriorPeriodAdjustmentSource = draft.PriorPeriodAdjustmentSource! with { Correction = new(of.JournalEntryId, true, "Wrong") }, ReversalOfJournalEntryId = of.JournalEntryId };
        }
    }

    [Fact]
    public async Task Accept_AfterThePriceWasCorrected_IsRefused()
    {
        PeriodIs("HardClosed");
        var journal = Journal("AAPL", 100m, 250m);
        Posted(journal, Adjustment(journal, ManualJournalEntryStatusDto.Posted));
        PriceIs("AAPL", 101m);
        var change = (await ReadAsync()).Changes.Single();

        await FluentActions.Invoking(() => AcceptAsync(change)).Should().ThrowAsync<ArgumentException>().WithMessage("*already corrected*");
        (await Store().GetAsync(Scope, change.ChangeKey)).Should().BeNull();
    }

    [Fact]
    public async Task Read_PeriodsThatCannotBeRead_AreUnknownAndIncomplete_NeverOpen()
    {
        Posted(Journal("AAPL", 100m, 250m));
        PriceIs("AAPL", 101m);
        _ledger.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("ledger is down"));

        var failed = await ReadAsync();
        var missing = await ReadAsync(Service(ledger: null));

        foreach (var report in new[] { failed, missing })
        {
            report.IsComplete.Should().BeFalse();
            report.Problems.Should().Contain(problem => problem.Contains("period states are unknown"));
            report.Changes.Single().PeriodState.Should().Be(PostedPricePeriodState.Unknown);
        }
        failed.Problems.Should().NotContain(problem => problem.Contains("ledger is down"), "internal messages are logged, not shown");
    }

    [Fact]
    public async Task Read_SourceWithNoPrice_OrUnreadableEvidence_IsIncomplete_NotAnEmptySuccess()
    {
        Posted(Journal("AAPL", 100m, 250m), Journal("MSFT", 50m, 900m) with { ValuationMarkEvidenceJson = "{not-json" });

        var report = await ReadAsync();

        report.IsComplete.Should().BeFalse();
        report.Problems.Should().Contain(problem => problem.Contains("no price for 1 posted price"));
        report.Problems.Should().Contain(problem => problem.Contains("cannot be read"));
        report.Changes.Single().Should().BeEquivalentTo(new { Kind = ValuationMarkCorrectionKind.MarkUnavailable, NewPrice = (decimal?)null });
        await FluentActions.Invoking(() => AcceptAsync(report.Changes.Single())).Should().ThrowAsync<ArgumentException>("there is no new price to accept");
    }

    [Fact]
    public async Task Read_AmountThatIsNotThisPricesAlone_IsUnknown_NotZero()
    {
        var unbalanced = Journal("AAPL", 100m, 250m);
        unbalanced = unbalanced with { Lines = [unbalanced.Lines[0]] };
        var mixed = Journal("MSFT", 50m, 900m);
        mixed = mixed with { Lines = [mixed.Lines[0], mixed.Lines[1] with { Currency = "EUR" }] };
        Posted(unbalanced, mixed);
        PriceIs("AAPL", 101m);
        PriceIs("MSFT", 51m);

        (await ReadAsync()).Changes.Should().HaveCount(2).And.OnlyContain(change => change.PostedAmount == null);
    }

    [Fact]
    public async Task Accept_IsKeptForThoseExactValues_AndAFurtherRevisionReopensIt()
    {
        Posted(Journal("AAPL", 100m, 250m));
        PriceIs("AAPL", 101m);
        var change = (await ReadAsync()).Changes.Single();

        var review = await AcceptAsync(change, "  Late print, below tolerance  ");

        review.Should().BeEquivalentTo(new { Reason = "Late print, below tolerance", ReviewedBy = "controller", ReviewedAtUtc = Now, PostedPrice = 100m, NewPrice = 101m });
        (await ReadAsync()).Changes.Single().Review.Should().Be(review, "a new service reads the retained file");
        (await AcceptAsync(change, "Second opinion")).Should().Be(review, "the first review stands");

        PriceIs("AAPL", 102m);
        var revised = (await ReadAsync()).Changes.Single();
        revised.Review.Should().BeNull("102 was never reviewed");
        revised.ChangeKey.Should().NotBe(change.ChangeKey);
        await FluentActions.Invoking(() => AcceptAsync(change)).Should().ThrowAsync<PostedPriceChangeStaleException>("the reviewer saw 101, not 102");
        await _drafts.DidNotReceiveWithAnyArgs().SaveAsync(default!, default);
    }

    [Fact]
    public async Task Accept_SamePriceFromARevisedSourceRecord_AlsoReopens()
    {
        Posted(Journal("AAPL", 100m, 250m));
        PriceIs("AAPL", 101m, record: "b");
        await AcceptAsync((await ReadAsync()).Changes.Single());

        PriceIs("AAPL", 101m, record: "c");

        (await ReadAsync()).Changes.Single().Review.Should().BeNull();
    }

    [Fact]
    public async Task Accept_NeedsAReason_AndAnotherTenantOrCompanyNeverSeesIt()
    {
        var journal = Journal("AAPL", 100m, 250m);
        Posted(journal);
        PriceIs("AAPL", 101m);
        var change = (await ReadAsync()).Changes.Single();
        await FluentActions.Invoking(() => AcceptAsync(change, "  ")).Should().ThrowAsync<ArgumentException>();
        await AcceptAsync(change);

        // The reads ask the journal store for exactly the caller's scope, and another scope with an
        // identical change key still has no review.
        var other = new PostedPriceReviewScope("tenant-2", "company-1");
        (await ReadAsync(scope: other)).PostedPriceCount.Should().Be(0);
        foreach (var scope in new[] { other, new PostedPriceReviewScope("tenant-1", "company-2") })
            (await Store().GetAsync(scope, change.ChangeKey)).Should().BeNull();
    }

    [Fact]
    public async Task Read_DamagedReview_IsIncomplete_AndDoesNotCountAsAccepted()
    {
        Posted(Journal("AAPL", 100m, 250m));
        PriceIs("AAPL", 101m);
        await AcceptAsync((await ReadAsync()).Changes.Single());
        var file = Directory.EnumerateFiles(TestDataRoot, "*.json", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        await File.WriteAllTextAsync(file, "{");

        var report = await ReadAsync();

        report.IsComplete.Should().BeFalse();
        report.Problems.Should().Contain(problem => problem.Contains("reviews could not be read"));
        report.Changes.Single().Review.Should().BeNull();
        await FluentActions.Invoking(() => AcceptAsync(report.Changes.Single())).Should().ThrowAsync<ArgumentException>().WithMessage("*file is damaged*");
        (await File.ReadAllTextAsync(file)).Should().Be("{", "a damaged decision is kept for repair, not overwritten");
    }

    private Task<PostedPriceChangeReport> ReadAsync(PostedPriceChangeReviewService? service = null, PostedPriceReviewScope? scope = null)
        => (service ?? Service(_ledger)).ReadAsync(scope ?? Scope, Fund, BookId, new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31));

    private Task<PostedPriceReview> AcceptAsync(PostedPriceChange change, string reason = "Reviewed")
        => Service(_ledger).AcceptAsync(Scope, new AcceptPostedPriceChangeRequest(Fund, BookId, change.ValuationDate, change.ChangeKey, reason), "controller");

    private FilePostedPriceReviewStore Store() => new(TestDataRoot);

    private PostedPriceChangeReviewService Service(ILedgerJournalStore? ledger)
    {
        var time = Substitute.For<TimeProvider>();
        time.GetUtcNow().Returns(Now);
        return new PostedPriceChangeReviewService(new ValuationMarkCorrectionService(_drafts, _prices, time), Store(), ledger,
            NullLogger<PostedPriceChangeReviewService>.Instance, time);
    }

    private void Posted(params ManualJournalEntryDraftDto[] journals)
    {
        _drafts.ListAsync(default!, default, default, default, default).ReturnsForAnyArgs([]);
        _drafts.ListAsync(Fund, BookId, Arg.Any<CancellationToken>(), "tenant-1", "company-1").Returns(journals);
    }

    private void PriceIs(string symbol, decimal price, string provider = "alpaca", string record = "b")
        => _prices.GetMarkPriceAsync(symbol, Day, Arg.Any<CancellationToken>())
            .Returns(new MarkPriceQuote(price, provider, Reference(symbol, price, provider, price == 70m ? "a" : record), FairValueLevel.Level1, Day));

    private void PeriodIs(string status) => PeriodsAre(Period("July 2026", new(2026, 7, 1), new(2026, 7, 31), status));

    private void PeriodsAre(params LedgerAccountingPeriod[] periods)
        => _ledger.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>()).Returns(periods);

    private static LedgerAccountingPeriod Period(string label, DateOnly start, DateOnly end, string status)
        => new(Guid.NewGuid(), BookId, 2026, 7, label, start, end, status, Now, null, 1);

    /// <summary>The inverse journal the prior-period path prepares: no mark evidence, only its source.</summary>
    private static ManualJournalEntryDraftDto Adjustment(
        ManualJournalEntryDraftDto source, ManualJournalEntryStatusDto status, bool periodEndReversal = false)
        => source with
        {
            JournalEntryId = Guid.NewGuid(),
            Status = status,
            AccountingDate = new(2026, 8, 3),
            PeriodId = "2026-08",
            ValuationMarkEvidenceJson = null,
            ReversalOfJournalEntryId = source.JournalEntryId,
            PriorPeriodAdjustmentSource = new PriorPeriodAdjustmentSourceDto(
                source.JournalEntryId, Guid.NewGuid(), Day, Guid.NewGuid(), new(2026, 8, 3), "intent-1", "Price corrected", periodEndReversal)
        };

    private static string Reference(string symbol, decimal price, string provider = "alpaca", string record = "a")
        => $"meridian://accounting-close/v1?provider={provider}&feed=sip&symbol={symbol}&session=2026-07-15&basis=raw&close={price}&sha256={record}";

    private static ManualJournalEntryDraftDto Journal(string symbol, decimal price, decimal amount, string currency = "USD")
        => new(
            Guid.NewGuid(), ManualJournalEntryStatusDto.Posted, Fund, BookId, AccountingBasisKindDto.Primary, Day, "2026-07", null, null, currency,
            $"Fair value mark for {symbol}", "automated-journal", Now.AddDays(-5), Now.AddDays(-5), 3,
            [
                new ManualJournalEntryLineDto("1", AccountingTemplateLineSideDto.Debit, amount, currency, "Securities"),
                new ManualJournalEntryLineDto("2", AccountingTemplateLineSideDto.Credit, amount, currency, "Unrealized gain")
            ],
            [], [], PostedAtUtc: Now.AddDays(-5),
            ValuationMarkEvidenceJson: JsonSerializer.Serialize(new[]
            {
                new ValuationMarkEvidence(Fund, symbol, null, "acct-1", Day, Day, price, DailyPortfolioPriceConfidence.High, 3,
                    DailyPortfolioPriceConfidence.Medium, "mark-freshness-v1", Reference(symbol, price))
            }));
}
