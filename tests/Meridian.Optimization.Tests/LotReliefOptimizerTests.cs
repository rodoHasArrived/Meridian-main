using Meridian.Optimization;
using Meridian.Optimization.LotRelief;

namespace Meridian.Optimization.Tests;

/// <summary>
/// Tax-aware lot relief scenarios. Every lot is synthetic; expected figures are hand computed from
/// quantity × (close − cost) and the stated character rates, independently of the solver.
/// </summary>
public sealed class LotReliefOptimizerTests
{
    private static readonly DateOnly Disposal = new(2026, 12, 14);
    private static readonly LotReliefOptimizer Optimizer = new(OptimizationEngine.CreateDefault());

    // Close at 100. Character relative to 2026-12-14:
    //   A 2024-01-10 cost 40  long  (+60/unit, tax 0.15 → 9.00/unit)
    //   B 2025-03-01 cost 90  long  (+10/unit, tax 1.50/unit)
    //   C 2026-06-01 cost 120 short (−20/unit, tax −7.40/unit at 0.37)
    //   D 2026-11-01 cost 95  short (+5/unit,  tax 1.85/unit)
    private static IReadOnlyList<LotReliefCandidate> Lots() =>
    [
        new("A", new DateOnly(2024, 1, 10), 100m, 40m, "USD"),
        new("B", new DateOnly(2025, 3, 1), 100m, 90m, "USD"),
        new("C", new DateOnly(2026, 6, 1), 50m, 120m, "USD"),
        new("D", new DateOnly(2026, 11, 1), 100m, 95m, "USD"),
    ];

    private static LotReliefRequest Request(decimal quantity, IReadOnlyList<LotReliefCandidate>? lots = null) =>
        new("USD", Disposal, quantity, 100m, lots ?? Lots())
        {
            ShortTermRate = 0.37m,
            LongTermRate = 0.15m,
        };

    private static string Why(LotReliefResult result) => string.Join("; ", result.Diagnostics);

    private static decimal Relieved(LotReliefPlan plan, string lotId) =>
        plan.Slices.Where(s => s.LotId == lotId).Sum(static s => s.Quantity);

    [Fact]
    public void Unconstrained_MatchesGreedyByTaxPerUnit_AndBeatsEveryConventionalMethod()
    {
        // Without limits the problem is a knapsack with an equality; the independent oracle is
        // "relieve lots in ascending tax per unit": C (−7.40), B (1.50), D (1.85), A (9.00).
        // 200 units: C 50 (−370), B 100 (+150), D 50 (+92.50) → estimated tax −127.50.
        var result = Optimizer.Optimize(Request(200m));

        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        var plan = result.Plan!;
        Relieved(plan, "C").Should().Be(50m);
        Relieved(plan, "B").Should().Be(100m);
        Relieved(plan, "D").Should().Be(50m);
        Relieved(plan, "A").Should().Be(0m);
        plan.ShortTermGain.Should().Be(-1000m + 250m);
        plan.LongTermGain.Should().Be(1000m);
        plan.NetRealizedGain.Should().Be(250m);
        plan.EstimatedTax.Should().Be(-127.50m);
        result.Optimization.Solver!.Name.Should().Be("HiGHS");

        // FIFO: A 100 (+6000 LT), B 100 (+1000 LT) → 7000 × 0.15 = 1050.
        var fifo = result.Comparison.Single(p => p.Method == "FIFO");
        fifo.Status.Should().Be(LotReliefPlanStatus.Complete);
        fifo.EstimatedTax.Should().Be(1050m);
        // LIFO: D 100 (+500 ST), C 50 (−1000 ST), B 50 (+500 LT) → −500 × 0.37 + 500 × 0.15 = −110.
        result.Comparison.Single(p => p.Method == "LIFO").EstimatedTax.Should().Be(-110m);
        // HIFO: C 50 (−1000 ST), D 100 (+500 ST), B 50 (+500 LT) → same lots as LIFO → −110.
        result.Comparison.Single(p => p.Method == "HIFO").EstimatedTax.Should().Be(-110m);
        result.Comparison.Should().OnlyContain(p => p.EstimatedTax >= plan.EstimatedTax);
    }

