using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.WalkForward;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// backtesting-010: a strategy can see history before the window (<see cref="BacktestRequest.WarmupFrom"/>),
/// nothing trades or is recorded before <see cref="BacktestRequest.From"/>, and walk-forward
/// windows warm up by default so a lookback longer than the test window can still trade.
/// </summary>
public sealed class WarmupReplayTests : IDisposable
{
    private const string Symbol = "SMA";
    private const int Lookback = 50;
    private static readonly DateOnly DataStart = new(2024, 1, 1);
    private static readonly DateOnly DataEnd = new(2024, 9, 30);

    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;
    private readonly IReadOnlyList<DateOnly> _sessions;

    public WarmupReplayTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-warmup-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));
        _sessions = WriteWeekdayBars();
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task ColdWindowShorterThanTheLookback_NeverTrades()
    {
        var (from, to) = (new DateOnly(2024, 6, 3), new DateOnly(2024, 6, 28));

        var result = await _engine.RunAsync(Request(from, to), new MovingAverageEntryStrategy(Lookback));

        result.Fills.Should().BeEmpty("20 sessions are not enough to form a 50-bar average");
        result.BiasDisclosure!.Items.Should().NotContain(static item => item.Code == "warm-up");
    }

    [Fact]
    public async Task WarmedUpWindow_TradesFromTheFirstDay_WithNothingBeforeFrom()
    {
        var (from, to) = (new DateOnly(2024, 6, 3), new DateOnly(2024, 6, 28));
        var strategy = new MovingAverageEntryStrategy(Lookback);

        var result = await _engine.RunAsync(Request(from, to) with { WarmupFrom = from.AddDays(-100) }, strategy);

        strategy.OrderDates.Should().Equal([from], "the average is formed by the window's first bar");
        result.Fills.Should().ContainSingle();
        DateOnly.FromDateTime(result.Fills[0].FilledAt.UtcDateTime).Should().Be(NextSession(from), "next-bar timing fills the day after");
        result.Snapshots.Should().NotBeEmpty();
        result.Snapshots.Should().OnlyContain(snapshot => snapshot.Date >= from);
        result.Snapshots[0].Date.Should().Be(from);
        result.Snapshots[0].TotalEquity.Should().Be(result.Request.InitialCash, "nothing traded before the window opened");
        result.Request.ToRealismDescriptor().ToCanonicalString().Should().Contain("WarmupFrom=");

        var warmup = result.BiasDisclosure!.Items.Single(static item => item.Code == "warm-up");
        warmup.Severity.Should().Be(BiasSeverity.Info);
        warmup.Detail.Should().Contain($"from {from.AddDays(-100):yyyy-MM-dd}").And.Contain("Nothing traded");
    }

    [Fact]
    public async Task OrdersPlacedDuringWarmup_AreDiscardedReportedAndDisclosed()
    {
        var (from, to) = (new DateOnly(2024, 6, 3), new DateOnly(2024, 6, 28));
        var strategy = new MovingAverageEntryStrategy(Lookback, ignoreWarmup: true);

        var result = await _engine.RunAsync(Request(from, to) with { WarmupFrom = from.AddDays(-100) }, strategy);

        strategy.OrderDates.Should().NotBeEmpty().And.Contain(date => date < from);
        strategy.TerminatedOrders.Should().NotBeEmpty("discarded warm-up orders are reported as terminated");
        result.Fills.Should().OnlyContain(fill => DateOnly.FromDateTime(fill.FilledAt.UtcDateTime) >= from);
        result.Snapshots[0].TotalEquity.Should().Be(result.Request.InitialCash);

        var warmup = result.BiasDisclosure!.Items.Single(static item => item.Code == "warm-up");
        warmup.Severity.Should().Be(BiasSeverity.Caution);
        warmup.Detail.Should().Contain("placed during warm-up were discarded");
    }

    [Fact]
    public async Task ComposedStrategy_FormsItsSeriesDuringWarmup_ButJournalsOnlyTheWindow()
    {
        var (from, to) = (new DateOnly(2024, 6, 3), new DateOnly(2024, 6, 28));
        var cold = new ComposedStrategy(StrategyDefinitionExamples.MeanReversionDip(Symbol));
        var warm = new ComposedStrategy(StrategyDefinitionExamples.MeanReversionDip(Symbol));

        await _engine.RunAsync(Request(from, to), cold);
        await _engine.RunAsync(Request(from, to) with { WarmupFrom = from.AddDays(-60) }, warm);

        cold.Journal[0].Date.Should().Be(from);
        cold.Journal[0].Series["z"].Should().BeNull("a 20-day z-score cannot be formed on the first day of a cold window");
        warm.Journal[0].Date.Should().Be(from, "warm-up days are not journaled");
        warm.Journal[0].Series["z"].Should().NotBeNull("the warm-up formed the z-score before the window opened");
        warm.Journal.Select(static row => row.Date).Should().Equal(cold.Journal.Select(static row => row.Date));
    }

    [Fact]
    public async Task ContextRandom_IsSeededPerRun_SoAnIdenticalRerunDrawsTheSameNumbers()
    {
        var request = Request(new DateOnly(2024, 6, 3), new DateOnly(2024, 6, 28));

        var first = new RandomDrawStrategy();
        var second = new RandomDrawStrategy();
        var reseeded = new RandomDrawStrategy();
        await _engine.RunAsync(request, first);
        await _engine.RunAsync(request, second);
        await _engine.RunAsync(request with { RandomSeed = 7 }, reseeded);

        first.Draws.Should().HaveCount(20).And.Equal(second.Draws, "the default seed is fixed");
        reseeded.Draws.Should().NotEqual(first.Draws);
        request.ToRealismDescriptor().ToCanonicalString().Should().NotContain("RandomSeed");
        (request with { RandomSeed = 7 }).ToRealismDescriptor().ToCanonicalString().Should().Contain("RandomSeed=7");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task WarmupThatDoesNotPrecedeTheWindow_IsRefused(int daysAfterFrom)
    {
        var from = new DateOnly(2024, 6, 3);

        var act = () => _engine.RunAsync(Request(from, from.AddDays(20)) with { WarmupFrom = from.AddDays(daysAfterFrom) },
            new MovingAverageEntryStrategy(Lookback));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*must be earlier than the backtest start*");
    }

    [Fact]
    public void RealismFingerprint_IsUnchangedWithoutWarmup_AndDiffersWithIt()
    {
        var request = Request(new DateOnly(2024, 6, 3), new DateOnly(2024, 6, 28));

        var cold = request.ToRealismDescriptor();
        var warm = (request with { WarmupFrom = new DateOnly(2024, 3, 1) }).ToRealismDescriptor();

        cold.ToCanonicalString().Should().NotContain("WarmupFrom");
        warm.ToCanonicalString().Should().Contain("WarmupFrom=2024-03-01");
    }

    [Fact]
    public async Task WalkForward_TestWindowsShorterThanTheLookback_TradeFromTheirFirstDay()
    {
        var report = await RunWalkForwardAsync(warmupDays: null);

        report.Windows.Should().NotBeEmpty();
        foreach (var window in report.Windows)
        {
            var test = window.TestResult!;
            test.Request.WarmupFrom.Should().Be(window.Window.TestFrom.AddDays(-90), "the default warm-up is the training length");
            test.Fills.Should().NotBeEmpty($"window {window.Window.Index} should trade once its 50-bar average is formed");
            DateOnly.FromDateTime(test.Fills[0].FilledAt.UtcDateTime).Should().Be(NextSession(FirstSession(window.Window.TestFrom)));
            test.Snapshots[0].TotalEquity.Should().Be(test.Request.InitialCash);
        }
    }

    [Fact]
    public async Task WalkForward_WithWarmupDisabled_LeavesShortTestWindowsUntraded()
    {
        var report = await RunWalkForwardAsync(warmupDays: 0);

        report.Windows.Should().NotBeEmpty();
        report.Windows.Should().OnlyContain(window => window.TestResult!.Request.WarmupFrom == null
            && window.TestResult.Fills.Count == 0);
    }

    [Fact]
    public void WalkForwardWindows_LeaveTheEmbargoBetweenTrainingAndTest()
    {
        var windows = WalkForwardService.BuildWindows(new DateOnly(2024, 1, 1), new DateOnly(2024, 6, 30),
            trainingDays: 90, testDays: 20, embargoDays: 5);

        windows.Should().NotBeEmpty();
        windows.Should().OnlyContain(window => window.TestFrom == window.TrainTo.AddDays(6));
        windows.Zip(windows.Skip(1)).Should().OnlyContain(pair => pair.Second.TestFrom == pair.First.TestTo.AddDays(1),
            "test windows stay contiguous");
    }

    private async Task<WalkForwardReport> RunWalkForwardAsync(int? warmupDays)
    {
        var batch = new BatchBacktestService(NullLogger<BatchBacktestService>.Instance, _engine);
        var service = new WalkForwardService(NullLogger<WalkForwardService>.Instance, batch, _ => _engine);
        return await service.RunAsync(new WalkForwardRequest
        {
            BaseRequest = Request(new DateOnly(2024, 4, 1), new DateOnly(2024, 8, 31)),
            ParameterGrid = [new Dictionary<string, object> { ["lookback"] = Lookback }],
            StrategyDescriptor = "sma-entry",
            StrategyFactory = parameters => new MovingAverageEntryStrategy(Convert.ToInt32(parameters["lookback"])),
            TrainingDays = 90,
            TestDays = 20,
            WarmupDays = warmupDays,
            MaxConcurrency = 1
        });
    }

    private BacktestRequest Request(DateOnly from, DateOnly to) => new(from, to, Symbols: [Symbol], DataRoot: _dataRoot,
        SlippageBasisPoints: 0m, CommissionKind: BacktestCommissionKind.Free, AdjustForCorporateActions: false);

    private DateOnly FirstSession(DateOnly onOrAfter) => _sessions.First(date => date >= onOrAfter);

    private DateOnly NextSession(DateOnly after) => _sessions.First(date => date > after);

    private IReadOnlyList<DateOnly> WriteWeekdayBars()
    {
        var sessions = new List<DateOnly>();
        var directory = Path.Combine(_dataRoot, Symbol);
        Directory.CreateDirectory(directory);
        using var writer = new StreamWriter(Path.Combine(directory, $"{Symbol}_bars_{DataStart:yyyy-MM-dd}.jsonl"));
        var sequence = 1L;
        for (var date = DataStart; date <= DataEnd; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            sessions.Add(date);
            var price = 100m + sessions.Count * 0.1m;
            var bar = new HistoricalBar(Symbol, date, price, price, price, price, 1_000_000, "test", sequence++, PriceBasis: HistoricalPriceBasis.Raw);
            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), Symbol, bar, "test", sequence);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }

        return sessions;
    }
}

