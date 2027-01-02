using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Domain.Events;
using Meridian.Platform.Scheduling;
using Meridian.Storage.Backfill;
using Xunit;

namespace Meridian.Backtesting.Tests;

public sealed class BacktestInputQualityEvidenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-input-quality-" + Guid.NewGuid().ToString("N"));
    private static readonly DateOnly Date = new(2024, 7, 3);

    [Fact]
    public async Task SingleBarsAroundDuplicates_PreserveOrderIdentityAndReceiptChecks()
    {
        var first = Bar("SPY", Date, 100.01m);
        var repeated = Bar("SPY", Date.AddDays(1), 101.02m);
        var missing = Bar("SPY", Date.AddDays(2), 102.03m) with { BackfillRevisionId = new string('a', 64) };
        var last = Bar("SPY", Date.AddDays(3), 103.04m);

        var rows = await Read(NewEvidence(), [first, repeated, repeated, missing, last]);

        rows.Should().HaveCount(4);
        rows[0].Should().BeSameAs(first);
        rows[1].Should().BeSameAs(repeated);
        rows[2].Should().Be(missing with { BackfillRevisionId = null });
        rows[3].Should().BeSameAs(last);
    }

    [Fact]
    public async Task AlpacaOvernightMinutes_AcrossEasternMidnightCoverOneTradingSession()
    {
        var evidence = NewEvidence();
        var monday = new DateOnly(2026, 12, 7);
        foreach (var hour in new[] { 2, 5 })
        {
            var start = new DateTimeOffset(2026, 12, 7, hour, 30, 0, TimeSpan.Zero);
            var bar = new AggregateBarPayload("SPY", start, start.AddMinutes(1), 25, 26, 24, 25, 100, 25, 5,
                AggregateTimeframe.Minute, MarketDataSources.Alpaca, 0)
            { Feed = "delayed_sip" };
            evidence.Observe(new MarketEvent(bar.EndTime, "SPY", MarketEventType.AggregateBar, bar, Source: bar.Source));
        }
        var coverage = await evidence.CompleteAsync(["SPY"], monday.AddDays(-1), monday, CancellationToken.None);
        coverage.Instruments.Should().ContainSingle().Which.ObservedSessions.Should().Be(1);
    }

    [Fact]
    public async Task DailyBars_DifferentFeedsCannotShareAPriceInputEvenAtIdenticalOhlcv()
    {
        var row = Bar("SPY", Date, 100m);
        var bar = (HistoricalBar)row.Payload;
        MarketEvent On(string feed) => row with
        {
            Payload = bar with { AggregateWindow = new(row.Timestamp, "1Day", TimeSpan.FromDays(1), "daily", false) { Feed = feed } }
        };
        var act = () => Read(NewEvidence(), [On("iex"), On("sip")]);
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*feeds*");
        (await Read(NewEvidence(), [On("iex"), On("iex")])).Should().ContainSingle();
    }

    [Fact]
    public async Task VerifiedRepairAndAssessmentTravelWithTheActualPriceInput()
    {
        var item = Bar("SPY", Date, 100m);
        var batch = Batch(item).WithInputEvidence(new(Repaired: true, GapFilled: true, RepairReceiptId: "repair:synthetic",
            QualityScore: .6, QualityAssessedAt: item.Timestamp.AddDays(1), AssessmentFrom: Date, AssessmentTo: Date, QualityThreshold: .8));
        await new BackfillStatusStore(_root).Batches.PublishAsync(batch);
        var evidence = NewEvidence();
        var replayed = await Read(evidence, [item with { BackfillRevisionId = batch.Receipt.RevisionId }]);
        evidence.Observe(replayed.Single());
        var source = evidence.PriceInputEvidence("SPY", item.Timestamp).Should().ContainSingle().Which;
        source.ProviderId.Should().Be("fixture");
        source.BackfillRevisionId.Should().Be(batch.Receipt.RevisionId);
        source.ContentHash.Should().Be(batch.Receipt.ContentHash);
        source.Repaired.Should().BeTrue();
        source.QualityScore.Should().Be(.6);
        evidence.PriceEvidence("SPY", item.Timestamp).Single().ContentHash.Should().Be(batch.Receipt.ContentHash);
    }

    [Fact]
    public async Task DuplicateRowsPinOneRevisionBeforeYieldingRegardlessOfFileOrder()
    {
        var item = Bar("SPY", Date, 100m);
        var batch = Batch(item);
        var first = batch.WithInputEvidence(new(Repaired: true, GapFilled: true));
        var second = batch.WithInputEvidence(new(Repaired: false, GapFilled: false));
        var store = new BackfillStatusStore(_root);
        await store.Batches.PublishAsync(first);
        await store.Batches.PublishAsync(second);
        var rows = new[] { item with { BackfillRevisionId = first.Receipt.RevisionId }, item with { BackfillRevisionId = second.Receipt.RevisionId } };
        var forward = NewEvidence();
        var reverse = NewEvidence();
        var selectedA = (await Read(forward, rows)).Should().ContainSingle().Which;
        var selectedB = (await Read(reverse, rows.Reverse())).Should().ContainSingle().Which;
        selectedA.BackfillRevisionId.Should().Be(selectedB.BackfillRevisionId);
        selectedA.BackfillRevisionId.Should().Be(new[] { first.Receipt.RevisionId, second.Receipt.RevisionId }.Order(StringComparer.Ordinal).First());
        forward.Observe(selectedA);
        reverse.Observe(selectedB);
        forward.PriceInputEvidence("SPY", item.Timestamp).Should().Equal(reverse.PriceInputEvidence("SPY", item.Timestamp));
    }

    [Fact]
    public async Task UnverifiedOrLaterUnstampedPricesCannotInheritEarlierRepairOrQualityClaims()
    {
        var first = Bar("SPY", Date, 100m);
        var batch = Batch(first).WithInputEvidence(new(Repaired: true, GapFilled: true));
        await new BackfillStatusStore(_root).Batches.PublishAsync(batch);
        var evidence = NewEvidence();
        var later = Bar("SPY", Date.AddDays(1), 101m);
        var replay = await Read(evidence, [first with { BackfillRevisionId = batch.Receipt.RevisionId }, later]);
        foreach (var item in replay)
            evidence.Observe(item);
        var source = evidence.PriceInputEvidence("SPY", later.Timestamp).Single();
        source.BackfillRevisionId.Should().BeNull();
        source.Repaired.Should().BeNull();
        source.QualityScore.Should().BeNull();
        evidence.PriceEvidence("SPY", later.Timestamp).Should().BeEmpty();
    }

    [Fact]
    public async Task OutOfRangeAggregateAssessmentRemainsUnknownForTheObservedBar()
    {
        var item = Bar("SPY", Date, 100m);
        var batch = Batch(item).WithInputEvidence(new(QualityScore: .9, QualityAssessedAt: item.Timestamp.AddDays(3),
            AssessmentFrom: Date.AddDays(1), AssessmentTo: Date.AddDays(2)));
        await new BackfillStatusStore(_root).Batches.PublishAsync(batch);
        var evidence = NewEvidence();
        var observed = (await Read(evidence, [item with { BackfillRevisionId = batch.Receipt.RevisionId }])).Single();
        evidence.Observe(observed);
        var source = evidence.PriceInputEvidence("SPY", item.Timestamp).Single();
        source.QualityScore.Should().BeNull();
        source.EvidenceIssue.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("alpaca")]
    [InlineData("polygon")]
    public async Task DailyReceipts_ExcludeOpenPricesAndUseOneClosedValueAtEachCutoff(string source)
    {
        var store = new BackfillStatusStore(_root);
        var start = UsEquityTradeDate.CalendarStartUtc(Date);
        var next = start.AddDays(1);
        async Task<MarketEvent> Retain(bool open, decimal price, DateTimeOffset received, string route)
        {
            var bar = new HistoricalBar("SPY", Date, price, price, price, price, 100, source,
                IsAdjusted: true, PriceBasis: HistoricalPriceBasis.FullyAdjusted)
            {
                AggregateWindow = new(start, "1Day", TimeSpan.FromDays(1), "daily", false)
                { Feed = source == "alpaca" ? "iex" : "stocks:live", IsPartial = open }
            };
            var item = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), "SPY", bar, source) with { ReceivedAtUtc = received };
            var batch = BackfillBatchRevision.Create(route, source, bar.AggregateWindow.Feed!, "SPY", "daily", Date, Date,
                "us-equity-sessions-v1", [Date], [Date], [BackfillBatchRevision.HashRow(item)]);
            if (open)
                batch = batch.WithPartialSessions([Date]);
            await store.Batches.PublishAsync(batch);
            return item with { BackfillRevisionId = batch.Receipt.RevisionId };
        }

        var opening = await Retain(true, 25m, start.AddHours(10), source);
        var later = await Retain(true, 25.10m, start.AddHours(15), source);
        var close = await Retain(false, 25.10m, next.AddMinutes(1), source);
        var duplicate = await Retain(false, 25.10m, next.AddMinutes(2), "composite");
        later.BackfillRevisionId.Should().NotBe(close.BackfillRevisionId);
        duplicate.BackfillRevisionId.Should().NotBe(close.BackfillRevisionId);
        await new SeriesDownloads(_root).RecordClosedDailyAsync("verified", Date, Date, next, next.AddMinutes(1), [close]);
        MarketEvent[] rows = [opening, later, close, duplicate];

        async Task<List<MarketEvent>> At(DateTimeOffset cutoff, IEnumerable<MarketEvent> input)
        {
            var evidence = new BacktestInputEvidence(_root, new HistoricalSessionScheduleResolver(null), cutoff)
            { ReplayFrom = Date };
            var available = evidence.ReceivedByCutoffAsync(Events(input), CancellationToken.None);
            var result = new List<MarketEvent>();
            await foreach (var item in evidence.VerifyAsync(available, CancellationToken.None))
                result.Add(item);
            return result;
        }

        (await At(next, rows)).Should().BeEmpty();
        (await At(next.AddMinutes(1), rows)).Should().ContainSingle().Which.Should().Be(close);
        var chosen = (await At(next.AddMinutes(2), rows)).Should().ContainSingle().Which;
        chosen.BackfillRevisionId.Should().Be(new[] { close.BackfillRevisionId, duplicate.BackfillRevisionId }
            .Order(StringComparer.Ordinal).First());
        (await At(next.AddMinutes(2), rows.Reverse())).Should().Equal(chosen);
        var price = (HistoricalBar)chosen.Payload;
        price.Close.Should().Be(25.10m);
        price.Volume.Should().Be(100);
        price.AggregateWindow!.IsPartial.Should().BeFalse();
        (await At(next, rows.Reverse())).Should().BeEmpty();
    }

    private BacktestInputEvidence NewEvidence() => new(_root, new HistoricalSessionScheduleResolver(null));
    private static MarketEvent Bar(string symbol, DateOnly date, decimal price)
    {
        var bar = new HistoricalBar(symbol, date, price, price, price, price, 1000, "fixture");
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "fixture");
    }
    private static BackfillBatchRevision Batch(MarketEvent item) => BackfillBatchRevision.Create("fixture", "fixture",
        "default", item.Symbol, "daily", Date, Date, "us-equity-sessions-v1", [Date], [Date], [BackfillBatchRevision.HashRow(item)]);
    private static async Task<List<MarketEvent>> Read(BacktestInputEvidence evidence, IEnumerable<MarketEvent> rows)
    {
        var result = new List<MarketEvent>();
        await foreach (var item in evidence.VerifyAsync(Events(rows), CancellationToken.None))
            result.Add(item);
        return result;
    }
    private static async IAsyncEnumerable<MarketEvent> Events(IEnumerable<MarketEvent> rows)
    {
        foreach (var row in rows)
        { yield return row; await Task.Yield(); }
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
