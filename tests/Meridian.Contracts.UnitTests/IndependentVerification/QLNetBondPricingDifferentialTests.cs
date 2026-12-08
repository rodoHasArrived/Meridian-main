using FluentAssertions;
using Meridian.Contracts.FixedIncome;

namespace Meridian.Contracts.UnitTests.IndependentVerification;

/// <summary>
/// Differential conformance of <see cref="BondPricingMath"/> (<c>bond-pricing-math-v1</c>) against the
/// independently implemented QLNet <c>CashFlows</c> analytics on seeded synthetic bullet bonds. The
/// fixtures are synthetic and reproducible from the seed in every failure message. Tolerances follow
/// from Meridian's contract: twelve-decimal rounding of double-precision kernels and a yield solve
/// verified to 1e-8 of price, so agreement is asserted to 1e-9 on per-100 prices and 1e-8 on yields.
/// </summary>
public sealed class QLNetBondPricingDifferentialTests
{
    private const int Seed = 20261207;
    private const int ScenarioCount = 400;
    private const double PriceTolerance = 1e-9;
    private const double YieldTolerance = 1e-8;
    private const double RelativeRiskTolerance = 1e-9;

    private static readonly DateOnly Settlement = new(2026, 12, 15);
    private static readonly int[] Frequencies = [1, 2, 4, 12];

    public static IEnumerable<object[]> Conventions() =>
    [
        [BondYieldConvention.NominalPeriodic],
        [BondYieldConvention.AnnualEffective],
    ];

    [Theory]
    [MemberData(nameof(Conventions))]
    public void Price_duration_and_convexity_agree_with_QLNet_on_seeded_bonds(BondYieldConvention convention)
    {
        var discrepancies = new List<string>();
        var compared = 0;
        foreach (var (bond, yield, label) in Scenarios(Seed, ScenarioCount))
        {
            discrepancies.AddRange(Compare(bond, yield, convention, bond.PaymentsPerYear, label));
            compared++;
        }

        compared.Should().Be(ScenarioCount);
        discrepancies.Should().BeEmpty("Meridian {0} must agree with {1}", BondPricingMath.ModelVersion, QLNetReference.Engine);
    }

    [Theory]
    [MemberData(nameof(Conventions))]
    public void Yield_solve_agrees_with_QLNet_and_round_trips_price(BondYieldConvention convention)
    {
        var discrepancies = new List<string>();
        foreach (var (bond, yield, label) in Scenarios(Seed + 1, ScenarioCount / 2))
        {
            var flows = bond.MeridianFlows();
            BondPricingMath.TryPrice(flows, yield, convention, bond.PaymentsPerYear, out var measures, out var refusal)
                .Should().BeTrue(refusal);
            var dirty = measures!.DirtyPrice;
            if (!BondPricingMath.TrySolveYield(flows, dirty, convention, bond.PaymentsPerYear, out var solved, out refusal))
            {
                discrepancies.Add($"{label}: Meridian refused a yield solve QLNet can price ({refusal})");
                continue;
            }

            var reference = QLNetReference.Yield(bond, dirty, convention);
            if (Math.Abs((double)solved - reference) > YieldTolerance)
                discrepancies.Add($"{label}: yield Meridian={solved} QLNet={reference:R} price={dirty}");
            if (Math.Abs((double)solved - (double)yield) > YieldTolerance)
                discrepancies.Add($"{label}: yield did not round-trip ({yield} -> {solved})");
        }

        discrepancies.Should().BeEmpty();
    }

    [Fact]
    public void Simple_yield_agrees_with_QLNet_for_single_cash_flow_instruments()
    {
        var rng = new Random(Seed + 2);
        for (var i = 0; i < 100; i++)
        {
            var maturity = Settlement.AddDays(rng.Next(1, 3650));
            var yield = Math.Round((decimal)(rng.NextDouble() * 0.12 - 0.01), 6);
            var bond = new QLNetReference.DatedBond(Settlement, [(maturity, 100m)], 1);
            Compare(bond, yield, BondYieldConvention.Simple, 1, $"seed={Seed + 2} zero#{i} maturity={maturity} y={yield}")
                .Should().BeEmpty();
        }
    }

