using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.AdvancedCarry;

namespace Meridian.Backtesting.Tests;

public sealed class ExecutionOptimizerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly ExecutionControls Limits = new(10, 400, 0.1m, TimeSpan.FromSeconds(5));

    private static ExecutionPlan Plan(long size = 250) => new("XYZ", CarryExecutionAlgorithm.Twap,
        4 * size, Enumerable.Range(0, 4).Select(i => new ExecutionSlice(Now.AddMinutes(i), size, 100, Math.Abs(size))).ToArray(), "");

    private static ExecutionObservation Observe(params ExecutionForecast[] forecasts) =>
        new(Now, Now, Now.AddMinutes(4), 0, 0, forecasts);

    private static ExecutionForecast[] Market() => Enumerable.Range(0, 4)
        .Select(i => new ExecutionForecast(Now.AddMinutes(i), 4000, 400, 100, 1, 0.01m)).ToArray();

    [Theory]
    [InlineData(CarryExecutionAlgorithm.Twap)]
    [InlineData(CarryExecutionAlgorithm.Vwap)]
    [InlineData(CarryExecutionAlgorithm.Pov)]
    public void ConstantCostTracksFeasibleReference(CarryExecutionAlgorithm algorithm)
    {
        var plan = Plan() with { Algorithm = algorithm };
        var proposal = ExecutionOptimizer.Replan(plan, Observe(Market()), Limits);
        Assert.Equal(ExecutionOptimizationStatus.Optimized, proposal.Status);
        Assert.Equal(plan.Slices.Select(x => x.Quantity), proposal.ProjectedQuantities);
        Assert.Equal(plan.Slices[0], proposal.Next);
    }

    [Fact]
    public void ShockThenConfirmedPartial_ReplansOnlyResidual()
    {
        var market = Market();
        market[0] = market[0] with { MarketVolume = 1050 };
        var initial = ExecutionOptimizer.Replan(Plan(), Observe(market), Limits);
        Assert.Equal(new long[] { 100, 300, 300, 300 }, initial.ProjectedQuantities);
        var now = Now.AddMinutes(1);
        var update = Observe(market[1..]) with { FirstInterval = 1, ConfirmedFilled = 70, Now = now, ObservedAt = now };
        var revised = ExecutionOptimizer.Replan(Plan(), update, Limits);
        Assert.Equal(310, revised.Next!.Quantity);
        Assert.Equal(930, revised.ProjectedQuantities.Sum());
        Assert.Equal(now, revised.Next.PlannedAt);
    }

    [Fact]
    public void PriceAndSpreadAreSideAwareAndRespectLots()
    {
        var market = Market();
        market[0] = market[0] with { ExecutablePrice = 99 };
        var sell = ExecutionOptimizer.Replan(Plan(-250), Observe(market), Limits);
        Assert.Null(sell.Next);
        Assert.Equal(-1000, sell.ProjectedQuantities.Sum());
        Assert.All(sell.ProjectedQuantities, q => Assert.True(q is >= -400 and <= 0 && q % 10 == 0));
        market[0] = market[0] with { LinearCost = 100 };
        Assert.Null(ExecutionOptimizer.Replan(Plan(), Observe(market), Limits).Next);
        market[0] = market[0] with { ExecutablePrice = 101, LinearCost = 1 };
        Assert.Null(ExecutionOptimizer.Replan(Plan(), Observe(market), Limits).Next);
    }

    [Fact]
    public void OnlyExactAuthorizedFeasibleReferenceCanFallBack()
    {
        var limits = Limits with { MaxIterations = 0 };
        var market = Market();
        Assert.Equal(ExecutionOptimizationStatus.SolverLimit, ExecutionOptimizer.Replan(Plan(), Observe(market), limits).Status);
        limits = limits with { AllowReferenceFallback = true };
        Assert.Equal(ExecutionOptimizationStatus.ReferenceFallback, ExecutionOptimizer.Replan(Plan(), Observe(market), limits).Status);
        market[0] = market[0] with { Available = 100 };
        Assert.Null(ExecutionOptimizer.Replan(Plan(), Observe(market), limits).Next);
        market[1] = market[1] with { Available = 0 };
        Assert.Equal(ExecutionOptimizationStatus.Infeasible, ExecutionOptimizer.Replan(Plan(), Observe(market), limits).Status);
    }

    [Fact]
    public void DisplayDoesNotExceedReferenceOrBreakLotGrid()
    {
        var proposal = ExecutionOptimizer.Replan(Plan(25), Observe(Market()), Limits with { InventoryRisk = 1 });
        Assert.Equal(20, proposal.Next!.DisplayQuantity);
        Assert.True(proposal.Next.Quantity > 25);
    }

    [Fact]
    public void HoldsCannotReleaseChildren()
    {
        var state = Observe(Market());
        Check(state with { ObservedAt = Now.AddSeconds(-6) }, ExecutionOptimizationStatus.Stale);
        Check(state with { ObservedAt = Now.AddSeconds(1) }, ExecutionOptimizationStatus.Stale);
        Check(state with { ExpiresAt = Now }, ExecutionOptimizationStatus.Expired);
        Check(state with { Stopped = true }, ExecutionOptimizationStatus.Stopped);
        Check(state with { HasUnresolvedChild = true }, ExecutionOptimizationStatus.Pending);
        Check(state with { ConfirmedFilled = 1000 }, ExecutionOptimizationStatus.Complete);
        Check(state with { ConfirmedFilled = 5 }, ExecutionOptimizationStatus.Infeasible);
        Check(state with { Now = Now.AddSeconds(-1), ObservedAt = Now.AddSeconds(-1) }, ExecutionOptimizationStatus.Optimized);

        void Check(ExecutionObservation observation, ExecutionOptimizationStatus expected)
        {
            var result = ExecutionOptimizer.Replan(Plan(), observation, Limits);
            Assert.Equal(expected, result.Status);
            Assert.Null(result.Next);
        }
    }

    [Fact]
    public void DiscreteSolutionMatchesExhaustiveSearch()
    {
        var rng = new Random(17);
        for (var trial = 0; trial < 100; trial++)
        {
            var market = Market().Select(f => f with
            {
                Available = rng.Next(2, 6),
                LinearCost = rng.Next(20),
                Impact = rng.Next(5)
            }).ToArray();
            var controls = Limits with { Increment = 1, InventoryRisk = rng.Next(4), TrackingPenalty = rng.Next(5) };
            var result = ExecutionOptimizer.Replan(Plan(2), Observe(market), controls);
            var feasible = from a in Enumerable.Range(0, 6)
                           from b in Enumerable.Range(0, 6)
                           from c in Enumerable.Range(0, 6)
                           let u = new long[] { a, b, c, 8 - a - b - c }
                           where u.Select((q, i) => q >= 0 && q <= market[i].Available).All(x => x)
                           select Cost(u);
            Assert.Equal(ExecutionOptimizationStatus.Optimized, result.Status);
            Assert.Equal(feasible.Min(), Cost(result.ProjectedQuantities));

            decimal Cost(IReadOnlyList<long> quantities)
            {
                decimal cost = 0, inventory = 8;
                for (var i = 0; i < 4; i++)
                {
                    var q = quantities[i];
                    inventory -= q;
                    var deviation = inventory - (6 - 2 * i);
                    cost += market[i].LinearCost * q + market[i].Impact * q * q
                        + controls.InventoryRisk * inventory * inventory + controls.TrackingPenalty * deviation * deviation;
                }
                return cost;
            }
        }
    }
}
