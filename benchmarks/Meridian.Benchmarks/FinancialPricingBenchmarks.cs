using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Execution.PaperMatching;
using Meridian.FSharp.Ledger;
using Meridian.FSharp.Risk;
using Meridian.FSharp.Trading;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Benchmarks;

/// <summary>Repeatable synthetic decisions through production entry points.
/// The benchmarks return the result to the harness. No feed or storage I/O.</summary>
[MemoryDiagnoser]
public class FinancialPricingBenchmarks
{
    private readonly PriceConstraint _bound = PriceConstraint.NewLimit(100.03m);
    private readonly DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    private readonly DateOnly _session = new(2025, 1, 2);
    private readonly TimeSpan _window = TimeSpan.FromSeconds(5);
    private readonly PaperMarketObservation _observation = new()
    {
        BidPrice = 99.99m,
        AskPrice = 100.03m,
        LastTradePrice = 100m,
        BarLow = 99m,
        BarHigh = 101m,
        BarClose = 100.50m
    };
    private readonly PaperTradingCostModel _costs = new();
    private readonly ExecutionSdk.OrderRequest _equity = new()
    {
        Symbol = "SPY",
        Quantity = 100m,
        Side = ExecutionSdk.OrderSide.Buy,
        Type = ExecutionSdk.OrderType.Market
    };
    private readonly ExecutionSdk.OrderRequest _option = new()
    {
        Symbol = "SPY250117C00100000",
        Quantity = 1m,
        Side = ExecutionSdk.OrderSide.Buy,
        Type = ExecutionSdk.OrderType.Market
    };
    private readonly ExecutionSdk.OrderState _prior = new()
    {
        OrderId = "synthetic",
        Symbol = "SPY",
        Side = ExecutionSdk.OrderSide.Buy,
        Quantity = 100m,
        Type = ExecutionSdk.OrderType.Market,
        Status = ExecutionSdk.OrderStatus.PartiallyFilled,
        FilledQuantity = 20m,
        AverageFillPrice = 100m
    };
    private readonly ExecutionSdk.ExecutionReport _report = new()
    {
        OrderId = "synthetic",
        Symbol = "SPY",
        Side = ExecutionSdk.OrderSide.Buy,
        OrderQuantity = 100m,
        OrderStatus = ExecutionSdk.OrderStatus.PartiallyFilled,
        ReportType = ExecutionSdk.ExecutionReportType.PartialFill,
        FilledQuantity = 25m,
        FillPrice = 101m,
        Timestamp = DateTimeOffset.UnixEpoch
    };
    private readonly decimal[] _equityPath = Enumerable.Range(0, 252)
        .Select(i => 10_000m + i * 2m + i * 37 % 119).ToArray();

    [GlobalSetup]
    public void Verify()
    {
        var replay = RejectedTick();
        var paper = PaperFallback();
        var window = Freshness();
        if (!replay.IsRejected || !replay.Issue.IsLimitViolation ||
            !paper.IsRetained || paper.ExecutablePrice != 100.03m ||
            SelectTouch().Origin != PriceOrigin.Ask || StopLimit().FillPrice != 100.03m ||
            !window.UseQuote || window.UseTrade ||
            Costs() is not { ExplicitCost: 1m, SpreadCost: 20m } ||
            !CloseCheck().Agrees || MarkAdmission().Status != MarkStatus.Current ||
            EquityNotional() != 10_000m || OptionNotional() != 250m || !PartialReport().IsUpdate ||
            Drawdown252() is not { Amount: 88m, TroughIndex: 29 })
            throw new InvalidOperationException("Unexpected synthetic pricing decision.");
    }

