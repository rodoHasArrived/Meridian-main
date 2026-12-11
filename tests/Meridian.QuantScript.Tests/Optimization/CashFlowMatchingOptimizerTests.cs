using Meridian.Optimization;
using Meridian.Optimization.CashFlowMatching;

namespace Meridian.QuantScript.Tests.Optimization;

/// <summary>
/// Cash-flow matching (dedicated portfolio) scenarios with hand-computed expectations. All
/// instruments are synthetic; prices and flows are per unit in USD.
/// </summary>
public sealed class CashFlowMatchingOptimizerTests
{
    private static readonly DateOnly D1 = new(2027, 6, 30);
    private static readonly DateOnly D2 = new(2027, 12, 31);
    private static readonly CashFlowMatchingOptimizer Optimizer = new(OptimizationEngine.CreateDefault());

    private static MatchingInstrument Zero(string id, DateOnly maturity, decimal price, string currency = "USD", decimal? maxUnits = null, decimal lot = 1m) =>
        new(id, currency, price, new Dictionary<DateOnly, decimal> { [maturity] = 100m }, maxUnits, lot);

    [Fact]
    public void ZeroCouponLadder_FundsEachLiabilityExactly_AtHandComputedCost()
    {
        var request = new CashFlowMatchingRequest("USD",
            [Zero("ZCB-1", D1, 97m), Zero("ZCB-2", D2, 94m)],
            [new MatchingLiability(D1, 1_000_000m), new MatchingLiability(D2, 2_000_000m)]);

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        result.Holdings!.Single(h => h.InstrumentId == "ZCB-1").Units.Should().BeApproximately(10_000m, 0.0001m);
        result.Holdings!.Single(h => h.InstrumentId == "ZCB-2").Units.Should().BeApproximately(20_000m, 0.0001m);
        // 10,000 × 97 + 20,000 × 94 = 2,850,000.
        result.TotalCost.Should().BeApproximately(2_850_000m, 0.01m);
        result.Coverage!.Should().OnlyContain(row => row.Shortfall <= request.CoverageTolerance);
        result.Optimization.Solver!.Name.Should().Be("HiGHS");
    }

    [Fact]
    public void CouponBondIsPreferredWhereItIsCheaper_AndShortDatedGapIsFilled()
    {
        // Bond A: price 101, pays 5 at D1 and 105 at D2. ZCBs cost 0.97 (D1) and 0.94 (D2) per $.
        // A funds D2 at ≈0.916 per $ (after crediting its D1 coupon at 0.97), so the optimum holds
        // 10 A (covers D2 = 1,050 and 50 of D1) plus 4.5 ZCB-1 for the remaining 450 at D1.
        // Cost = 10 × 101 + 4.5 × 97 = 1,446.50.
        var bondA = new MatchingInstrument("BOND-A", "USD", 101m, new Dictionary<DateOnly, decimal> { [D1] = 5m, [D2] = 105m });
        var request = new CashFlowMatchingRequest("USD",
            [bondA, Zero("ZCB-1", D1, 97m), Zero("ZCB-2", D2, 94m)],
            [new MatchingLiability(D1, 500m), new MatchingLiability(D2, 1_050m)]);

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        Units(result, "BOND-A").Should().BeApproximately(10m, 1e-6m);
        Units(result, "ZCB-1").Should().BeApproximately(4.5m, 1e-6m);
        Units(result, "ZCB-2").Should().BeApproximately(0m, 1e-6m);
        result.TotalCost.Should().BeApproximately(1_446.50m, 0.0001m);
    }

    [Fact]
    public void SurplusCarriedForward_EarnsDeclaredSimpleReinvestmentRate()
    {
        // Only a D1 zero is available for a liability 100 days later. At 3.65% ACT/365 simple, the
        // growth factor is 1 + 0.0365 × 100/365 = 1.01, so 1,010 at the later date needs 1,000 at D1.
        var later = D1.AddDays(100);
        var request = new CashFlowMatchingRequest("USD", [Zero("ZCB-1", D1, 97m)], [new MatchingLiability(later, 1_010m)],
            ReinvestmentRateAnnual: 0.0365m);

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        Units(result, "ZCB-1").Should().BeApproximately(10m, 1e-6m);
        result.TotalCost.Should().BeApproximately(970m, 0.0001m);
        var finalRow = result.Coverage!.Single(r => r.Date == later);
        finalRow.CarriedIn.Should().BeApproximately(1_010m, 1e-6m);
    }

    [Fact]
    public void WholeLots_RoundUpToTheCheapestFeasibleLotCount()
    {
        // Need 10 units of a 100-paying zero; lots of 7 → 2 lots = 14 units at 97.
        var request = new CashFlowMatchingRequest("USD", [Zero("ZCB-1", D1, 97m, lot: 7m)], [new MatchingLiability(D1, 1_000m)],
            RequireWholeLots: true);

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        Units(result, "ZCB-1").Should().Be(14m);
        result.TotalCost.Should().Be(14m * 97m);
        result.Coverage!.Single().SurplusOut.Should().Be(400m);
    }

