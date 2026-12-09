using FluentAssertions;
using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome.Verification;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Cross-engine regression for <see cref="BondPricingMath"/> against QLNet. Synthetic fixtures only;
/// every expectation is either a closed form or the second engine, never Meridian's own output.
/// </summary>
public sealed class QlNetBondPricingCheckTests
{
    private readonly QlNetBondPricingCheck _check = new();

    [Theory]
    [InlineData(BondYieldConvention.NominalPeriodic, 2, 0.05)]
    [InlineData(BondYieldConvention.NominalPeriodic, 1, 0.0725)]
    [InlineData(BondYieldConvention.NominalPeriodic, 3, 0.031)]
    [InlineData(BondYieldConvention.NominalPeriodic, 4, 0.0)]
    [InlineData(BondYieldConvention.NominalPeriodic, 6, 0.045)]
    [InlineData(BondYieldConvention.NominalPeriodic, 12, -0.0125)]
    [InlineData(BondYieldConvention.AnnualEffective, 2, 0.05)]
    [InlineData(BondYieldConvention.AnnualEffective, 2, -0.004)]
    [InlineData(BondYieldConvention.Simple, 2, 0.05)]
    [InlineData(BondYieldConvention.Simple, 2, 0.0)]
    public void ThirtyYearCouponBond_AgreesWithQlNetOnEveryMeasure(BondYieldConvention convention, int frequency, double yield)
    {
        var flows = CouponFlows(coupon: 4.375m, years: 30, frequency, firstTime: 0.37m);
        var result = Check(flows, convention, frequency, (decimal)yield);

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, result.Reason);
        result.Comparisons.Select(static c => c.Measure).Should().Equal(
            "DirtyPrice", "YieldFromDirtyPrice", "MacaulayDuration", "ModifiedDuration", "Convexity", "Dv01");
        result.Comparisons.Should().OnlyContain(static c => c.WithinTolerance && c.AbsoluteDifference <= c.Tolerance);
    }

    [Fact]
    public void QlNetItself_ReproducesClosedFormZeroCoupon()
    {
        // 100 at t=2 under 5% annual effective: 100 / 1.05^2, Macaulay 2, modified 2/1.05, convexity 6/1.05^2.
        var result = Check([new(100m, 2m)], BondYieldConvention.AnnualEffective, 1, 0.05m);
        var independent = result.Comparisons.ToDictionary(static c => c.Measure, static c => c.Independent);
        independent["DirtyPrice"].Should().BeApproximately(100m / 1.1025m, 0.000000001m);
        independent["MacaulayDuration"].Should().BeApproximately(2m, 0.000000001m);
        independent["ModifiedDuration"].Should().BeApproximately(2m / 1.05m, 0.0000001m);
        independent["Convexity"].Should().BeApproximately(6m / 1.1025m, 0.00001m);
        independent["YieldFromDirtyPrice"].Should().BeApproximately(0.05m, 0.000000000001m);
    }

    [Fact]
    public void SeededSyntheticBondSweep_AllAgree()
    {
        // Reproducible: seed 20261208. Coupons 0-15%, maturities 0.25-40y, stub first periods,
        // frequencies 1/2/4/12, yields -1%..20%, all three conventions, tiny and large coupons.
        var random = new Random(20261208);
        int[] frequencies = [1, 2, 4, 12];
        var conventions = Enum.GetValues<BondYieldConvention>();
        var failures = new List<string>();
        for (var i = 0; i < 300; i++)
        {
            var frequency = frequencies[random.Next(frequencies.Length)];
            var convention = conventions[random.Next(conventions.Length)];
            var coupon = decimal.Round((decimal)(random.NextDouble() * 15d), 6);
            if (i % 25 == 0)
                coupon = 0.000001m;
            var years = 1 + random.Next(40 * frequency);
            var stub = decimal.Round((decimal)random.NextDouble() / frequency, 6) + 0.000001m;
            var yield = decimal.Round((decimal)(random.NextDouble() * 0.21d - 0.01d), 8);
            var flows = CouponFlows(coupon, years, frequency, stub, periods: true);
            var result = Check(flows, convention, frequency, yield);
            if (result.Status != BondPricingIndependentCheckStatus.Agreed)
                failures.Add($"case {i}: {convention}/{frequency} coupon {coupon} periods {years} yield {yield}: {result.Status} {result.Reason}");
        }
        failures.Should().BeEmpty();
    }

    [Theory]
    [InlineData("DirtyPrice")]
    [InlineData("YieldFromDirtyPrice")]
    [InlineData("MacaulayDuration")]
    [InlineData("ModifiedDuration")]
    [InlineData("Convexity")]
    [InlineData("Dv01")]
    public void InjectedDiscrepancy_IsDetectedAndNamed(string measure)
    {
        var flows = CouponFlows(5m, 20, 2, 0.5m);
        BondPricingMath.TryPrice(flows, 0.06m, BondYieldConvention.NominalPeriodic, 2, out var good, out var reason)
            .Should().BeTrue(reason);
        var yield = 0.06m;
        var bad = measure switch
        {
            "DirtyPrice" => good! with { DirtyPrice = good.DirtyPrice + 0.0001m },
            "MacaulayDuration" => good! with { MacaulayDuration = good.MacaulayDuration + 0.0001m },
            "ModifiedDuration" => good! with { ModifiedDuration = good.ModifiedDuration - 0.0001m },
            "Convexity" => good! with { Convexity = good.Convexity * 1.001m },
            "Dv01" => good! with { Dv01 = good.Dv01 + 0.000001m },
            _ => good!
        };
        if (measure == "YieldFromDirtyPrice")
            yield += 0.00000001m; // 0.0001 bp reported against a price computed at 6%

        var result = _check.Check(new(flows, BondYieldConvention.NominalPeriodic, 2, yield, bad));

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.Comparisons.Single(c => c.Measure == measure).WithinTolerance.Should().BeFalse();
        result.Reason.Should().Contain(measure);
    }

    [Fact]
    public void UnsupportedCompoundingFrequency_IsNotComparable_NotAgreed()
    {
        var flows = CouponFlows(5m, 10, 5, 0.2m);
        BondPricingMath.TryPrice(flows, 0.05m, BondYieldConvention.NominalPeriodic, 5, out var measures, out _).Should().BeTrue();
        var result = _check.Check(new(flows, BondYieldConvention.NominalPeriodic, 5, 0.05m, measures!));
        result.Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        result.Comparisons.Should().BeEmpty();
        result.Reason.Should().Contain("5 periods per year");
    }

    [Fact]
    public void InvalidFlowsAndCompoundingBoundary_AreExplicitRefusals()
    {
        var measures = new BondPriceMeasures(100m, 1m, 1m, 1m, 0.01m);
        _check.Check(new([], BondYieldConvention.Simple, 1, 0.05m, measures)).Status
            .Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        _check.Check(new([new(100m, 0m)], BondYieldConvention.Simple, 1, 0.05m, measures)).Status
            .Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        // Annual-effective base 1 + y must stay positive; y = -1 has no discount factor.
        _check.Check(new([new(100m, 1m)], BondYieldConvention.AnnualEffective, 1, -1m, measures)).Status
            .Should().Be(BondPricingIndependentCheckStatus.NotComparable);
    }

    [Fact]
    public void CancelledCheck_IsUnavailable()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var flows = CouponFlows(5m, 4, 2, 0.5m);
        BondPricingMath.TryPrice(flows, 0.05m, BondYieldConvention.NominalPeriodic, 2, out var measures, out _).Should().BeTrue();
        var result = _check.Check(new(flows, BondYieldConvention.NominalPeriodic, 2, 0.05m, measures!), cts.Token);
        result.Status.Should().Be(BondPricingIndependentCheckStatus.Unavailable);
        result.Comparisons.Should().BeEmpty();
    }

    [Fact]
    public void Result_PinsEngineIdentityVersionAndMeridianModel()
    {
        var result = Check(CouponFlows(5m, 4, 2, 0.5m), BondYieldConvention.NominalPeriodic, 2, 0.05m);
        result.Engine.Should().Be("QLNet");
        // Central pin in Directory.Packages.props; an upgrade must update this assertion and the
        // provenance record in docs/reference/third-party-components.md.
        result.EngineVersion.Should().StartWith("1.13.2");
        result.MeridianModelVersion.Should().Be(BondPricingMath.ModelVersion);
        result.Scope.Should().Contain("grants no valuation, posting or trading authority");
    }

    private BondPricingIndependentCheckResult Check(IReadOnlyList<BondPricingCashFlow> flows,
        BondYieldConvention convention, int frequency, decimal yield)
    {
        BondPricingMath.TryPrice(flows, yield, convention, frequency, out var measures, out var reason)
            .Should().BeTrue(reason);
        return _check.Check(new(flows, convention, frequency, yield, measures!));
    }

    /// <summary>Cash per 100 face with a fractional first period; <paramref name="years"/> counts periods when <paramref name="periods"/> is set.</summary>
    private static BondPricingCashFlow[] CouponFlows(decimal coupon, int years, int frequency, decimal firstTime, bool periods = false)
    {
        var count = periods ? years : years * frequency;
        var perPeriod = coupon / frequency;
        return Enumerable.Range(0, count)
            .Select(i => new BondPricingCashFlow(perPeriod + (i == count - 1 ? 100m : 0m), firstTime + (decimal)i / frequency))
            .ToArray();
    }
}
