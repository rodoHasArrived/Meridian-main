using FluentAssertions;
using Meridian.Contracts.FixedIncome;

namespace Meridian.Tests.FixedIncome;

public sealed class BondAnalyticsMathTests
{
    [Theory]
    [InlineData(BondYieldConvention.NominalPeriodic)]
    [InlineData(BondYieldConvention.AnnualEffective)]
    [InlineData(BondYieldConvention.Simple)]
    public void RetainedV1_KeepsTheOriginalDiscountDomainIncludingZeroRows(BondYieldConvention convention)
    {
        BondPricingCashFlow[] padded = [new(100m, 1m), new(0m, 2000m)];
        BondPricingMath.ModelVersion.Should().Be("bond-pricing-math-v1");
        BondPricingMath.TryPrice(padded, -0.5m, convention, 1, out var price, out var refusal).Should().BeFalse();
        price.Should().BeNull();
        refusal.Should().Be(convention == BondYieldConvention.Simple
            ? "Yield produces a nonpositive discount base or exceeds supported calculation bounds."
            : "Present value or risk sensitivity exceeds supported calculation bounds.");
        BondPricingMath.TrySolveYield(padded, 200m, convention, 1, out var yield, out refusal).Should().BeFalse();
        refusal.Should().Be("No yield can be bracketed within supported discounting bounds.");
        yield.Should().Be(0m);
    }

    [Theory]
    [InlineData(BondYieldConvention.NominalPeriodic)]
    [InlineData(BondYieldConvention.AnnualEffective)]
    [InlineData(BondYieldConvention.Simple)]
    public void PricingV2_ReproducesV1MeasuresAndSolvedRatesOnPositiveCashFlows(BondYieldConvention convention)
    {
        BondPricingCashFlow[] flows = [new(2.25m, 0.17m), new(2.25m, 0.67m), new(102.25m, 1.17m)];
        foreach (var rate in new[] { -0.025m, 0m, 0.0475m, 0.35m })
        {
            BondPricingMath.TryPrice(flows, rate, convention, 2, out var original, out var reason).Should().BeTrue(reason);
            BondPricingMathV2.TryPrice(flows, rate, convention, 2, out var current, out reason).Should().BeTrue(reason);
            current.Should().Be(original);
            var price = original!.DirtyPrice;
            BondPricingMath.TrySolveYield(flows, price, convention, 2, out var expected, out reason).Should().BeTrue(reason);
            BondPricingMathV2.TrySolveYield(flows, price, convention, 2, out var actual, out reason).Should().BeTrue(reason);
            actual.Should().Be(expected);
        }
    }

    [Fact]
    public void PricingV2_ValidatesTheFullScheduleBeforeDiscardingZeroPayments()
    {
        BondPricingMathV2.ModelVersion.Should().Be("bond-pricing-math-v2");
        var valid = new BondPricingCashFlow(100m, 1m);
        BondPricingCashFlow[][] invalid =
        [
            null!, [], [valid, null!], [valid, new(0m, 0m)], [valid, new(0m, -1m)],
            [valid, new(-1m, 1m)], [new(0m, 1m)],
            [valid, .. Enumerable.Repeat(new BondPricingCashFlow(0m, 2m), 1200)]
        ];
        foreach (var schedule in invalid)
        {
            BondPricingMathV2.TryPrice(schedule, 0m, BondYieldConvention.Simple, 1, out var result, out var failure).Should().BeFalse();
            result.Should().BeNull();
            failure.Should().Contain("cash flows");
            BondPricingMathV2.TrySolveYield(schedule, 100m, BondYieldConvention.Simple, 1, out var rate, out var reason).Should().BeFalse();
            reason.Should().Be(failure);
            rate.Should().Be(0m);
        }

        var maximum = invalid[^1][..1200];
        BondPricingMathV2.TryPrice(maximum, 0m, BondYieldConvention.Simple, 1, out var price, out _).Should().BeTrue();
        price!.DirtyPrice.Should().Be(100m);
        BondPricingMathV2.TrySolveYield(maximum, 100m, BondYieldConvention.Simple, 1, out var solved, out _).Should().BeTrue();
        solved.Should().BeApproximately(0m, 0.00000000001m);
    }

    [Fact]
    public void UnreproducibleRoundedYield_ReturnsNoCandidateOnRefusal()
    {
        // Very short tenor near the negative rate boundary. Rounding the root
        // to the published precision puts the price outside the tolerance.
        BondPricingMathV2.TrySolveYield([new(100m, 0.001m)], 102.6m, BondYieldConvention.NominalPeriodic, 1,
            out var failed, out var reason).Should().BeFalse();
        failed.Should().Be(0m);
        reason.Should().Contain("did not converge");
    }

