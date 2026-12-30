using Meridian.Backtesting.Metrics;
using Meridian.Backtesting.StrategyBuilder;

namespace Meridian.Backtesting.Tests.StrategyBuilder;

public sealed partial class StrategyStudyTests
{
    private static readonly DateOnly Start = new(2025, 1, 1);

    // Synthetic account closes. The existing metrics engine constructs the same result
    // shape as a completed native replay. Expected effects below use independent cash arithmetic.
    private static StrategyStudyRun Run(string id, decimal[] pnl, decimal fee = 0, long quantity = 0,
        decimal? decision = 100m, decimal margin = 0, decimal rebate = 0, decimal interest = 0)
    {
        var end = Start.AddDays(pnl.Length - 1);
        var request = new BacktestRequest(Start, end, ["SYN"], InitialCash: 1000m);
        var closes = new List<PortfolioSnapshot>();
        var at = new DateTimeOffset(Start.ToDateTime(new TimeOnly(18, 0)), TimeSpan.Zero);
        var order = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var fills = new List<FillEvent>();
        var flows = new List<CashFlowEntry>();
        if (quantity != 0)
        {
            fills.Add(new(Guid.Parse("10000000-0000-0000-0000-000000000002"), order, "SYN",
                quantity, 101m, fee, at)
            { DecisionPrice = decision });
            flows.Add(new TradeCashFlow(at, -quantity * 101m, "SYN", quantity, 101m));
            if (fee > 0)
                flows.Add(new CommissionCashFlow(at, -fee, "SYN", order));
        }
        if (margin != 0)
            flows.Add(new MarginInterestCashFlow(at, -margin, -500, .05));
        if (rebate != 0)
            flows.Add(new ShortRebateCashFlow(at, rebate, "SYN", 10, .04));
        if (interest != 0)
            flows.Add(new CashInterestCashFlow(at, interest, .02));

        var previous = request.InitialCash;
        for (var i = 0; i < pnl.Length; i++)
        {
            var equity = request.InitialCash + pnl[i];
            closes.Add(new PortfolioSnapshot(at.AddDays(i), Start.AddDays(i), equity, 0, 0, 0, equity,
                (equity - previous) / previous, new Dictionary<string, Position>(),
                new Dictionary<string, FinancialAccountSnapshot>(), i == 0 ? flows : [])
            { FunctionalCurrency = "USD" });
            previous = equity;
        }

        var metrics = BacktestMetricsEngine.Compute(closes, flows, fills, request);
        var metadata = new BacktestEngineMetadata("MeridianNative")
        {
            InputCoverage = new(1, [new("SYN", "Complete", "Synthetic", pnl.Length, pnl.Length, [])],
                [new("test-v1", "fixture", "synthetic", "SYN", "Daily")])
        };
        var result = new BacktestResult(request, new HashSet<string> { "SYN" }, closes, flows, fills,
            metrics, new BacktestLedger(), TimeSpan.Zero, pnl.Length, EngineMetadata: metadata);
        return new(id, "synthetic-release", "fixed-except-factors", "USD", result);
    }

    [Fact]
    public void TwoFactorsReconstructTheInteractionAndSplitItEqually()
    {
        var report = StrategyStudy.Attribute(["selection", "rules"],
        [
            new(Run("both", [10, 50], 3, 2, margin: 2, rebate: 1, interest: .5m), ["rules", "selection"]),
            new(Run("rules", [5, 16]), ["rules"]),
            new(Run("off", [0, 10]), []),
            new(Run("selection", [3, 26]), ["selection"])
        ]);
        // 50 - 26 - 16 + 10 = 18 interaction. Direct effects 16 and 6, nine extra each.
        Assert.Equal([10m, 16m, 6m, 18m], report.Coalitions.Select(c => c.Increment.Net));
        Assert.Equal([25m, 15m], report.Shares.Select(c => c.Shapley.Net));
        Assert.Equal([.025m, .015m], report.Shares.Select(c => c.ReturnContribution));
        Assert.Equal(.04m, report.ReturnChange);
        Assert.Equal(0, report.Residual.Net);
        var full = report.Coalitions[^1].Outcome;
        Assert.Equal(53.5m, full.Pnl.Trading);
        Assert.Equal(-3m, full.Pnl.Commissions);
        Assert.Equal(-.5m, full.Pnl.Funding);
        Assert.Equal(-2m, full.Pnl.ExecutionPrice);
        Assert.Equal(-5m, full.Pnl.Execution);
        Assert.Equal(55.5m, full.Pnl.BeforeExecution);
        Assert.Equal(50m, full.Pnl.BeforeExecution + full.Pnl.Execution + full.Pnl.Funding);
        Assert.Equal(1, full.DecisionPricedFills);
        Assert.Equal(report.Change.Net, report.Shares.Sum(s => s.Shapley.Net));
    }

