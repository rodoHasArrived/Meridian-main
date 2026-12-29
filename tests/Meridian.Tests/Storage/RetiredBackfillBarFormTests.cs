using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Store;
using Meridian.Core.Serialization;
using Meridian.DataIntegration.Historical;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.QuantScript.Api;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Replay;
using Meridian.Storage.Store;
using Meridian.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Scheduled backfills used to store bare bars. Every reader of those files returns them as events,
/// and none returns a weekly or intraday file's bars as daily.
/// </summary>
public sealed class RetiredBackfillBarFormTests : IDisposable
{
    private static readonly HistoricalBar Bar = new("SPY", new DateOnly(2026, 7, 1), 100, 105, 99, 103, 500, "alpaca", 7);
    private static readonly HistoricalBar Next = new("SPY", new DateOnly(2026, 7, 2), 103, 106, 102, 104, 600, "alpaca", 8);

    private readonly TestArtifactDirectory _artifacts = TestArtifactDirectory.Create(nameof(RetiredBackfillBarFormTests));

    private string Root => _artifacts.RootPath;

    public void Dispose() => _artifacts.Dispose();

    [Fact]
    public async Task LaterBatch_AppendsToARetiredFile_AndEveryReaderReturnsBothRecords()
    {
        await StoreRetiredAsync(Bar);
        await new JsonlBackfillBarWriter(Root).WriteAsync(DataGranularity.Daily,
            [new HistoricalBar("SPY", Bar.SessionDate, 101, 106, 100, 104, 700, "composite", 9)], "stooq");

        var replayed = await ToListAsync(new JsonlReplayer(Root).ReadEventsAsync());
        var mapped = await ToListAsync(new MemoryMappedJsonlReader(Root).ReadEventsAsync());
        var queried = await ToListAsync(new JsonlMarketDataStore(Root).QueryAsync(JulyBars()));

        replayed.Should().HaveCount(2);
        replayed[0].Should().Be(MarketEvent.HistoricalBar(Bar.ToTimestampUtc(), "SPY", Bar, "alpaca", 7));
        replayed[1].Source.Should().Be("stooq", "an aggregator label is never stored as the vendor");
        mapped.Should().Equal(replayed);
        queried.Should().Equal(replayed);
    }

    [Theory]
    [InlineData("\"close\":103", "\"close\":0")]
    [InlineData("\"sessionDate\":\"2026-07-01\"", "\"sessionDate\":\"0001-01-01\"")]
    [InlineData("\"source\":\"alpaca\"", "\"timestamp\":\"2026-07-01T00:00:00Z\"")]
    [InlineData("\"volume\":500", "\"volume\":500,\"volume\":600")]
    [InlineData("\"volume\":500", "\"volume\":500,\"type\":3")]
    public async Task DamagedRecord_IsNotReadAsARetiredBar(string stored, string damaged)
    {
        var path = await StoreRetiredAsync(Bar);
        var line = await File.ReadAllTextAsync(path);
        line.Should().Contain(stored);
        await File.WriteAllTextAsync(path, line.Replace(stored, damaged, StringComparison.Ordinal));

        var read = async () => await ToListAsync(new JsonlReplayer(Root).ReadEventsAsync());

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("Malformed JSONL record*");
    }

    [Theory]
    [InlineData(DataGranularity.Weekly)]
    [InlineData(DataGranularity.Monthly)]
    [InlineData(DataGranularity.Hour1)]
    [InlineData(DataGranularity.Minute15)]
    public async Task NonDailyFile_IsLeftOutOfDailyReads_CountedAndStillInspectable(DataGranularity granularity)
    {
        await StoreRetiredAsync(Bar, granularity);
        await new JsonlBackfillBarWriter(Root).WriteAsync(granularity, [Next], "alpaca");

        var replayer = new JsonlReplayer(Root);
        var store = new JsonlMarketDataStore(Root);

        (await ToListAsync(replayer.ReadEventsAsync())).Should().BeEmpty();
        replayer.NonDailyBarsExcluded.Should().Equal(new NonDailyBarExclusion("SPY", granularity, 2));
        (await ToListAsync(store.QueryAsync(JulyBars()))).Should().BeEmpty();
        store.NonDailyBarsExcluded.Should().Be(2);
        (await ToListAsync(new JsonlReplayer(Root) { IncludeNonDailyBars = true }.ReadEventsAsync())).Should().HaveCount(2);
    }