    [Benchmark] public FillPriceDecision RejectedTick() => FillPricing.Replay(true, _bound, 100.03m, 0.05m);
    [Benchmark] public FillPriceDecision PaperFallback() => FillPricing.Paper(true, _bound, 100.03m, 0.05m, 99m, 101m);
    [Benchmark] public TickWindow Freshness() => PriceFreshness.Assess(_now, _now.AddSeconds(-6), _now, _window);
    [Benchmark] public SelectedPrice SelectTouch() => _observation.ExplainTouch(ExecutionSdk.OrderSide.Buy);
    [Benchmark]
    public PaperMatchResult StopLimit() => PaperOrderMatchingPolicy.Evaluate(
        ExecutionSdk.OrderSide.Buy, ExecutionSdk.OrderType.StopLimit, 100.03m, 100m, false, _observation);
    [Benchmark] public PaperFillCostBreakdown Costs() => _costs.Compute(10m, 100.03m, _observation.MidPrice, 100m);
    [Benchmark] public CloseComparison CloseCheck() => ClosingMarks.Compare(100m, 101m, 1m);
    [Benchmark] public MarkAssessment MarkAdmission() => ClosingMarks.Assess(_session, _session, 100m, 3, true);
    [Benchmark] public decimal? EquityNotional() => OrderValuation.Measure(_equity, OrderValuation.Classify(_equity), 100m, 0m);
    [Benchmark] public decimal? OptionNotional() => OrderValuation.Measure(_option, OrderValuation.Classify(_option), 2.50m, 0m);
    [Benchmark] public BrokerReportChange PartialReport() => BrokerOrderRules.Apply(_prior, _report, null, null);
    [Benchmark] public Drawdown Drawdown252() => PerformanceStatistics.MaxDrawdown(10_000m, _equityPath);
}

/// <summary>Includes fill-event creation, depth, cumulative commissions and order updates.
/// Each book has 32 levels per side with ten units per level.</summary>
[MemoryDiagnoser]
public class FinancialPricingFillBenchmarks
{
    private static readonly DateTimeOffset At = new(2025, 1, 2, 21, 0, 0, TimeSpan.Zero);
    private readonly Order _buy = new(Guid.Empty, "SPY", OrderType.Market, 150, null, null, At.AddMinutes(-1));
    private readonly Order _limit = new(Guid.Empty, "SPY", OrderType.Limit, 10, 100.03m, null, At.AddMinutes(-1));
    private readonly Order _fok = new(Guid.Empty, "SPY", OrderType.Limit, 150, 100.50m, null, At.AddMinutes(-1),
        TimeInForce: TimeInForce.FillOrKill);
    private readonly MarketEvent _bar = MarketEvent.HistoricalBar(At, "SPY",
        new HistoricalBar("SPY", new DateOnly(2025, 1, 2), 101m, 102m, 98m, 100m, 500, "bench"), source: "bench");
    private BarMidpointFillModel _bars = null!;
    private MarketImpactFillModel _impact = null!;
    private OrderBookFillModel _books = null!;
    private MarketEvent _book = null!;

    [GlobalSetup]
    public void Setup()
    {
        var ticks = new Dictionary<string, decimal> { ["SPY"] = 0.05m };
        var commission = new PerShareCommissionModel();
        _bars = new BarMidpointFillModel(commission, spreadAware: true, tickSizes: ticks);
        _books = new OrderBookFillModel(commission, ticks, queueAheadFraction: 0.10m);
        _impact = new MarketImpactFillModel(commission);
        var levels = Enumerable.Range(0, 32);
        _book = MarketEvent.L2Snapshot(At, "SPY", new LOBSnapshot(At, "SPY",
            Bids: levels.Select(i => new OrderBookLevel(OrderBookSide.Bid, (ushort)i, 99.99m - i * 0.01m, 10)).ToArray(),
            Asks: levels.Select(i => new OrderBookLevel(OrderBookSide.Ask, (ushort)i, 100.03m + i * 0.01m, 10)).ToArray()),
            source: "bench");
        if (BarMarket() != 150 || BarRejected() != 0 || ImpactSlices() != 3 || Sweep() != 150 || BookRejected() != 0)
            throw new InvalidOperationException("Unexpected synthetic fill.");

        var sweep = _books.TryFill(_fok, _book).Fills;
        if (sweep.Count != 17 || sweep.Sum(fill => fill.Commission) != 1m ||
            sweep.Any(fill => fill.FillPrice <= 0m || fill.FillPrice > 100.50m || fill.FillPrice % 0.05m != 0m))
            throw new InvalidOperationException("Unexpected synthetic book depth, price or commission.");
    }

    [Benchmark] public long BarMarket() => _bars.TryFill(_buy, _bar).UpdatedOrder.FilledQuantity;
    [Benchmark] public long BarRejected() => _bars.TryFill(_limit, _bar).UpdatedOrder.FilledQuantity;
    [Benchmark] public int ImpactSlices() => _impact.TryFill(_buy, _bar).Fills.Count;
    [Benchmark] public long Sweep() => _books.TryFill(_fok, _book).UpdatedOrder.FilledQuantity;
    [Benchmark] public long BookRejected() => _books.TryFill(_limit, _book).UpdatedOrder.FilledQuantity;
}