    [Fact]
    public void MixedCurrencyInstrument_IsRejectedRatherThanAggregated()
    {
        var request = new CashFlowMatchingRequest("USD",
            [Zero("ZCB-USD", D1, 97m), Zero("ZCB-EUR", D1, 95m, currency: "EUR")],
            [new MatchingLiability(D1, 1_000m)]);

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.InvalidProblem);
        result.Holdings.Should().BeNull();
        result.Diagnostics.Should().Contain(d => d.Contains("ZCB-EUR", StringComparison.Ordinal) && d.Contains("EUR", StringComparison.Ordinal));
    }

    [Fact]
    public void LiabilityBeforeAnyInstrumentCashFlow_IsInfeasible()
    {
        var request = new CashFlowMatchingRequest("USD", [Zero("ZCB-2", D2, 94m)], [new MatchingLiability(D1, 1_000m)]);

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Infeasible);
        result.Holdings.Should().BeNull();
        result.TotalCost.Should().BeNull();
    }

    [Fact]
    public void AvailabilityLimit_ThatCannotCoverTheLiability_IsInfeasible()
    {
        var request = new CashFlowMatchingRequest("USD", [Zero("ZCB-1", D1, 97m, maxUnits: 5m)], [new MatchingLiability(D1, 1_000m)]);

        Optimizer.Optimize(request).Status.Should().Be(OptimizationStatus.Infeasible);
    }

    [Fact]
    public void InitialCash_ReducesTheFirstFundingRequirement()
    {
        var request = new CashFlowMatchingRequest("USD", [Zero("ZCB-1", D1, 97m)], [new MatchingLiability(D1, 1_000m)], InitialCash: 400m);

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal);
        Units(result, "ZCB-1").Should().BeApproximately(6m, 1e-6m);
    }

    [Theory]
    [InlineData(-0.01, 0, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(0, 0, -1)]
    public void NegativeRateCashOrPrice_IsInvalid(double rate, double initialCash, double priceDelta)
    {
        var request = new CashFlowMatchingRequest("USD", [Zero("ZCB-1", D1, 97m + (decimal)priceDelta * 200m)], [new MatchingLiability(D1, 1_000m)],
            ReinvestmentRateAnnual: (decimal)rate, InitialCash: (decimal)initialCash);

        Optimizer.Optimize(request).Status.Should().Be(OptimizationStatus.InvalidProblem);
    }

    [Fact]
    public void LargeNotional_DecimalReverificationStaysWithinHalfCent()
    {
        // 7.3 billion of liabilities across two dates.
        var request = new CashFlowMatchingRequest("USD",
            [Zero("ZCB-1", D1, 97.125m), Zero("ZCB-2", D2, 94.0625m)],
            [new MatchingLiability(D1, 3_100_000_000.37m), new MatchingLiability(D2, 4_200_000_000.11m)]);

        var result = Optimizer.Optimize(request);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        result.Coverage!.Should().OnlyContain(row => row.Shortfall <= 0.005m);
        var expectedCost = 31_000_000.0037m * 97.125m + 42_000_000.0011m * 94.0625m;
        result.TotalCost!.Value.Should().BeApproximately(expectedCost, 1m);
    }

    [Fact]
    public void SolverUnavailable_LeavesAnExplicitOutcome()
    {
        var engine = new OptimizationEngine(new OptimizationEngineTests.ScriptedBackend(
            _ => throw new InvalidOperationException("unused"),
            identify: () => throw new DllNotFoundException("highs")));

        var result = new CashFlowMatchingOptimizer(engine).Optimize(new CashFlowMatchingRequest("USD", [Zero("ZCB-1", D1, 97m)], [new MatchingLiability(D1, 1_000m)]));

        result.Status.Should().Be(OptimizationStatus.SolverUnavailable);
        result.IsUsable.Should().BeFalse();
    }

    [Fact]
    public void DecimalReverification_RejectsHoldingsThatLeaveAShortfall()
    {
        // A defective backend that under-buys by 1 unit passes nothing: the engine's double check
        // already fails, and the decimal ledger independently confirms the 100-dollar gap.
        var coverage = CashFlowMatchingOptimizer.RecomputeCoverage(
            new CashFlowMatchingRequest("USD", [Zero("ZCB-1", D1, 97m)], [new MatchingLiability(D1, 1_000m)]),
            [D1],
            [1m],
            new Dictionary<DateOnly, decimal> { [D1] = 1_000m },
            [new MatchingHolding("ZCB-1", 9m, 873m)]);

        coverage.Single().Shortfall.Should().Be(100m);
    }

    private static decimal Units(CashFlowMatchingResult result, string id) =>
        result.Holdings!.Single(h => h.InstrumentId == id).Units;
}