    [Fact]
    public void ShortTermGainLimit_ForcesLongTermRelief_AndHoldsInDecimal()
    {
        // Harvest-free scenario: restrict the loss lot C, close 150 units, and cap short-term gain at 100.
        // Lots: B (+10 LT, 1.50/unit), D (+5 ST, 1.85/unit), A (+60 LT, 9.00/unit).
        // Unconstrained would take B 100 then D 50 (ST gain 250). With ST gain ≤ 100, D ≤ 20 units:
        // B 100 + D 20 + A 30 → tax 150 + 37 + 270 = 457.
        var request = Request(150m) with
        {
            RestrictedLotIds = ["C"],
            MaxShortTermGain = 100m,
        };

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        var plan = result.Plan!;
        Relieved(plan, "C").Should().Be(0m);
        Relieved(plan, "B").Should().Be(100m);
        Relieved(plan, "D").Should().Be(20m);
        Relieved(plan, "A").Should().Be(30m);
        plan.ShortTermGain.Should().Be(100m);
        plan.EstimatedTax.Should().Be(457m);
        // LIFO (skips C): D 100 → ST gain 500 breaches the limit and is labelled, not hidden.
        var lifo = result.Comparison.Single(p => p.Method == "LIFO");
        lifo.Status.Should().Be(LotReliefPlanStatus.ViolatesLimits);
        lifo.Notes.Should().Contain(n => n.Contains("Short-term gain 500"));
    }

    [Fact]
    public void MinimumHarvestedLoss_IsMet_OrReportedInfeasible()
    {
        // Requiring net gain ≤ −1000 needs all of C (−1000) and nothing that gains: 50 units only.
        var feasible = Optimizer.Optimize(Request(50m) with { MaxNetRealizedGain = -1000m });
        feasible.Status.Should().Be(OptimizationStatus.Optimal, Why(feasible));
        feasible.Plan!.NetRealizedGain.Should().Be(-1000m);

        // 60 units must relieve at least 10 gaining units, so a −1000 ceiling cannot hold.
        var infeasible = Optimizer.Optimize(Request(60m) with { MaxNetRealizedGain = -1000m });
        infeasible.Status.Should().Be(OptimizationStatus.Infeasible);
        infeasible.Plan.Should().BeNull();
        infeasible.IsUsable.Should().BeFalse();
        infeasible.Diagnostics.Should().Contain(d => d.Contains("gain limits cannot all hold"));
        infeasible.Comparison.Should().HaveCount(3, "an operator still sees conventional methods when no plan exists");
    }

