using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Ledger;
using Meridian.FSharp.Pricing;
using Meridian.FSharp.Trading;

namespace Meridian.Tests.Performance;

/// <summary>Allocation contract for pure pricing decisions after warm-up.
/// Feed capture, evidence materialization, and fill events have separate costs.</summary>
[Collection("PerformanceSolo")]
[Trait("Category", "Performance")]
public sealed class PricingAllocationTests
{
    [Fact]
    public void ReplayAndPaperTickDecisions_AllocateNoManagedMemory()
    {
        var limit = PriceConstraint.NewLimit(100.03m);
        decimal Evaluate(int count)
        {
            var total = 0m;
            for (var i = 0; i < count; i++)
            {
                var price = (i & 1) == 0 ? 100m : 100.03m;
                total += FillPricing.Replay(true, limit, price, 0.05m).ExecutablePrice.GetValueOrDefault();
                total += FillPricing.Paper(true, limit, price, 0.05m, 99m, 101m).ExecutablePrice.GetValueOrDefault();
            }
            return total;
        }

        AssertNoAllocation(Evaluate, 300.03m);
    }

    [Fact]
    public void SelectionMatchingAndMarkChecks_AllocateNoManagedMemory()
    {
        var now = DateTimeOffset.UnixEpoch;
        var observed = now.AddSeconds(-2);
        var age = TimeSpan.FromSeconds(1);
        var values = new PaperMarketObservation { BidPrice = 99m, AskPrice = 101m, LastTradePrice = 100m };
        decimal Evaluate(int count)
        {
            var total = 0m;
            for (var i = 0; i < count; i++)
            {
                var side = (i & 1) == 0 ? OrderSide.Buy : OrderSide.Sell;
                var window = PriceFreshness.Assess(now, observed, now, age);
                var touch = values.ExplainTouch(side);
                var report = PaperOrderMatchingPolicy.Evaluate(side, OrderType.Market, null, null, false, values);
                var check = ClosingMarks.Compare(100m, touch.Price, 1m);
                if (window.UseQuote && !window.UseTrade && check.IsCompared && check.Agrees)
                    total += report.FillPrice.GetValueOrDefault();
            }
            return total;
        }

        AssertNoAllocation(Evaluate, 200m);
    }

    [Fact]
    public void BarLiquidityImpactAndReplayCosts_AllocateNoManagedMemory()
    {
        var commission = CommissionRate.NewPerUnit(0.005m);
        var stop = PriceConstraint.NewStop(100m);
        decimal Evaluate(int count)
        {
            var total = 0m;
            for (var i = 0; i < count; i++)
            {
                var (trigger, raw) = FillRules.EvaluateBar(FillOrderKind.StopMarket, true, false, true,
                    100m, null, 99m, 101m, 98m, 101m);
                var price = FillPricing.ApplySlippage(true, raw!.Value, 10m, 101m, 98m, 0m);
                var quantity = FillLiquidity.BarQuantity(50, 100, 50, 0.25m, true);
                var plan = FillLiquidity.PlanImpact(quantity, 100, 0.1m, 5);
                var last = plan.Slices - 1;
                var final = plan.PriceAt(last, true, price.ExecutablePrice!.Value, stop, 0.01m);
                if (trigger.NewlyTriggered && plan.QuantityAt(last) == 8)
                {
                    var fill = final.ExecutablePrice!.Value;
                    total += fill + TransactionCosts.ReplayCommission(quantity, fill, commission, 1m, 10m);
                }
            }
            return total;
        }

        // A 100 stop with 10 bps slippage and 5% final impact gives 105.105,
        // rounded to 105.10, plus the order minimum of 1.
        AssertNoAllocation(Evaluate, 212.20m);
    }

    [Fact]
    public void EuropeanGreeksCalibrationAndStreamingMoments_AllocateNoManagedMemory()
    {
        decimal Evaluate(int count)
        {
            var total = 0m;
            var moments = new ReturnMoments();
            for (var i = 0; i < count; i++)
            {
                var kind = (i & 1) == 0 ? OptionKind.Call : OptionKind.Put;
                var model = BlackScholes.European(new OptionSpec(kind, 100, 100, 0.05, 0.01, 0.2, 1));
                var fit = BlackScholes.ImpliedVolatility(kind, model.Price, 100, 100, 0.05, 0.01, 1, 1e-9, 100);
                moments.Add(model.Delta);
                if (model.Gamma > 0 && model.Vega > 0 && fit.Volatility is double sigma && Math.Abs(sigma - 0.2) < 1e-7)
                    total++;
            }

            var (sharpe, sortino) = moments.AnnualizedRatios(252, finiteOnly: true);
            return moments.SampleDeviation > 0 && sharpe > 0 && sortino > 0 ? total : 0m;
        }

        AssertNoAllocation(Evaluate, 2m);
    }

    private static void AssertNoAllocation(Func<int, decimal> evaluate, decimal expectedPerPair)
    {
        const int pairs = 4_096;
        Assert.Equal(expectedPerPair * pairs, evaluate(pairs * 2));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var total = evaluate(pairs * 2);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(expectedPerPair * pairs, total);
        Assert.Equal(0L, allocated);
    }
}
