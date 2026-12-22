using Meridian.Optimization;
using Meridian.Optimization.Portfolio;

namespace Meridian.Optimization.Tests;

/// <summary>
/// Whole-unit allocation. Inputs are synthetic. Optima come from hand arithmetic or exhaustive enumeration written
/// here, never from the allocator's own figures.
/// </summary>
public sealed class WholeUnitAllocatorTests
{
    private static readonly WholeUnitAllocator Allocator = new(OptimizationEngine.CreateDefault());

    private static WholeUnitAsset Asset(string id, decimal weight, decimal price) => new(id, "USD", weight, price);
    private static WholeUnitAllocationRequest Request(decimal cash, params WholeUnitAsset[] assets) => new("USD", cash, assets);
    private static decimal[] Quantities(WholeUnitPlan plan) => [.. plan.Lines.Select(static l => l.FinalQuantity)];
    private static WholeUnitPlan Solved(WholeUnitAllocationResult result)
    {
        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        return result.Plan!;
    }

    [Fact]
    public void HandCheckedAllocation_BeatsRoundingAndGreedy()
    {
        // 1,000 split 50/50 between prices 300 and 240. Values off target (A, B, leftover cash):
        //   A1 B2: 200 + 20 + 220 = 440    A2 B1: 100 + 260 + 160 = 520    A1 B1: 200 + 260 + 460 = 920
        //   A0 B4: 500 + 460 + 40 = 1000   A2 B0, A3 B0, A0 B2 and A0 B3 are worse than 440.
        var result = Allocator.Allocate(Request(1000m, Asset("A", 0.5m, 300m), Asset("B", 0.5m, 240m)));

        var plan = Solved(result);
        Quantities(plan).Should().Equal(1m, 2m);
        plan.PurchaseCost.Should().Be(780m);
        plan.EndingCash.Should().Be(220m);
        plan.TrackingCost.Should().Be(440m);
        result.Optimization.Solver!.Name.Should().Be("HiGHS");
        result.ModelVersion.Should().Be("whole-unit-allocation-v1");

        // With 80 / 20 at 300 and 90: rounding down buys A2 B2 (deviation 200 + 20 + 220 = 440). Greedy adds B, then B again
        // (A2 B4: 200 + 160 + 40 = 400). Buying A3 B1 leaves 10 in cash: 100 + 110 + 10 = 220.
        var improved = Allocator.Allocate(Request(1000m, Asset("A", 0.8m, 300m), Asset("B", 0.2m, 90m)));
        Quantities(Solved(improved)).Should().Equal(3m, 1m);
        improved.Plan!.TrackingCost.Should().Be(220m);
        improved.Comparison.Single(static m => m.Method == WholeUnitAllocator.RoundDownMethod).TrackingCost.Should().Be(440m);
        improved.Comparison.Single(static m => m.Method == WholeUnitAllocator.GreedyMethod).TrackingCost.Should().BeGreaterThan(220m);
    }

    [Fact]
    public void SeededSmallProblems_MatchExhaustiveEnumeration()
    {
        var random = new Random(20261222);
        for (var i = 0; i < 400; i++)
        {
            decimal Price() => random.Next(900, 30_000) / 100m;
            var weights = new[] { random.Next(5, 40) / 100m, random.Next(5, 35) / 100m, random.Next(0, 25) / 100m };
            var assets = weights.Select((w, k) => Asset($"S{k}", w, Price()) with
            {
                FeePerUnit = random.Next(0, 50) / 100m,
                FeeRate = random.Next(0, 30) / 10_000m,
                Multiplier = k == 2 ? 2m : 1m,
                CurrentQuantity = random.Next(0, 4),
                MaxQuantity = random.Next(3) == 0 ? 6m : null,
            }).ToArray();
            var request = Request(random.Next(20_000, 120_000) / 100m, assets) with
            {
                MinimumCash = random.Next(4) == 0 ? random.Next(200, 1500) : random.Next(0, 80),
                AllowSales = random.Next(2) == 0,
            };
            request = request with { SaleProceedsFundPurchases = request.AllowSales && random.Next(2) == 0 };

            var best = Enumerate(request);
            var result = Allocator.Allocate(request);
            if (best is null)
            {
                result.Status.Should().Be(OptimizationStatus.Infeasible, $"case {i}");
                continue;
            }
            Solved(result).TrackingCost.Should().BeApproximately(best.Value, 0.0001m, $"case {i}");
            result.Plan!.Breaches.Should().BeEmpty();
        }
    }