    [Fact]
    public void InsufficientRelievableQuantity_IsInfeasible_WithAnActionableReason()
    {
        var request = Request(300m) with { RestrictedLotIds = ["A"] };

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Infeasible);
        result.Diagnostics.Should().Contain(d => d.Contains("Only 250 units are relievable"));
        result.Comparison.Should().OnlyContain(p => p.Status == LotReliefPlanStatus.InsufficientQuantity);
    }

    [Fact]
    public void UnknownCostBasis_IsNeverSelected_AndConventionalFiguresAreIncompleteNotZero()
    {
        var lots = Lots().Select(l => l.LotId == "A" ? l with { CostPerUnit = null } : l).ToList();

        var result = Optimizer.Optimize(Request(100m, lots));

        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        Relieved(result.Plan!, "A").Should().Be(0m);
        var fifo = result.Comparison.Single(p => p.Method == "FIFO");
        fifo.Status.Should().Be(LotReliefPlanStatus.Incomplete);
        fifo.EstimatedTax.Should().BeNull();
        fifo.NetRealizedGain.Should().BeNull();
        result.Comparison.Single(p => p.Method == "HIFO").Status.Should().Be(LotReliefPlanStatus.Incomplete);
        // LIFO stops before reaching A (D 100), so it remains complete.
        result.Comparison.Single(p => p.Method == "LIFO").Status.Should().Be(LotReliefPlanStatus.Complete);
    }

    [Fact]
    public void FractionalIncrement_PreservesExactDecimalQuantities()
    {
        IReadOnlyList<LotReliefCandidate> lots =
        [
            new("F1", new DateOnly(2026, 1, 5), 0.3333m, 10.25m, "USD"),
            new("F2", new DateOnly(2026, 2, 5), 1.2500m, 12.75m, "USD"),
        ];
        var request = new LotReliefRequest("USD", Disposal, 0.5000m, 11.00m, lots)
        {
            ShortTermRate = 0.37m,
            LongTermRate = 0.15m,
            QuantityIncrement = 0.0001m,
        };

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        // F2 loses 1.75/unit, F1 gains 0.75/unit: relieve 0.5 of F2 → −0.875 ST.
        Relieved(result.Plan!, "F2").Should().Be(0.5000m);
        result.Plan!.Slices.Sum(static s => s.Quantity).Should().Be(0.5000m);
        result.Plan.NetRealizedGain.Should().Be(-0.875m);
        result.Plan.EstimatedTax.Should().Be(-0.32375m);
    }

    [Fact]
    public void FractionalIncrement_TieBreakNeverOverridesTheMonetaryObjective()
    {
        // Close 100 units at 101, minimising realised gain, with a 0.0001 increment. The newer lot
        // costs 0.0005 more per unit, so relieving it realises 99.95 against 100 for the older lot.
        // An unscaled per-increment tie-break (1e-7 × 1,000,000 increments) would add 0.10 to the
        // newer lot and make the solver pick the older lot, which HIFO then dominates.
        IReadOnlyList<LotReliefCandidate> lots =
        [
            new("OLD", new DateOnly(2024, 1, 10), 100m, 100m, "USD"),
            new("NEW", new DateOnly(2025, 1, 10), 100m, 100.0005m, "USD"),
        ];
        var request = new LotReliefRequest("USD", Disposal, 100m, 101m, lots)
        {
            Objective = LotReliefObjective.MinimizeRealizedGain,
            QuantityIncrement = 0.0001m,
        };

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        Relieved(result.Plan!, "NEW").Should().Be(100m);
        Relieved(result.Plan!, "OLD").Should().Be(0m);
        result.Plan!.NetRealizedGain.Should().Be(99.95m);
    }

    [Fact]
    public void NearLimitConventionalPlan_WithinToleranceButOverTheLimit_DoesNotDominateTheOptimum()
    {
        // Close 1 unit at 200 with net gain capped at 100. The older long-term lot realises 100.001
        // (tax 15.00015) and is over the cap; only the newer short-term lot (gain 100, tax 37) is
        // feasible in the model. FIFO picks the long-term lot, which is within the default 0.005
        // tolerance and so labelled Complete, but it must not be treated as a dominating alternative.
        IReadOnlyList<LotReliefCandidate> lots =
        [
            new("LT", new DateOnly(2024, 1, 10), 1m, 99.999m, "USD"),
            new("ST", new DateOnly(2026, 6, 1), 1m, 100m, "USD"),
        ];
        var request = new LotReliefRequest("USD", Disposal, 1m, 200m, lots)
        {
            ShortTermRate = 0.37m,
            LongTermRate = 0.15m,
            MaxNetRealizedGain = 100m,
        };

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        Relieved(result.Plan!, "ST").Should().Be(1m);
        Relieved(result.Plan!, "LT").Should().Be(0m);
        result.Plan!.NetRealizedGain.Should().Be(100m);
        result.Plan.EstimatedTax.Should().Be(37m);
        var fifo = result.Comparison.Single(p => p.Method == "FIFO");
        fifo.Status.Should().Be(LotReliefPlanStatus.Complete);
        fifo.NetRealizedGain.Should().Be(100.001m);
        fifo.EstimatedTax.Should().Be(15.00015m);
    }

    [Fact]
    public void LargeNotional_IsVerifiedWithoutLosingCents()
    {
        IReadOnlyList<LotReliefCandidate> lots =
        [
            new("L1", new DateOnly(2020, 1, 2), 2_000_000m, 1_234.567m, "USD"),
            new("L2", new DateOnly(2026, 9, 1), 2_000_000m, 1_250.001m, "USD"),
        ];
        var request = new LotReliefRequest("USD", Disposal, 3_000_000m, 1_249.99m, lots)
        {
            ShortTermRate = 0.37m,
            LongTermRate = 0.15m,
        };

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        // L2 per unit −0.011 ST (tax −0.00407); L1 +15.423 LT (tax 2.31345). All of L2, 1,000,000 of L1.
        Relieved(result.Plan!, "L2").Should().Be(2_000_000m);
        Relieved(result.Plan!, "L1").Should().Be(1_000_000m);
        result.Plan!.ShortTermGain.Should().Be(-22_000m);
        result.Plan.LongTermGain.Should().Be(15_423_000m);
        result.Plan.EstimatedTax.Should().Be(-8_140m + 2_313_450m);
    }

    [Fact]
    public void HoldingPeriodBoundary_OneYearExactlyIsShortTerm()
    {
        LotReliefOptimizer.IsLongTerm(new DateOnly(2025, 12, 14), Disposal).Should().BeFalse();
        LotReliefOptimizer.IsLongTerm(new DateOnly(2025, 12, 13), Disposal).Should().BeTrue();
        // Leap day: the first anniversary of 2024-02-29 is 2025-02-28.
        LotReliefOptimizer.IsLongTerm(new DateOnly(2024, 2, 29), new DateOnly(2025, 2, 28)).Should().BeFalse();
        LotReliefOptimizer.IsLongTerm(new DateOnly(2024, 2, 29), new DateOnly(2025, 3, 1)).Should().BeTrue();
    }

    [Fact]
    public void MinimizeRealizedGain_DoesNotNeedRates_AndOmitsTaxEstimates()
    {
        var request = new LotReliefRequest("USD", Disposal, 100m, 100m, Lots())
        {
            Objective = LotReliefObjective.MinimizeRealizedGain,
        };

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        // Ascending gain per unit: C −20 (50), D +5 (50) → −1000 + 250 = −750.
        result.Plan!.NetRealizedGain.Should().Be(-750m);
        result.Plan.EstimatedTax.Should().BeNull();
        result.Comparison.Should().OnlyContain(p => p.EstimatedTax == null);
    }

    [Theory]
    [InlineData("mixed currency")]
    [InlineData("missing rates")]
    [InlineData("increment mismatch")]
    [InlineData("future lot")]
    [InlineData("duplicate lot")]
    [InlineData("unknown restricted lot")]
    [InlineData("bad rate")]
    public void InvalidRequests_AreRejectedBeforeAnySolve(string scenario)
    {
        var request = scenario switch
        {
            "mixed currency" => Request(10m, [.. Lots(), new LotReliefCandidate("E", new DateOnly(2026, 1, 1), 10m, 50m, "EUR")]),
            "missing rates" => Request(10m) with { ShortTermRate = null },
            "increment mismatch" => Request(10.5m),
            "future lot" => Request(10m, [.. Lots(), new LotReliefCandidate("E", new DateOnly(2027, 1, 1), 10m, 50m, "USD")]),
            "duplicate lot" => Request(10m, [.. Lots(), Lots()[0]]),
            "unknown restricted lot" => Request(10m) with { RestrictedLotIds = ["Z"] },
            "bad rate" => Request(10m) with { LongTermRate = 1.5m },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.InvalidProblem);
        result.Plan.Should().BeNull();
        result.Optimization.Solver.Should().BeNull("validation runs before the solver is touched");
    }

    [Fact]
    public void UnavailableSolver_ReportsSolverUnavailable_AndStillComparesMethods()
    {
        var result = new LotReliefOptimizer(new OptimizationEngine(new MissingRuntimeBackend())).Optimize(Request(100m));

        result.Status.Should().Be(OptimizationStatus.SolverUnavailable);
        result.Plan.Should().BeNull();
        result.Comparison.Single(p => p.Method == "FIFO").EstimatedTax.Should().Be(900m);
    }

    [Fact]
    public void DefectiveSolver_ProposalDominatedByFifo_IsRejected()
    {
        // A backend that claims FIFO-inverse optimality with a self-consistent objective passes the
        // generic row checks, but decimal dominance against complete conventional methods catches it.
        var result = new LotReliefOptimizer(new OptimizationEngine(new WorstLotBackend())).Optimize(Request(100m));

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        result.Diagnostics.Should().Contain(d => d.Contains("dominated"));
    }

    [Fact]
    public void Cancellation_BeforeSolve_IsReportedExplicitly()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = Optimizer.Optimize(Request(100m), cancellationToken: cts.Token);

        result.Status.Should().Be(OptimizationStatus.Cancelled);
        result.Plan.Should().BeNull();
    }

    [Fact]
    public void RandomizedLots_OptimizedTaxNeverExceedsAnyCompleteMethod()
    {
        // Seeded differential check: the greedy ascending-tax oracle is optimal without limits.
        var random = new Random(20261214);
        for (var trial = 0; trial < 25; trial++)
        {
            var lots = Enumerable.Range(0, random.Next(2, 9))
                .Select(i => new LotReliefCandidate($"R{i}", Disposal.AddDays(-random.Next(1, 900)),
                    random.Next(1, 500), Math.Round((decimal)(random.NextDouble() * 200 + 1), 2), "USD"))
                .ToList();
            var total = lots.Sum(static l => l.Quantity);
            var quantity = (decimal)random.Next(1, (int)total + 1);
            var request = new LotReliefRequest("USD", Disposal, quantity, 100m, lots) { ShortTermRate = 0.37m, LongTermRate = 0.15m };

            var result = Optimizer.Optimize(request);

            result.Status.Should().Be(OptimizationStatus.Optimal, $"trial {trial}: {Why(result)}");
            var oracle = GreedyTax(request);
            result.Plan!.EstimatedTax.Should().BeApproximately(oracle, 0.005m, $"trial {trial}");
            result.Comparison.Where(p => p.Status == LotReliefPlanStatus.Complete)
                .Should().OnlyContain(p => p.EstimatedTax >= result.Plan.EstimatedTax - 0.005m);
        }
    }

    private static decimal GreedyTax(LotReliefRequest request)
    {
        var remaining = request.QuantityToClose;
        var tax = 0m;
        foreach (var lot in request.Lots.OrderBy(l => (request.ClosePricePerUnit - l.CostPerUnit!.Value)
                     * (LotReliefOptimizer.IsLongTerm(l.OpenedOn, request.DisposalDate) ? request.LongTermRate!.Value : request.ShortTermRate!.Value)))
        {
            var take = Math.Min(remaining, lot.Quantity);
            var rate = LotReliefOptimizer.IsLongTerm(lot.OpenedOn, request.DisposalDate) ? request.LongTermRate!.Value : request.ShortTermRate!.Value;
            tax += take * (request.ClosePricePerUnit - lot.CostPerUnit!.Value) * rate;
            remaining -= take;
            if (remaining == 0m)
                break;
        }
        return tax;
    }

    private sealed class MissingRuntimeBackend : IOptimizationBackend
    {
        public SolverIdentity Identify() => throw new DllNotFoundException("highs");
        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances) => throw new DllNotFoundException("highs");
    }

    /// <summary>Relieves lots in opening order (FIFO) but labels the result optimal.</summary>
    private sealed class WorstLotBackend : IOptimizationBackend
    {
        public SolverIdentity Identify() => new("Defective", "0", null, "test", "0", "MIT", "none", "none");

        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances)
        {
            // Variable 0 is lot A (oldest, highest tax); the request needs 100 units.
            var values = new double[problem.Variables.Count];
            values[0] = 100;
            return new BackendRun(BackendTermination.Optimal, values, problem.EvaluateObjective(values), "Optimal", 1);
        }
    }
}
