using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Ledger;
using Meridian.FSharp.Pricing;
using Meridian.FSharp.Risk;
using Meridian.FSharp.Trading;
using Meridian.Ledger;
using RiskScenarios = Meridian.FSharp.Risk.Scenarios;

namespace Meridian.Benchmarks;

/// <summary>Deterministic workloads for the shared calculation layer. Market data,
/// account state and contract schedules are prepared outside the timed region.</summary>
[MemoryDiagnoser]
public class FinancialModelBenchmarks
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;
    private static readonly DateOnly AsOf = DateOnly.FromDateTime(At.UtcDateTime);
    private readonly OptionSpec _terms = new(OptionKind.Put, 100, 100, 0.05, 0.01, 0.2, 1);
    private readonly PositionMark[] _marks = Enumerable.Range(0, 32)
        .Select(i => new PositionMark($"T{i}", "EUR", 10, 1, 900, 1080, 100, 1.2m, 0)).ToArray();
    private readonly LotSlice<int>[] _lots = Enumerable.Range(0, 16)
        .Select(i => new LotSlice<int>(i, 5, false)).ToArray();
    private readonly IReadOnlyList<double>[] _trials = Enumerable.Range(1, 8)
        .Select(j => (IReadOnlyList<double>)Enumerable.Range(1, 240)
            .Select(i => Math.Sin(i * j) * 0.01 + 0.00003 * j).ToArray()).ToArray();
    private readonly MarketShock _shock = new(-0.10m, 200, 100, 0.15, 3, 0.5m,
        new Dictionary<string, decimal> { ["EUR"] = -0.10m });
    private readonly BondTerms _bond = new([new BondPricingCashFlow(5, 1), new BondPricingCashFlow(105, 2)],
        0.05m, BondYieldConvention.AnnualEffective, 1, 0);
    private readonly SecurityCurveVersionDto _curve = new(Guid.Empty, Guid.Empty, "TEST", 1, AsOf, At, null,
        "test", "test", [new(AsOf.AddDays(365), 0.96m), new(AsOf.AddDays(730), 0.90m)], "synthetic");
    private readonly StructuredCashFlowScheduleEntry[] _payments =
        [new(At.AddDays(365), 0, 5, 1), new(At.AddDays(730), 100, 5, 1)];
    private readonly LOBSnapshot _book = new(At, "SPY",
        Bids: Enumerable.Range(0, 32).Select(i => new OrderBookLevel(OrderBookSide.Bid, (ushort)i, 99.99m - i * 0.01m, 50)).ToArray(),
        Asks: Enumerable.Range(0, 32).Select(i => new OrderBookLevel(OrderBookSide.Ask, (ushort)i, 100m + i * 0.01m, 50)).ToArray());
    private readonly double[,] _history = new double[240, 8];
    private readonly decimal[] _weights = [0.3m, -0.2m, 0.1m, 0.5m, 0.1m, 0.1m, 0.2m, -0.1m];
    private ScenarioHolding[] _holdings = [];
    private double _premium;

    [GlobalSetup]
    public void Verify()
    {
        var liquidity = new LiquidityAssumption(1000, 0.1m, 0.01m);
        var factors = new Dictionary<string, decimal> { ["growth"] = 1.5m };
        _holdings =
        [
            new("equity", "A", "Tech", "Equity", "EUR", 1.2m, 100, 1, RiskInstrument.NewEquity(100), liquidity, factors),
            new("bond", "B", "Government", "Bond", "USD", 1, 10, 1, RiskInstrument.NewBond(_bond), liquidity, factors),
            new("put", "A", "Tech", "Option", "USD", 1, -1, 100, RiskInstrument.NewVanilla("SPY", _terms, 0), liquidity, factors)
        ];
        for (var series = 0; series < _trials.Length; series++)
            for (var period = 0; period < _trials[series].Count; period++)
                _history[period, series] = _trials[series][period];

        _premium = European().Price;
        if (_premium <= 0 || American100().Price < _premium ||
            ImpliedVolatility().Volatility is not double vol || Math.Abs(vol - 0.2) > 1e-7 ||
            Nav32().NetAssetValue != 39_290m || Relieve16().Sum(x => x.CostBasis) != 860m ||
            Performance240().Count != 240 || Rolling20().Correlation is null ||
            Diversification().AnnualVolatility <= 0 ||
            Tail240().ExpectedShortfall < Tail240().ValueAtRisk || Scenario().Positions[0].Stressed != 9720m ||
            Bond().Change >= 0 || Curve().PresentValue is not (> 0 and < 99.3m) ||
            DeflatedSharpe() is not (> 0.9003 and < 0.9005) || Bootstrap().Lower >= Bootstrap().Upper ||
            Overfitting().Splits != 70 || Depth32() != 1152)
            throw new InvalidOperationException("Unexpected financial model output.");
    }

    [Benchmark] public OptionValue European() => BlackScholes.European(_terms);
    [Benchmark] public OptionValue American100() => BinomialTree.American(_terms, 100);
    [Benchmark]
    public VolatilityResult ImpliedVolatility() =>
        BlackScholes.ImpliedVolatility(OptionKind.Put, _premium, 100, 100, 0.05, 0.01, 1, 1e-9, 100);
    [Benchmark] public PortfolioValue Nav32() => PortfolioValuation.Evaluate("USD", 1000, 100, 10, _marks);
    [Benchmark]
    public IReadOnlyList<LotBasisSlice<int>> Relieve16() =>
        LotBasisRelief.Allocate(_lots, static _ => 10, static i => 100 + i, new LotBasisPool(160, 1720));

    [Benchmark]
    public PerformanceSummary Performance240()
    {
        var series = new PerformanceSeries(252, 0.03);
        for (var i = 0; i < 240; i++)
            series.Add(_trials[0][i], _trials[1][i]);
        return series.Snapshot();
    }

    [Benchmark]
    public RollingSummary Rolling20()
    {
        var window = new RollingPerformance(20);
        RollingSummary? current = null;
        for (var i = 0; i < 240; i++)
            current = window.Add(_trials[0][i], _trials[1][i]);
        return current!.Value;
    }

    [Benchmark] public HistoricalLoss Tail240() => PortfolioRisk.Historical(_trials[0], 0.95m);
    [Benchmark] public DiversificationReport Diversification() => PortfolioRisk.Diversification(_weights, _history, 252);
    [Benchmark] public ScenarioResult Scenario() => RiskScenarios.Evaluate("USD", 15000, 15000, 0.10m, _holdings, _shock);
    [Benchmark] public BondRevaluation Bond() => FixedIncome.Revalue(_bond, 25, 75);
    [Benchmark] public CurveValue Curve() => FixedIncome.Discount(_curve, AsOf, _payments, 0, 200);
    [Benchmark]
    public double DeflatedSharpe()
    {
        var benchmark = SelectionBiasStatistics.ExpectedMaximumSharpe(100, 0.5 / 250)!.Value;
        return SelectionBiasStatistics.ProbabilisticSharpe(2.5 / Math.Sqrt(250), benchmark, 1250, -3, 10)!.Value;
    }

    [Benchmark] public MeanInference Bootstrap() => SelectionBiasStatistics.BootstrapMean(_trials[0], 0.95, 1000, 5);
    [Benchmark] public CrossValidation Overfitting() => ResearchStatistics.Overfitting(_trials, 8)!.Value;

    [Benchmark]
    public long Depth32()
    {
        var depth = SnapshotDepth.Prepare(_book, At, TimeSpan.Zero, 0.1m, 0.8m, 32);
        long filled = 0;
        for (var i = 0; i < 4; i++)
        {
            var plan = depth.Plan(true, 300, PriceConstraint.Market, 0.01m, true);
            foreach (var slice in plan.Slices)
                depth.Accept(slice);
            filled += plan.Filled;
        }
        return filled;
    }
}
