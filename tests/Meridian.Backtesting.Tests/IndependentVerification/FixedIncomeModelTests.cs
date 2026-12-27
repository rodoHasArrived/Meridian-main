using FluentAssertions;
using FsCheck.Xunit;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Models = Meridian.FSharp.Pricing;

namespace Meridian.Backtesting.Tests.IndependentVerification;

public sealed class FixedIncomeModelTests
{
    private static readonly DateOnly AsOf = new(2025, 1, 1);

    private static SecurityCurveVersionDto Curve() =>
        new(Guid.Empty, Guid.Empty, "TEST", 1, AsOf, DateTimeOffset.UnixEpoch, null, "test", "test",
            [new(AsOf.AddDays(365), 0.96m), new(AsOf.AddDays(730), 0.90m)], "synthetic");

    private static StructuredCashFlowScheduleEntry Payment(int days, decimal principal, decimal interest) =>
        new(new DateTimeOffset(AsOf.AddDays(days).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), principal, interest, 1m);

    [Fact]
    public void Pinned_curve_rebases_signed_payments_and_withholds_the_entire_value_beyond_the_last_pillar()
    {
        var result = Models.FixedIncome.Discount(Curve(), AsOf.AddDays(365),
            [Payment(365, 0, -3), Payment(730, 100, 5)], 0, 0);
        result.PresentValue.Should().Be(-3m + 105m * 0.90m / 0.96m);
        var missing = Models.FixedIncome.Discount(Curve(), AsOf, [Payment(365, 0, 5), Payment(731, 100, 5)], 0, 0);
        missing.PresentValue.Should().BeNull();
        missing.UncoveredPayment.Should().Be(AsOf.AddDays(731));
    }

    [Fact]
    public void A_twist_interpolates_the_basis_point_shock_and_applies_actual_365_discounting()
    {
        var result = Models.FixedIncome.Discount(Curve(), AsOf,
            [Payment(365, 0, 5), Payment(730, 100, 5)], 0, 200);
        result.PresentValue!.Value.Should().BeApproximately(
            (decimal)(5 * 0.96 * Math.Exp(-0.01) + 105 * 0.90 * Math.Exp(-0.04)), 1e-11m);
        var attribution = Models.FixedIncome.Attribute(100, 97, 98, 95.2m);
        attribution.RateEffect.Should().Be(-3);
        attribution.SpreadEffect.Should().Be(-2);
        attribution.InteractionEffect.Should().Be(0.2m);
        attribution.CombinedChange.Should().Be(-4.8m);
    }

    [Property(MaxTest = 1000, Replay = "20261223,79")]
    public void Zero_coupon_price_and_greeks_match_closed_form_for_positive_and_negative_yields(int y, int n)
    {
        decimal rate = ((int)((uint)y % 500) - 100) / 10000m;
        int maturity = 1 + (int)((uint)n % 30);
        var terms = new Models.BondTerms([new BondPricingCashFlow(100m, maturity)], rate,
            BondYieldConvention.AnnualEffective, 1, 0);
        var result = Models.FixedIncome.Revalue(terms, 25, 75);
        var pv = (decimal)(100 / Math.Pow(1 + (double)rate, maturity));
        result.CleanPrice.Should().BeApproximately(pv, 1e-10m);
        result.Baseline.ModifiedDuration.Should().BeApproximately(maturity / (1 + rate), 1e-10m);
        result.Baseline.Convexity.Should().BeApproximately(maturity * (maturity + 1) / ((1 + rate) * (1 + rate)), 1e-9m);
        result.Baseline.Dv01.Should().BeApproximately(pv * maturity / ((1 + rate) * 10000), 1e-10m);
        result.Stressed.DirtyPrice.Should().BeApproximately((decimal)(100 / Math.Pow(1.01 + (double)rate, maturity)), 1e-10m);
        result.Change.Should().BeNegative();
    }
}