    [Fact]
    public void QLNet_does_not_share_Meridians_multi_flow_simple_yield_definition()
    {
        // Documented convention boundary: Meridian's Simple yield discounts each flow from settlement,
        // QLNet chains simple discounting coupon-to-coupon. The adapter must refuse to compare them.
        var bond = QLNetReference.BulletBond(Settlement, Settlement.AddYears(5), 0.05m, 2);
        QLNetReference.Rate(0.04m, BondYieldConvention.Simple, 2, bond.Flows.Count).Should().BeNull();
    }

    [Fact]
    public void Dv01_is_first_order_and_QLNet_basis_point_value_is_a_different_measure()
    {
        var bond = QLNetReference.BulletBond(Settlement, Settlement.AddYears(30), 0.045m, 2);
        BondPricingMath.TryPrice(bond.MeridianFlows(), 0.05m, BondYieldConvention.NominalPeriodic, 2, out var measures, out _)
            .Should().BeTrue();
        var rate = QLNetReference.Rate(0.05m, BondYieldConvention.NominalPeriodic, 2, bond.Flows.Count)!;
        var reference = QLNetReference.Measures(bond, rate);
        const double h = 1e-4;

        // Meridian DV01 is the first-order price change for 1bp: modified duration x dirty price x 1bp.
        ((double)measures!.Dv01).Should().BeApproximately(reference.FirstOrderDv01, 1e-10);

        // A full QLNet reprice confirms the true second-order expansion uses 0.5 x C x P x h^2 (about
        // 1.7e-4 here); the 1e-6 tolerance admits the third-order remainder (about 1.5e-7) only.
        var bumped = QLNetReference.Measures(bond, QLNetReference.Rate(0.0501m, BondYieldConvention.NominalPeriodic, 2, bond.Flows.Count)!);
        var actualChange = bumped.DirtyPrice - reference.DirtyPrice;
        actualChange.Should().BeApproximately(-reference.FirstOrderDv01 + 0.5 * reference.Convexity * reference.DirtyPrice * h * h, 1e-6);

        // Upstream finding (QLNet 1.13.2, inherited from QuantLib CashFlows::basisPointValue): the value is
        // signed and its gamma term uses convexity/100, so it is neither Meridian's DV01 nor the true
        // second-order change. Consumers must never substitute one for the other.
        reference.QlBasisPointValue.Should().BeApproximately(
            -reference.FirstOrderDv01 + 0.5 * (reference.Convexity / 100d) * reference.DirtyPrice * h * h, 1e-12);
        Math.Abs(reference.QlBasisPointValue - actualChange).Should().BeGreaterThan(1e-4);
    }

    [Fact]
    public void Differential_check_detects_a_seeded_compounding_frequency_fault()
    {
        // Mutation evidence: pricing in Meridian with an annual instead of semiannual frequency must be
        // caught by the QLNet comparison; a harness that cannot see this fault proves nothing.
        var detected = 0;
        foreach (var (bond, yield, label) in Scenarios(Seed + 3, 50).Where(s => s.Bond.PaymentsPerYear == 2))
        {
            if (yield == 0m)
                continue;
            Compare(bond, yield, BondYieldConvention.NominalPeriodic, meridianFrequency: 1, label).Should().NotBeEmpty(label);
            detected++;
        }

        detected.Should().BePositive();
    }

    [Fact]
    public void Differential_check_detects_a_seeded_one_basis_point_yield_fault()
    {
        var bond = QLNetReference.BulletBond(Settlement, Settlement.AddYears(10), 0.04m, 2);
        BondPricingMath.TryPrice(bond.MeridianFlows(), 0.0401m, BondYieldConvention.NominalPeriodic, 2, out var faulty, out _)
            .Should().BeTrue();
        var reference = QLNetReference.Measures(bond, QLNetReference.Rate(0.04m, BondYieldConvention.NominalPeriodic, 2, bond.Flows.Count)!);
        Math.Abs((double)faulty!.DirtyPrice - reference.DirtyPrice).Should().BeGreaterThan(PriceTolerance * 1000);
    }