    /// <summary>Brute force over final quantities, with the financial rules restated from the contract.</summary>
    private static decimal? Enumerate(WholeUnitAllocationRequest r)
    {
        var a = r.Assets;
        var value = r.AvailableCash + a.Sum(static x => x.CurrentQuantity * x.Price * x.Multiplier);
        var cashTarget = value * (1m - a.Sum(static x => x.TargetWeight));
        decimal? best = null;
        int Top(WholeUnitAsset x) => (int)(x.MaxQuantity ?? (x.CurrentQuantity + decimal.Floor(value / (x.Price * x.Multiplier))));
        for (var q0 = 0; q0 <= Top(a[0]); q0++)
            for (var q1 = 0; q1 <= Top(a[1]); q1++)
                for (var q2 = 0; q2 <= Top(a[2]); q2++)
                {
                    decimal[] q = [q0, q1, q2];
                    decimal bought = 0m, sold = 0m, off = 0m, fees = 0m;
                    var allowed = true;
                    for (var k = 0; k < 3; k++)
                    {
                        var units = q[k] - a[k].CurrentQuantity;
                        var gross = Math.Abs(units) * a[k].Price * a[k].Multiplier;
                        var fee = Math.Abs(units) * a[k].FeePerUnit + gross * a[k].FeeRate;
                        fees += fee;
                        allowed &= units >= 0m || r.AllowSales;
                        if (units > 0m)
                            bought += gross + fee;
                        else
                            sold += gross - fee;
                        off += Math.Abs(q[k] * a[k].Price * a[k].Multiplier - a[k].TargetWeight * value);
                    }
                    var cash = r.AvailableCash - bought + sold;
                    allowed &= cash >= r.MinimumCash && (r.SaleProceedsFundPurchases || bought <= Math.Max(0m, r.AvailableCash - r.MinimumCash));
                    off += Math.Abs(cash + fees - cashTarget) + fees;
                    if (allowed && (best is null || off < best))
                        best = off;
                }
        return best;
    }

    [Fact]
    public void Fees_AreCountedBeforeAPurchaseIsCalledAffordable()
    {
        // Ten shares at 100 cost exactly 1,000; a one-cent unit fee makes the tenth unaffordable.
        Quantities(Solved(Allocator.Allocate(Request(1000m, Asset("A", 1m, 100m))))).Should().Equal(10m);
        var plan = Solved(Allocator.Allocate(Request(1000m, Asset("A", 1m, 100m) with { FeePerUnit = 0.01m })));
        Quantities(plan).Should().Equal(9m);
        plan.Fees.Should().Be(0.09m);
        plan.EndingCash.Should().Be(99.91m);
    }

    [Fact]
    public void SpareCash_IsNeverSpentOnFeesByTradingAnAssetAgainstItself()
    {
        // A is exactly on target and 500 is meant to be cash but 1,500 is held: B cannot be bought (limit 0), so nothing helps.
        // If fees counted toward the cash target, selling and rebuying A would look like progress.
        var plan = Solved(Allocator.Allocate(Request(1500m,
            Asset("A", 0.4m, 100m) with { CurrentQuantity = 10m, FeePerUnit = 5m },
            Asset("B", 0.4m, 100m) with { MaxQuantity = 0m }) with
        { AllowSales = true, SaleProceedsFundPurchases = true }));

        plan.Lines[0].TradeQuantity.Should().Be(0m);
        plan.Fees.Should().Be(0m);
        plan.TrackingCost.Should().Be(2000m);
    }