    [Fact]
    public async Task AlignmentRead_ReturnsRetiredDailyBars_AndNotWeeklyOnes()
    {
        await StoreRetiredAsync(Bar);
        await StoreRetiredAsync(Next, DataGranularity.Weekly);
        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SPY" };
        var from = Bar.ToTimestampUtc();

        var bars = await ToListAsync(new JsonlMarketDataStore(Root).ReadAlignmentEventsAsync(
            symbols, new HashSet<MarketEventType> { MarketEventType.HistoricalBar }, new StorageOptions { RootPath = Root }, from, from.AddDays(5)));
        var trades = await ToListAsync(new JsonlMarketDataStore(Root).ReadAlignmentEventsAsync(
            symbols, new HashSet<MarketEventType> { MarketEventType.Trade }, new StorageOptions { RootPath = Root }, from, from.AddDays(5)));

        bars.Should().ContainSingle().Which.Event.Payload.Should().Be(Bar);
        trades.Should().BeEmpty();
    }

    [Fact]
    public async Task HistoricalQuery_DatesARetiredBarByItsSession()
    {
        await StoreRetiredAsync(Bar);

        var result = await new HistoricalDataQueryService(Root).QueryAsync(
            new HistoricalDataQuery("SPY", From: Bar.SessionDate, To: Bar.SessionDate));

        var record = result.Records.Should().ContainSingle().Subject;
        record.Timestamp.Should().Be(Bar.ToTimestampUtc());
        record.EventType.Should().Be(nameof(MarketEventType.HistoricalBar));
    }

    [Fact]
    public async Task IncrementalImport_ComparesWithRetiredDailyBars_AndDisclosesTheOthers()
    {
        await StoreRetiredAsync(Bar);
        await StoreRetiredAsync(Next, DataGranularity.Weekly);
        var csv = Path.Combine(Root, "SPY.csv");
        await File.WriteAllTextAsync(csv, "Date,Open,High,Low,Close,Volume\n2026-07-01,100,105,99,103,500\n2026-07-02,103,106,102,104,600\n");

        var plan = await HistoricalBarIncrementalImport.PlanAsync(csv, Root, "SPY");

        plan.IdenticalSessions.Should().Be(1);
        plan.NewSessions.Should().Be(1);
        plan.Warnings.Should().Contain("1 stored bar(s) are not daily and were not compared.");
    }

    [Fact]
    public async Task DailyBars_QuantScriptCalculatesBreadthUsingReportedShareQuantities()
    {
        var data = new QuantDataContext(new JsonlMarketDataStore(Root), NullLogger<QuantDataContext>.Instance);
        var writer = new JsonlBackfillBarWriter(Root);
        async Task<PriceSeries> Prices(string symbol, decimal last, decimal quantity)
        {
            HistoricalBar Day(DateOnly day, decimal price, decimal? exact) => new HistoricalBar(
                symbol, day, price, price, price, price, (long)(exact ?? 100), "test", PriceBasis: HistoricalPriceBasis.Raw)
            { ExactVolume = exact };
            await writer.WriteAsync(DataGranularity.Daily,
                [Day(Bar.SessionDate, 25m, null), Day(Next.SessionDate, last, quantity)], "test");
            return await data.PricesAsync(symbol, Bar.SessionDate, Next.SessionDate);
        }
        var up = await Prices("UP", 26m, 0.75m);
        var down = await Prices("DOWN", 24m, 1.25m);
        up.Bars[0].ExactVolume.Should().BeNull();
        up.Bars[1].Volume.Should().Be(0);
        up.Bars[1].Quantity.Should().Be(0.75m);
        up.Obv().Last().Obv.Should().Be(0.75d);
        up.Vwap().Last().Vwap.Should().BeApproximately((2500d + 26d * 0.75d) / 100.75d, 1e-10);
        var breadth = MarketBreadth.Observe(new[] { up, down });
        breadth.Last().AdvancingQuantity.Should().Be(0.75m);
        breadth.Last().DecliningQuantity.Should().Be(1.25m);
        MarketBreadth.AdvanceDeclineVolumeRatio(breadth).Last().Ratio.Should().BeApproximately(0.6, 1e-12);
    }