    [Theory]
    [InlineData(1, 0.000001)]
    [InlineData(2, -0.005)]
    [InlineData(2, 0)]
    [InlineData(12, 0.25)]
    [InlineData(4, -0.02)]
    public void Edge_yields_and_frequencies_agree_with_QLNet(int frequency, double yield)
    {
        var bond = QLNetReference.BulletBond(Settlement, Settlement.AddYears(7).AddDays(17), 0.03m, frequency);
        Compare(bond, (decimal)yield, BondYieldConvention.NominalPeriodic, frequency, $"edge f={frequency} y={yield}")
            .Should().BeEmpty();
    }

    [Fact]
    public void Large_notional_and_tiny_coupon_scale_linearly_in_both_engines()
    {
        // Price is linear in notional; Meridian's decimal input must not lose that at large size.
        var bond = QLNetReference.BulletBond(Settlement, Settlement.AddYears(12), 0.00125m, 2);
        var scaled = bond with { Flows = bond.Flows.Select(flow => (flow.Date, flow.Amount * 1_000_000m)).ToList() };
        BondPricingMath.TryPrice(scaled.MeridianFlows(), 0.031m, BondYieldConvention.NominalPeriodic, 2, out var measures, out var refusal)
            .Should().BeTrue(refusal);
        var reference = QLNetReference.Measures(scaled, QLNetReference.Rate(0.031m, BondYieldConvention.NominalPeriodic, 2, scaled.Flows.Count)!);
        ((double)measures!.DirtyPrice).Should().BeApproximately(reference.DirtyPrice, reference.DirtyPrice * 1e-13);
    }

    internal static IEnumerable<(QLNetReference.DatedBond Bond, decimal Yield, string Label)> Scenarios(int seed, int count)
    {
        var rng = new Random(seed);
        for (var i = 0; i < count; i++)
        {
            var frequency = Frequencies[rng.Next(Frequencies.Length)];
            var maturity = Settlement.AddDays(rng.Next(60, 365 * 40));
            var coupon = Math.Round((decimal)(rng.NextDouble() * 0.12), 5);
            // Includes negative and zero yields; the lower bound keeps the periodic base well above zero.
            var yield = rng.Next(20) == 0 ? 0m : Math.Round((decimal)(rng.NextDouble() * 0.155 - 0.005), 7);
            var bond = QLNetReference.BulletBond(Settlement, maturity, coupon, frequency);
            yield return (bond, yield, $"seed={seed} #{i} f={frequency} maturity={maturity} c={coupon} y={yield}");
        }
    }

    internal static List<string> Compare(QLNetReference.DatedBond bond, decimal yield, BondYieldConvention convention,
        int meridianFrequency, string label)
    {
        var failures = new List<string>();
        if (!BondPricingMath.TryPrice(bond.MeridianFlows(), yield, convention, meridianFrequency, out var meridian, out var refusal))
        {
            failures.Add($"{label}: Meridian refused ({refusal})");
            return failures;
        }

        var rate = QLNetReference.Rate(yield, convention, bond.PaymentsPerYear, bond.Flows.Count)
            ?? throw new InvalidOperationException($"{convention} has no definitionally equivalent QLNet compounding.");
        var reference = QLNetReference.Measures(bond, rate);
        Check("dirty", (double)meridian!.DirtyPrice, reference.DirtyPrice, PriceTolerance);
        CheckRelative("modified", (double)meridian.ModifiedDuration, reference.ModifiedDuration);
        if (reference.MacaulayDuration is { } macaulay)
            CheckRelative("macaulay", (double)meridian.MacaulayDuration, macaulay);
        CheckRelative("convexity", (double)meridian.Convexity, reference.Convexity);
        Check("dv01", (double)meridian.Dv01, reference.FirstOrderDv01, PriceTolerance);
        return failures;

        void Check(string measure, double actual, double expected, double tolerance)
        {
            if (!(Math.Abs(actual - expected) <= tolerance))
                failures.Add($"{label}: {measure} Meridian={actual:R} QLNet={expected:R}");
        }

        void CheckRelative(string measure, double actual, double expected)
            => Check(measure, actual, expected, Math.Max(1e-11, Math.Abs(expected) * RelativeRiskTolerance));
    }
}
