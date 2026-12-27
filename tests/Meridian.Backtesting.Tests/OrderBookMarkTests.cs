using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>Order-book snapshots value open positions, in time order with trades and quotes, unless daily bars price the symbol.</summary>
public sealed class OrderBookMarkTests : IDisposable
{
    private static readonly DateOnly Day = new(2024, 1, 2);
    private static readonly DateTimeOffset Open = new(2024, 1, 2, 15, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-book-marks-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Theory]
    [InlineData(10, 90)] // Bought at 101, valued at 110.
    [InlineData(-10, -110)] // Sold at 99, valued at 110.
    public async Task OrderBookOnlyRun_ValuesThePositionAtTheLatestMidpoint(long quantity, int expectedUnrealised)
    {
        var result = await RunAsync(new Trader(quantity), Request(), Book(0, 99m, 101m), Book(60, 109m, 111m));

        result.Fills.Should().ContainSingle();
        result.Snapshots.Single().Positions["SPY"].UnrealizedPnl.Should().Be(expectedUnrealised);
    }

    [Fact]
    public async Task OrderBookOnlyRun_ChargesTheBorrowFeeOnAShort()
    {
        var request = Request() with
        {
            Accounts = [new FinancialAccount(BacktestDefaults.DefaultBrokerageAccountId, "Margin",
                FinancialAccountKind.Brokerage, InitialCash: 100_000m,
                Rules: new FinancialAccountRules(AnnualShortRebateRate: 0d))],
            ShortBorrowFeeRates = new Dictionary<string, double> { ["SPY"] = 0.365 }
        };

        var result = await RunAsync(new Trader(-10), request, Book(0, 99m, 101m), Book(60, 109m, 111m));

        // Ten shares at 110, at 36.5% a year for one day.
        result.CashFlows.OfType<ShortRebateCashFlow>().Sum(flow => flow.Amount).Should().Be(-1.1m);
    }

    [Theory]
    [InlineData("one-sided")]
    [InlineData("crossed")]
    [InlineData("empty-level")]
    [InlineData("halted")]
    public async Task UnusableBook_KeepsTheEarlierMark(string defect)
    {
        var good = new LOBSnapshot(Open.AddSeconds(60), "SPY", [Level(OrderBookSide.Bid, 199m)], [Level(OrderBookSide.Ask, 201m)]);
        var bad = defect switch
        {
            "one-sided" => good with { Asks = [] },
            "crossed" => good with { Bids = [Level(OrderBookSide.Bid, 202m)] },
            "empty-level" => good with { Asks = [Level(OrderBookSide.Ask, 201m) with { Size = 0m }] },
            _ => good with { MarketState = MarketState.Halted }
        };
        var strategy = new Trader(0);

        await RunAsync(strategy, Request(), Book(0, 99m, 101m), Event(bad));

        strategy.LastPrices.Should().Equal(100m, 100m);
    }

    [Fact]
    public async Task UnsortedBook_UsesTheBestPriceOnEachSide()
    {
        var strategy = new Trader(0);
        var book = new LOBSnapshot(Open, "SPY",
            [Level(OrderBookSide.Bid, 97m), Level(OrderBookSide.Bid, 99m)],
            [Level(OrderBookSide.Ask, 105m), Level(OrderBookSide.Ask, 101m)]);

        await RunAsync(strategy, Request(), Event(book));

        strategy.LastPrices.Should().Equal(100m);
    }

    [Fact]
    public async Task LateTradeAndItsCorrection_ReachTheStrategyWithoutReplacingANewerBook()
    {
        var at = Open.AddSeconds(30);
        var print = new Trade(at, "SPY", 90m, 100, AggressorSide.Unknown, 1, "ALPACA", "N")
        {
            Origin = new("sip", Day, "123", "A")
        };
        var trade = MarketEvent.Trade(at, "SPY", print, "ALPACA") with { ReceivedAtUtc = Open.AddSeconds(70) };
        var change = new TradeAmendment(Open.AddSeconds(71), "SPY", "sip", Day, "N", "A",
            "123", 90m, 100, null, "correction", "127", 80m, 100);
        var correction = new MarketEvent(change.Timestamp, "SPY", MarketEventType.TradeAmendment, change,
            Source: "ALPACA", ReceivedAtUtc: Open.AddSeconds(80));
        var strategy = new Trader(0);

        await RunAsync(strategy, Request(), Book(60, 109m, 111m), trade, correction);

        strategy.Trades.Should().Be(1);
        strategy.FinalPrice.Should().Be(110m);
    }

    [Fact]
    public async Task NewerTrade_ReplacesTheBookMark()
    {
        var at = Open.AddSeconds(60);
        var strategy = new Trader(0);

        await RunAsync(strategy, Request(), Book(0, 99m, 101m),
            MarketEvent.Trade(at, "SPY", new Trade(at, "SPY", 120m, 100, AggressorSide.Unknown, 1), "TEST"));

        strategy.FinalPrice.Should().Be(120m);
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Raw)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted)]
    public async Task SymbolWithDailyBars_KeepsTheBarClose(HistoricalPriceBasis basis)
    {
        // The bar is stamped at the start of its session, so every book that day looks newer than its close.
        var bar = new HistoricalBar("SPY", Day, 105m, 112m, 98m, 110m, 1_000_000, "TEST", PriceBasis: basis);
        var strategy = new Trader(0);

        await RunAsync(strategy, Request(),
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), "SPY", bar, source: "TEST"), Book(0, 499m, 501m));

        strategy.LastPrices.Should().Equal(110m);
        strategy.FinalPrice.Should().Be(110m);
    }

    private BacktestRequest Request() => new(Day, Day, Symbols: ["SPY"], DataRoot: _dataRoot,
        FillTiming: FillTiming.SameBar, CommissionRate: 0m, CommissionMinimum: 0m);

    private async Task<BacktestResult> RunAsync(IBacktestStrategy strategy, BacktestRequest request, params MarketEvent[] events)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_dataRoot, "SPY"));
        await File.WriteAllLinesAsync(Path.Combine(directory.FullName, "SPY_l2snapshot_2024-01-02.jsonl"),
            events.Select(item => JsonSerializer.Serialize(item, MarketDataJsonContext.HighPerformanceOptions)));
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));
        return await engine.RunAsync(request, strategy);
    }

    private static MarketEvent Book(int seconds, decimal bid, decimal ask) => Event(new LOBSnapshot(
        Open.AddSeconds(seconds), "SPY", [Level(OrderBookSide.Bid, bid)], [Level(OrderBookSide.Ask, ask)]));

    private static MarketEvent Event(LOBSnapshot book) =>
        MarketEvent.L2Snapshot(book.Timestamp, "SPY", book, source: "TEST") with { ReceivedAtUtc = book.Timestamp };

    private static OrderBookLevel Level(OrderBookSide side, decimal price) => new(side, 0, price, 100m);

    /// <summary>Places one market order at the start, if asked to, and records what it is told.</summary>
    private sealed class Trader(long quantity) : IBacktestStrategy
    {
        public List<decimal?> LastPrices { get; } = [];
        public int Trades { get; private set; }
        public decimal? FinalPrice { get; private set; }

        public string Name => "OrderBookMarks";

        public void Initialize(IBacktestContext ctx)
        {
            if (quantity != 0)
                ctx.PlaceMarketOrder("SPY", quantity);
        }

        public void OnTrade(Trade trade, IBacktestContext ctx) => Trades++;
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) => LastPrices.Add(ctx.GetLastPrice("SPY"));
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) => FinalPrice = ctx.GetLastPrice("SPY");
        public void OnFinished(IBacktestContext ctx) { }
    }
}