    [Fact]
    public async Task QuantScriptPrices_ReturnAnIdenticalSessionOnce_AndKeepADifferentSource()
    {
        await StoreRetiredAsync(Bar);
        await new JsonlBackfillBarWriter(Root).WriteAsync(DataGranularity.Daily, [Bar], "alpaca");
        var data = new QuantDataContext(new JsonlMarketDataStore(Root), NullLogger<QuantDataContext>.Instance);

        (await data.PricesAsync("SPY", Bar.SessionDate, Next.SessionDate)).Bars.Should().ContainSingle();

        await new JsonlBackfillBarWriter(Root).WriteAsync(DataGranularity.Daily,
            [new HistoricalBar("SPY", Bar.SessionDate, 100, 105, 99, 103, 500, "stooq", 1)], "stooq");
        (await data.PricesAsync("SPY", Bar.SessionDate, Next.SessionDate)).Bars.Should().HaveCount(2);
        (await data.PricesAsync("SPY", Bar.SessionDate, Next.SessionDate, "stooq")).Bars.Should().ContainSingle();
    }

    [Theory]
    [InlineData(103)]
    [InlineData(104)]
    public async Task DailyBars_QuantScriptCannotBreakEqualReceiptTiesByFileOrder(int otherClose)
    {
        var data = new QuantDataContext(new JsonlMarketDataStore(Root), NullLogger<QuantDataContext>.Instance);
        var writer = new JsonlBackfillBarWriter(Root);
        var window = new HistoricalAggregateWindow(Bar.ToTimestampUtc(), "1Day", TimeSpan.FromDays(1), "daily", false)
        { Feed = "iex", TradeCount = 10, Vwap = 102m };
        var first = Bar with { AggregateWindow = window };
        var second = new HistoricalBar("SPY", Bar.SessionDate, 100, 105, 99, otherClose, 500, "alpaca", 7)
        { AggregateWindow = window };
        await writer.WriteAsync(DataGranularity.Daily, [first, second], "alpaca");
        var act = () => data.PricesAsync("SPY", Bar.SessionDate, Next.SessionDate, "alpaca");
        if (otherClose != first.Close)
            await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*Conflicting measurements*");
        else
            (await act()).Bars.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sip")]
    public async Task DailyBars_QuantScriptCannotAppendTwoAlpacaFeedsToOnePriceSeries(string? secondFeed)
    {
        var data = new QuantDataContext(new JsonlMarketDataStore(Root), NullLogger<QuantDataContext>.Instance);
        var writer = new JsonlBackfillBarWriter(Root);
        var first = Bar with { AggregateWindow = new(Bar.ToTimestampUtc(), "1Day", TimeSpan.FromDays(1), "daily", false) { Feed = "iex" } };
        var second = secondFeed is null ? Bar : first with { AggregateWindow = first.AggregateWindow! with { Feed = secondFeed } };
        await writer.WriteAsync(DataGranularity.Daily, [first], "alpaca");
        await writer.WriteAsync(DataGranularity.Daily, [second], "alpaca");
        var act = () => data.PricesAsync("SPY", Bar.SessionDate, Next.SessionDate, "alpaca");
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*feeds*");
    }

    [Theory]
    [InlineData("bar_weekly_2026-07-01.jsonl", DataGranularity.Weekly)]
    [InlineData("SPY_bar_15min_2026-07-01.jsonl.gz", DataGranularity.Minute15)]
    [InlineData("bar_daily_2026-07-01.jsonl", null)]
    [InlineData("bars_csv_2026-07-01.jsonl", null)]
    [InlineData("SPY_weekly_2026-07-01.jsonl", null)]
    public void OnlyTheBackfillPrefix_DeclaresANonDailyGranularity(string file, DataGranularity? expected) =>
        BackfillBarFiles.DeclaredNonDaily(Path.Combine("bar_monthly_x", file)).Should().Be(expected);

    private static MarketDataQuery JulyBars() => new(
        new SymbolId("SPY"), From: Bar.ToTimestampUtc(), To: Bar.ToTimestampUtc().AddDays(5), EventType: MarketEventType.HistoricalBar);

    /// <summary>What the scheduled writer stored before it wrote events.</summary>
    private async Task<string> StoreRetiredAsync(HistoricalBar bar, DataGranularity granularity = DataGranularity.Daily)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Root, bar.Symbol, "HistoricalBar"));
        var path = Path.Combine(directory.FullName, $"{BackfillBarFiles.Prefix(granularity)}_{bar.SessionDate:yyyy-MM-dd}.jsonl");
        await File.AppendAllTextAsync(path, JsonSerializer.Serialize(bar, MarketDataJsonContext.Default.HistoricalBar) + "\n");
        return path;
    }

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var items = new List<T>();
        await foreach (var item in source)
            items.Add(item);
        return items;
    }
}