    [Theory]
    [InlineData(BondYieldConvention.NominalPeriodic)]
    [InlineData(BondYieldConvention.AnnualEffective)]
    [InlineData(BondYieldConvention.Simple)]
    public void NegativeYield_RoundTripsWithValidatedPriceResidual(BondYieldConvention convention)
    {
        BondPricingCashFlow[] flows = [new(2.5m, 0.5m), new(102.5m, 1m)];
        BondPricingMath.TryPrice(flows, -0.015m, convention, 2, out var price, out var reason).Should().BeTrue(reason);
        BondPricingMath.TrySolveYield(flows, price!.DirtyPrice, convention, 2, out var yield, out reason).Should().BeTrue(reason);
        yield.Should().BeApproximately(-0.015m, 0.000000001m);
    }

    [Theory]
    [InlineData(BondYieldConvention.NominalPeriodic)]
    [InlineData(BondYieldConvention.AnnualEffective)]
    public void ZeroCouponRows_DoNotPoisonTheLowerYieldBracket(BondYieldConvention convention)
    {
        BondPricingCashFlow[] sparse = [new(100m, 30m)];
        BondPricingCashFlow[] padded = [new(0m, 26m), new(0m, 29m), new(100m, 30m)];
        BondPricingMathV2.TrySolveYield(sparse, 100m, convention, 1, out var expected, out var reason).Should().BeTrue(reason);
        BondPricingMathV2.TrySolveYield(padded, 100m, convention, 1, out var actual, out reason).Should().BeTrue(reason);
        actual.Should().Be(expected);
        actual.Should().BeApproximately(0m, 0.000000000001m);
    }

    [Theory]
    [InlineData(BondYieldConvention.NominalPeriodic)]
    [InlineData(BondYieldConvention.AnnualEffective)]
    [InlineData(BondYieldConvention.Simple)]
    public void TrailingZeroCash_DoesNotConstrainDiscountingRiskOrTheYieldDomain(BondYieldConvention convention)
    {
        BondPricingCashFlow[] padded = [new(100m, 1m), new(0m, 2000m)];
        BondPricingMathV2.TryPrice([padded[0]], -0.5m, convention, 1, out var basis, out var reason).Should().BeTrue(reason);
        BondPricingMathV2.TryPrice(padded, -0.5m, convention, 1, out var actual, out reason).Should().BeTrue(reason);
        actual.Should().Be(basis);
        actual!.DirtyPrice.Should().Be(200m);
        BondPricingMathV2.TrySolveYield(padded, 200m, convention, 1, out var rate, out reason).Should().BeTrue(reason);
        rate.Should().BeApproximately(-0.5m, 0.00000000001m);
        BondPricingMathV2.TryPrice([new(0m, 1m)], -0.5m, convention, 1, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void DurationConvexityAndDv01_MatchIndependentFiniteDifferences()
    {
        BondPricingCashFlow[] flows = [new(3m, 0.4m), new(3m, 0.9m), new(103m, 1.4m)];
        var mid = Price(flows, 0.04m);
        const decimal bump = 0.00001m;
        var up = Price(flows, 0.04m + bump);
        var down = Price(flows, 0.04m - bump);
        var modified = (down.DirtyPrice - up.DirtyPrice) / (2m * bump * mid.DirtyPrice);
        var convexity = (up.DirtyPrice + down.DirtyPrice - 2m * mid.DirtyPrice) / (bump * bump * mid.DirtyPrice);
        mid.ModifiedDuration.Should().BeApproximately(modified, 0.000001m);
        mid.Convexity.Should().BeApproximately(convexity, 0.0002m);
        mid.Dv01.Should().BeApproximately(mid.DirtyPrice * mid.ModifiedDuration * 0.0001m, 0.00000001m);
    }

    [Fact]
    public void ClosedFormZeroCoupon_AnnualEffectiveMeasures()
    {
        BondPricingMath.TryPrice([new(100m, 2m)], 0.05m, BondYieldConvention.AnnualEffective, 1,
            out var price, out var reason).Should().BeTrue(reason);
        price!.DirtyPrice.Should().BeApproximately(100m / 1.1025m, 0.00000001m);
        price.MacaulayDuration.Should().Be(2m);
        price.ModifiedDuration.Should().BeApproximately(2m / 1.05m, 0.000000001m);
        price.Convexity.Should().BeApproximately(6m / 1.1025m, 0.000000001m);
    }

    [Fact]
    public void InvalidDiscountBaseAndCashflows_AreTypedFailures()
    {
        BondPricingMath.TryPrice([new(100m, 1m)], -2m, BondYieldConvention.NominalPeriodic, 2,
            out var price, out var reason).Should().BeFalse();
        price.Should().BeNull();
        reason.Should().Contain("nonpositive");
        BondPricingMath.TrySolveYield([], 100m, BondYieldConvention.NominalPeriodic, 2,
            out _, out _).Should().BeFalse();
        BondPricingMath.TryPrice([new(-100m, 1m)], 0.05m, BondYieldConvention.AnnualEffective, 1,
            out _, out _).Should().BeFalse();
    }

    private static BondPriceMeasures Price(IReadOnlyList<BondPricingCashFlow> flows, decimal yield)
    {
        BondPricingMath.TryPrice(flows, yield, BondYieldConvention.NominalPeriodic, 2,
            out var result, out var reason).Should().BeTrue(reason);
        return result!;
    }
}