    [Fact]
    public void MultipliersIncrementsAndWeightsBelowOne_KeepTheirMeaning()
    {
        // A per-100 bond price of 98 on 1,000-face increments costs 980 each. 40% of 10,000 is 4,000: four cost 3,920.
        // 0.25-share increments at 50 cost 12.50. 30% is 3,000: exactly 60 shares. The other 30% stays in cash.
        var plan = Solved(Allocator.Allocate(Request(10_000m,
            Asset("BOND", 0.4m, 98m) with { Multiplier = 0.01m, QuantityIncrement = 1000m },
            Asset("ETF", 0.3m, 50m) with { QuantityIncrement = 0.25m })));

        plan.TargetCash.Should().Be(3000m);
        plan.Lines[0].FinalQuantity.Should().Be(4000m);
        // Spending the bond's unused 80 on ETF or leaving it in cash deviates equally, so only the total is unique.
        plan.TrackingCost.Should().Be(160m);
        (plan.Lines[1].FinalQuantity % 0.25m).Should().Be(0m);
        plan.EndingCash.Should().Be(10_000m - plan.PurchaseCost);
    }

    [Fact]
    public void ExistingHoldings_AreSoldOnlyWhenAllowed_AndProceedsWaitForPermission()
    {
        // 20 A at 100 and 100 cash is 2,100 in total; 50/50 targets 1,050 each.
        var request = Request(100m, Asset("A", 0.5m, 100m) with { CurrentQuantity = 20m }, Asset("B", 0.5m, 50m));

        var buyOnly = Solved(Allocator.Allocate(request));
        Quantities(buyOnly).Should().Equal(20m, 2m);
        buyOnly.SaleProceeds.Should().Be(0m);

        var unfunded = Solved(Allocator.Allocate(request with { AllowSales = true }));
        unfunded.Lines[1].FinalQuantity.Should().BeLessThanOrEqualTo(2m, "only the 100 already in cash may be spent");
        unfunded.PurchaseCost.Should().BeLessThanOrEqualTo(100m);

        var funded = Solved(Allocator.Allocate(request with { AllowSales = true, SaleProceedsFundPurchases = true }));
        funded.Lines[1].FinalQuantity.Should().BeGreaterThanOrEqualTo(20m);
        funded.TrackingCost.Should().Be(100m, "A at 1,000 or 1,100 with B at 1,050 leaves 50 on A and 50 in cash or on B");
    }

    [Fact]
    public void ImpossibleMinimumsAndReserves_AreInfeasible_NotPartlyFilled()
    {
        var minimum = Allocator.Allocate(Request(1000m, Asset("A", 1m, 300m) with { MinQuantity = 4m }));
        minimum.Status.Should().Be(OptimizationStatus.Infeasible);
        minimum.Plan.Should().BeNull();
        minimum.Comparison.Should().HaveCount(2).And.OnlyContain(static m => m.Breaches.Count > 0);
        minimum.Diagnostics.Should().Contain(static d => d.Contains("Relax a limit"));

        Allocator.Allocate(Request(1000m, Asset("A", 1m, 300m)) with { MinimumCash = 1001m }).Status.Should().Be(OptimizationStatus.Infeasible);
        Quantities(Solved(Allocator.Allocate(Request(1000m, Asset("A", 1m, 300m)) with { MinimumCash = 200m }))).Should().Equal(2m);
    }