    [Fact]
    public void ThreeFactorSharesAgreeWithAllSixMarginalOrderings()
    {
        string[] names = ["selection", "market", "funding rule"];
        decimal[] outcomes = [10, 12, 11, 22, 15, 23, 28, 46];
        var tape = outcomes.Select((value, mask) => new StrategyCounterfactual(Run($"run{mask}", [0, value]),
            names.Where((_, i) => (mask & (1 << i)) != 0).ToArray())).ToArray();
        var report = StrategyStudy.Attribute(names, tape.Reverse().ToArray());
        var expected = new decimal[3];
        int[][] permutations = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];
        foreach (var sequence in permutations)
        {
            var mask = 0;
            foreach (var factor in sequence)
            {
                var next = mask | (1 << factor);
                expected[factor] += outcomes[next] - outcomes[mask];
                mask = next;
            }
        }
        var reordered = StrategyStudy.Attribute(["market", "funding rule", "selection"], tape);
        for (var i = 0; i < names.Length; i++)
        {
            Assert.Equal(expected[i] / 6, report.Shares[i].Shapley.Net, 20);
            Assert.Equal(report.Shares[i].Shapley.Net, reordered.Shares.Single(s => s.Factor == names[i]).Shapley.Net, 20);
        }
        Assert.Equal(36m, report.Shares.Sum(s => s.Shapley.Net) + report.Residual.Net);
        Assert.Equal(46m, report.Coalitions.Sum(c => c.Increment.Net));
    }

    [Fact]
    public void MissingDecisionPricesLeaveExecutionUnknownWithoutErasingNetOutcome()
    {
        var study = StrategyStudy.Attribute(["selection"],
            [new(Run("off", [1, 2]), []), new(Run("on", [1, 5], 1, 1, null), ["selection"])]);
        Assert.Equal(3m, study.Change.Net);
        Assert.Null(study.Change.Execution);
        Assert.Null(Assert.Single(study.Shares).Shapley.BeforeExecution);
        Assert.Equal(0, study.Coalitions[1].Outcome.DecisionPricedFills);
        Assert.Equal(1, study.Coalitions[1].Outcome.Fills);
    }

    [Fact]
    public void NoSubsetIsImputedOrCountedTwice()
    {
        var off = new StrategyCounterfactual(Run("off", [0, 1]), []);
        var on = new StrategyCounterfactual(Run("on", [0, 2]), ["x"]);
        Assert.Throws<ArgumentException>(() => StrategyStudy.Attribute(["x", "y"], [off, on]));
        Assert.Throws<ArgumentException>(() => StrategyStudy.Attribute(["x"], [off, off]));
        Assert.Throws<ArgumentException>(() => StrategyStudy.Attribute(["x"], [off, on with { EnabledFactors = ["x", "x"] }]));
        Assert.Throws<ArgumentException>(() => StrategyStudy.Attribute(["y"], [off, on]));
        Assert.Throws<ArgumentException>(() => StrategyStudy.Attribute(["x", "X"], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => StrategyStudy.Attribute(new string[11], []));
        Assert.Throws<ArgumentException>(() => StrategyStudy.Attribute(["x"], [off, on with { Run = off.Run }]));
        Assert.Throws<OperationCanceledException>(() => StrategyStudy.Attribute(["x"], [off, on], new(true)));
    }
}