/// <summary>
/// Buys once its simple moving average has <c>lookback</c> closes and the price is above it. It
/// keeps its closes across warm-up and window, and normally waits for the window before trading.
/// </summary>
file sealed class MovingAverageEntryStrategy(int lookback, bool ignoreWarmup = false)
    : IBacktestStrategy, IBacktestOrderTerminationObserver
{
    private readonly Queue<decimal> _closes = new();
    private bool _entered;

    public List<DateOnly> OrderDates { get; } = [];
    public List<Guid> TerminatedOrders { get; } = [];

    public string Name => "MovingAverageEntry";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        _closes.Enqueue(bar.Close);
        while (_closes.Count > lookback)
            _closes.Dequeue();
        if (_closes.Count < lookback || _entered || (ctx.IsWarmingUp && !ignoreWarmup))
            return;
        if (bar.Close <= _closes.Average())
            return;

        ctx.PlaceMarketOrder(bar.Symbol, 10);
        OrderDates.Add(bar.SessionDate);
        _entered = !ctx.IsWarmingUp;
    }

    public void OnOrderTerminated(Guid orderId) => TerminatedOrders.Add(orderId);

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class RandomDrawStrategy : IBacktestStrategy
{
    public List<int> Draws { get; } = [];

    public string Name => "RandomDraw";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) => Draws.Add(ctx.Random.Next());
    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}