    [Fact]
    public void ReserveAboveCash_IsRestoredBySales()
    {
        // 100 cash and 10 A at 100 with a 200 reserve: 80% of 1,100 is 880, so selling one leaves A at 900 and cash at 200.
        var result = Allocator.Allocate(Request(100m, Asset("A", 0.8m, 100m) with { CurrentQuantity = 10m }) with { MinimumCash = 200m, AllowSales = true });

        var plan = Solved(result);
        plan.Lines[0].FinalQuantity.Should().Be(9m);
        plan.EndingCash.Should().Be(200m);
        result.Comparison.Should().OnlyContain(static m => m.Breaches.Count == 0);
    }

    [Fact]
    public void NearlyWholeSolverQuantities_DoNotHideAFeasiblePlan()
    {
        // B costs 40 cents more than half the cash, so 0.9999992 of it fits beside A and is integral to within 1e-6.
        // Only one whole lot of either is affordable.
        var plan = Solved(Allocator.Allocate(Request(1_000_000m, Asset("A", 0.5m, 500_000m), Asset("B", 0.5m, 500_000.40m))));

        plan.Lines.Sum(static l => l.FinalQuantity).Should().Be(1m);
        plan.EndingCash.Should().BeGreaterThanOrEqualTo(0m);
    }

    [Fact]
    public void FineIncrementsAndSentinelLimits_AreUsable()
    {
        var coin = Asset("BTC", 1m, 100_000m) with { QuantityIncrement = 0.00000001m };
        Solved(Allocator.Allocate(Request(1_100_000m, coin with { MaxQuantity = 0.5m }))).Lines[0].FinalQuantity.Should().Be(0.5m);
        Solved(Allocator.Allocate(Request(1000m, Asset("A", 1m, 10m) with { QuantityIncrement = 0.01m, MaxQuantity = decimal.MaxValue })))
            .Lines[0].FinalQuantity.Should().Be(100m);
        Solved(Allocator.Allocate(Request(0m, Asset("A", 1m, 10m) with { CurrentQuantity = 9m, MaxQuantity = 4m }) with { AllowSales = true }))
            .Lines[0].FinalQuantity.Should().Be(4m);
    }

    [Fact]
    public void LimitsWithNoWholeIncrementBetweenThem_AreInfeasible()
    {
        var result = Allocator.Allocate(Request(100_000m, Asset("A", 1m, 10m) with { QuantityIncrement = 100m, MinQuantity = 50m, MaxQuantity = 60m }));

        result.Status.Should().Be(OptimizationStatus.Infeasible);
        result.Diagnostics.Should().Contain(static d => d.Contains("'A'") && d.Contains("whole increment"));
    }

    [Fact]
    public void ExtremeInput_IsRefusedWithoutThrowing()
    {
        var a = Asset("A", 0.5m, 10m);
        WholeUnitAllocationRequest[] requests =
        [
            Request(100m, a, null!),
            Request(100m, a with { Price = 1e-10m, Multiplier = 1e-10m, QuantityIncrement = 1e-10m }),
            Request(100m, a with { CurrentQuantity = 100m, TargetWeight = 0m, FeePerUnit = 1e28m }) with { AllowSales = true },
            Request(100m, a with { MinQuantity = decimal.MaxValue, QuantityIncrement = 0.01m }),
            Request(105m, a) with { MonetaryTolerance = decimal.MaxValue },
        ];
        foreach (var request in requests)
        {
            var result = Allocator.Allocate(request);
            result.Status.Should().Be(OptimizationStatus.InvalidProblem);
            result.Diagnostics.Should().NotBeEmpty();
        }
    }

