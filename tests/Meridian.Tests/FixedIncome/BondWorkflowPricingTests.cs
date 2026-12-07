using FluentAssertions;
using Meridian.Contracts.FixedIncome;

namespace Meridian.Tests.FixedIncome;

public sealed class BondWorkflowPricingTests
{
    [Fact]
    public void TryEffectiveAnnualYield_ConvertsAContinuousRate()
    {
        // exp(ln 1.05) - 1 = 0.05, computed independently of the solver.
        BondWorkflowPricing.TryEffectiveAnnualYield((decimal)Math.Log(1.05d), out var effective).Should().BeTrue();
        effective.Should().BeApproximately(0.05m, 0.000000000001m);
        BondWorkflowPricing.TryEffectiveAnnualYield((decimal)Math.Log(0.98d), out var negative).Should().BeTrue();
        negative.Should().BeApproximately(-0.02m, 0.000000000001m, "negative yields are supported, not floored");
    }

    [Fact]
    public void DeepDiscountDaysFromMaturity_SolvesButHasNoRepresentableEffectiveYield()
    {
        // 100 paid in 2 days, bought at 50: r = (365/2) * ln 2 ~= 126.5, exp(r) - 1 ~= 1e55.
        // The workflow used to cast that straight to decimal, throw, and refuse every other figure.
        BondWorkflowDiscountedFlow[] flows = [new(100m, 2m / 365m, 1m)];
        BondWorkflowPricing.TrySolveSpread(flows, 50m, out var continuous, out var issue).Should().BeTrue(issue);
        continuous.Should().BeApproximately((decimal)(365d / 2d * Math.Log(2d)), 0.000001m);

        BondWorkflowPricing.TryEffectiveAnnualYield(continuous, out var effective).Should().BeFalse();
        effective.Should().Be(0m);
        BondWorkflowPricing.TryEffectiveAnnualYield(1_000_000m, out _).Should().BeFalse("exp overflows to infinity");
    }

    [Fact]
    public void SignedCouponsAndNegativeRates_UsePositiveFactorsAboveOne()
    {
        BondWorkflowDiscountedFlow[] flows = [new(-2m, 0.5m, 1.01m), new(100m, 1m, 1.02m)];
        BondWorkflowPricing.PresentValue(flows).Should().Be(99.98m);
    }

    [Fact]
    public void NegativeCouponThenPrincipal_HasCertifiedUniqueYield()
    {
        // x = exp(-z) = 0.9 solves 100*x^2 - 2*x = 79.2.
        BondWorkflowDiscountedFlow[] flows = [new(-2m, 1m, 1m), new(100m, 2m, 1m)];
        BondWorkflowPricing.TrySolveSpread(flows, 79.2m, out var spread, out var issue).Should().BeTrue(issue);
        spread.Should().BeApproximately((decimal)-Math.Log(0.9d), 0.000000000001m);
        BondWorkflowPricing.PresentValue(flows, spread).Should().BeApproximately(79.2m, 0.00000001m);
    }

    [Fact]
    public void TwoAdmissibleRoots_AreNotAssignedAnArbitraryYield()
    {
        // -100 + 230*x - 132*x^2 = 0 has positive roots 10/11 and 5/6.
        BondWorkflowDiscountedFlow[] flows = [new(230m, 1m, 1m), new(-132m, 2m, 1m)];
        BondWorkflowPricing.TrySolveSpread(flows, 100m, out var spread, out var issue).Should().BeFalse();
        spread.Should().Be(0m);
        issue.Should().Be("YieldUniquenessNotEstablished");
        BondWorkflowPricing.PresentValue(flows).Should().Be(98m);
    }

    [Fact]
    public void SameDateNettingPrecedesUniquenessCertification()
    {
        BondWorkflowDiscountedFlow[] flows = [new(1m, 1m, 1m), new(-2m, 1m, 1m), new(101m, 2m, 1m)];
        BondWorkflowPricing.TrySolveSpread(flows, 100m, out var spread, out var issue).Should().BeTrue(issue);
        spread.Should().BeApproximately(0m, 0.000000000001m);
    }

    [Fact]
    public void CurveSpreadCalibration_RetainsItsDiscountFactors()
    {
        BondWorkflowDiscountedFlow[] flows = [new(-1m, 0.5m, 1.005m), new(100m, 1m, 0.98m)];
        var cash = -1.005m * (decimal)Math.Exp(-0.02d * 0.5d) + 98m * (decimal)Math.Exp(-0.02d);
        BondWorkflowPricing.TrySolveSpread(flows, cash, out var spread, out var issue).Should().BeTrue(issue);
        spread.Should().BeApproximately(0.02m, 0.000000000001m);
    }

    [Fact]
    public void RiskPreservesNegativeSensitivity()
    {
        var risk = BondWorkflowPricing.Risk([new(-100m, 2m, 1m)]);
        risk.PresentValue.Should().Be(-100m);
        risk.Dv01.Should().BeApproximately(-0.020000000133333m, 0.000000000001m);
        risk.Duration.Should().BeApproximately(2m, 0.0000001m);
    }

    [Fact]
    public void NearZeroNetPv_HasAbsoluteRiskWithoutNormalizedDuration()
    {
        var risk = BondWorkflowPricing.Risk([new(-100m, 1m, 1m), new(100m, 2m, 1m)]);
        risk.PresentValue.Should().Be(0m);
        risk.Dv01.Should().BeApproximately(0.010000000116666m, 0.000000000001m);
        risk.Duration.Should().BeNull();
        risk.Convexity.Should().BeNull();
    }

    [Fact]
    public void AllPaymentsOpposeInitialCash_HasNoYieldRoot()
    {
        BondWorkflowPricing.TrySolveSpread([new(-2m, 1m, 1m)], 100m, out _, out var issue).Should().BeFalse();
        issue.Should().Be("YieldNoRoot");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonpositiveDiscountFactors_AreRefused(decimal factor)
    {
        var action = () => BondWorkflowPricing.PresentValue([new(100m, 1m, factor)]);
        action.Should().Throw<ArgumentException>();
        BondWorkflowPricing.TrySolveSpread([new(100m, 1m, factor)], 100m, out _, out var issue).Should().BeFalse();
        issue.Should().Be("InvalidCashFlows");
    }
}