    [Fact]
    public void InvalidRequests_AreRefusedWithReasonsBeforeTheSolverRuns()
    {
        void Refused(WholeUnitAllocationRequest request, string reason)
        {
            var result = Allocator.Allocate(request);
            result.Status.Should().Be(OptimizationStatus.InvalidProblem);
            result.IsUsable.Should().BeFalse();
            result.Diagnostics.Should().Contain(d => d.Contains(reason));
            result.Optimization.Solver.Should().BeNull();
        }

        var a = Asset("A", 0.6m, 10m);
        Refused(Request(100m, a with { Currency = "EUR" }), "is in EUR, not USD");
        Refused(Request(100m, a, Asset("B", 0.5m, 10m)), "not rescaled");
        Refused(Request(100m, a, a), "more than once");
        Refused(Request(100m, a with { TargetWeight = -0.1m }), "long-only");
        Refused(Request(100m, a with { Price = 0m }), "positive price");
        Refused(Request(100m, a with { CurrentQuantity = -1m }), "held short");
        Refused(Request(100m, a with { MinQuantity = 5m, MaxQuantity = 4m }), "contradictory");
        Refused(Request(100m, a) with { SaleProceedsFundPurchases = true }, "sales are not allowed");
        Refused(Request(0m, a), "must be positive");
        Refused(Request(100m), "At least one");
        Refused(Request(100m, a with { Price = decimal.MaxValue, CurrentQuantity = 2m }), "decimal range");
        Refused(Request(1_000_000_000m, a with { Price = 0.0001m }), "larger quantity increment");
    }

    [Fact]
    public void WeightsFromAnUpstreamSolver_AreAcceptedWithinTolerance()
    {
        var plan = Solved(Allocator.Allocate(Request(1000m, Asset("A", 1.0000000001m, 100m), Asset("B", -0.0000000001m, 100m))));
        Quantities(plan).Should().Equal(10m, 0m);
    }

    [Theory]
    [InlineData(11, "Ending cash")]   // overspends
    [InlineData(1, "dominated")]      // affordable, but far worse than rounding down
    public void BadSolverQuantities_AreWithheld(int lots, string reason)
    {
        var result = new WholeUnitAllocator(new OptimizationEngine(new StubBackend(lots))).Allocate(Request(1000m, Asset("A", 1m, 100m)));

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        if (lots == 1)
            result.Diagnostics.Should().Contain(d => d.Contains(reason));
        result.Comparison.Should().OnlyContain(static m => m.TrackingCost == 0m);
    }

    [Fact]
    public void UnavailableSolverAndCancellation_LeaveTheSimpleMethodsReadable()
    {
        var request = Request(1000m, Asset("A", 1m, 300m));
        var unavailable = new WholeUnitAllocator(new OptimizationEngine(new StubBackend(null))).Allocate(request);
        unavailable.Status.Should().Be(OptimizationStatus.SolverUnavailable);
        unavailable.Plan.Should().BeNull();
        Quantities(unavailable.Comparison[0]).Should().Equal(3m);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Allocator.Allocate(request, cancellationToken: cancelled.Token).Status.Should().Be(OptimizationStatus.Cancelled);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(60)]
    public void RealisticSizes_FinishWithinTheTimeLimit(int count)
    {
        var random = new Random(7);
        var raw = Enumerable.Range(0, count).Select(_ => random.Next(1, 100)).ToArray();
        var assets = raw.Select((w, i) => Asset($"S{i}", decimal.Round(w * 0.98m / raw.Sum(), 6), random.Next(500, 60_000) / 100m) with { FeePerUnit = 0.005m }).ToArray();
        var result = Allocator.Allocate(Request(1_000_000m, assets));
        Solved(result).TrackingCost.Should().BeLessThanOrEqualTo(result.Comparison[1].TrackingCost + 0.01m);
    }

    private sealed class StubBackend(int? lots) : IOptimizationBackend
    {
        public SolverIdentity Identify() => lots is null
            ? throw new DllNotFoundException("highs")
            : new("stub", "0", null, "stub", "0", "none", "none", "none");

        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances)
        {
            double[] x = [lots!.Value, 0, Math.Abs(1000d - 100d * lots.Value), Math.Abs(1000d - 100d * lots.Value)];
            return new(BackendTermination.Optimal, x, problem.EvaluateObjective(x), "kOptimal", 0);
        }
    }
}
