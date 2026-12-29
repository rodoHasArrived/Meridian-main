using FluentAssertions;
using Meridian.FSharp.Pricing;
using QLNet;

namespace Meridian.Backtesting.Tests.IndependentVerification;

public sealed class RateLatticeTests
{
    private const double Rate = 0.045;
    private static double Discount(int day) => Math.Exp(-Rate * day / 365);

    private static RateLattice Lattice(double volatility, double reversion, int step, params int[] days) =>
        new(new(volatility, reversion), days, step, Discount);

    [Theory]
    [InlineData(0.0, 30)]
    [InlineData(0.08, 7)]
    public void Payments_without_rights_reprice_the_supplied_curve_exactly(double reversion, int step)
    {
        DatedCash[] cash = [new(181, 4), new(365, 4), new(1096, 104)];
        var lattice = Lattice(0.012, reversion, step, 181, 365, 1096);
        // Electing the payments already due changes nothing, but sends the valuation through every node.
        ExerciseRight neutral = new(true, 181, cash, 0);
        foreach (var spread in new[] { -0.02, 0, 0.035 })
        {
            var expected = cash.Sum(c => c.Amount * Discount(c.Day) * Math.Exp(-spread * c.Day / 365));
            lattice.Value(cash, [], spread).Should().BeApproximately(expected, 1e-9);
            lattice.Value(cash, [neutral], spread).Should().BeApproximately(expected, 1e-9);
        }
    }

    /// <summary>
    /// A zero-coupon bond with one election is the bond less (or plus) a bond option, which has a closed
    /// form under Hull-White. Notice discounts the strike from settlement. An issuer cost makes it a gap option.
    /// </summary>
    [Theory]
    [InlineData(false, 0.0, 730, 730, 0.0)]
    [InlineData(false, 0.05, 730, 730, 0.0)]
    [InlineData(false, 0.03, 700, 730, 0.0)]
    [InlineData(false, 0.0, 730, 730, 1.5)]
    [InlineData(false, 0.05, 670, 730, 1.0)]
    [InlineData(true, 0.0, 730, 730, 0.0)]
    [InlineData(true, 0.05, 700, 730, 0.0)]
    public void One_election_matches_the_hull_white_bond_option(bool put, double a, int decision, int settlement, double cost)
    {
        const double sigma = 0.011;
        const int maturity = 3650;
        const double strike = 72;
        double t = decision / 365.0, near = (settlement - decision) / 365.0, far = (maturity - decision) / 365.0;
        double B(double x) => a == 0 ? x : (1 - Math.Exp(-a * x)) / a;
        var deviation = sigma * (B(far) - B(near)) * Math.Sqrt(a == 0 ? t : (1 - Math.Exp(-2 * a * t)) / (2 * a));
        double bond = 100 * Discount(maturity), fixedLeg = strike * Discount(settlement);
        // Immediate settlement makes the exercise boundary strike + cost, exactly. With notice, the cost is
        // charged on the decision date, so the boundary solves bond = strike x P(d, s) + cost numerically.
        double value;
        if (cost == 0 || near == 0)
        {
            var h = Math.Log(bond / (fixedLeg * (strike + cost) / strike)) / deviation + deviation / 2;
            value = put
                ? bond + fixedLeg * Cdf(deviation - h) - bond * Cdf(-h)
                : bond - (bond * Cdf(h) - fixedLeg * Cdf(h - deviation));
        }
        else
            value = Quadrature(a, sigma, t, near, far, bond, fixedLeg, cost, B);

        var lattice = Lattice(sigma, a, 10, decision, settlement, maturity);
        lattice.Value([new(maturity, 100)], [new(put, decision, [new(settlement, strike)], cost)], 0)
            .Should().BeApproximately(value, 0.02);
    }

    private static double Cdf(double x) => new CumulativeNormalDistribution().value(x);

    /// <summary>Integrates over the Gaussian rate factor under the decision-date forward measure.</summary>
    private static double Quadrature(double a, double sigma, double t, double near, double far, double bond, double fixedLeg,
        double cost, Func<double, double> B)
    {
        var sd = sigma * Math.Sqrt(a == 0 ? t : (1 - Math.Exp(-2 * a * t)) / (2 * a));
        var df = Math.Exp(-Rate * t);
        double Forward(double pv, double tenor, double z) => pv / df * Math.Exp(-B(tenor) * sd * z - 0.5 * Math.Pow(B(tenor) * sd, 2));
        double sum = 0;
        const int n = 40000;
        for (var i = 0; i < n; i++)
        {
            var z = -8 + 16 * (i + 0.5) / n;
            double keep = Forward(bond, far, z), called = Forward(fixedLeg, near, z);
            sum += Math.Exp(-z * z / 2) / Math.Sqrt(2 * Math.PI) * 16 / n * (keep - called > cost ? called : keep);
        }
        return df * sum;
    }

    [Theory]
    [InlineData(0.07, 0.006, 0.03)]
    [InlineData(0.05, 0.012, 0.03)]
    [InlineData(0.05, 0.012, 0.0001)]
    public void Annual_call_schedule_matches_QLNet(double coupon, double sigma, double reversion)
    {
        var today = new Date(2, Month.January, 2026);
        Settings.setEvaluationDate(today);
        var dayCount = new Actual365Fixed();
        var curve = new Handle<YieldTermStructure>(new FlatForward(today, Rate, dayCount, Compounding.Continuous));
        var schedule = new Schedule(today, today + new Period(10, TimeUnit.Years), new Period(1, TimeUnit.Years), new NullCalendar(),
            BusinessDayConvention.Unadjusted, BusinessDayConvention.Unadjusted, DateGeneration.Rule.Forward, false);
        var calls = new CallabilitySchedule();
        for (var year = 3; year < 10; year++)
            calls.Add(new Callability(new Bond.Price(100, Bond.Price.Type.Clean), Callability.Type.Call,
                today + new Period(year, TimeUnit.Years)));
        var reference = new CallableFixedRateBond(0, 100, schedule, [coupon], new Thirty360(Thirty360.Thirty360Convention.BondBasis),
            BusinessDayConvention.Unadjusted, 100, today, calls);
        reference.setPricingEngine(new TreeCallableFixedRateBondEngine(new HullWhite(curve, reversion, sigma), 400, curve));

        int Day(int year) => (today + new Period(year, TimeUnit.Years)) - today;
        var cash = Enumerable.Range(1, 10).Select(y => new DatedCash(Day(y), coupon * 100 + (y == 10 ? 100 : 0))).ToArray();
        var rights = Enumerable.Range(3, 7)
            .Select(y => new ExerciseRight(false, Day(y), [new(Day(y), coupon * 100 + 100)], 0)).ToArray();
        var lattice = Lattice(sigma, reversion, 10, cash.Select(c => c.Day).ToArray());
        lattice.Value(cash, rights, 0).Should().BeApproximately(reference.NPV(), 0.03);
    }

    [Fact]
    public void Solved_spread_reprices_and_values_the_rights_in_the_owners_direction()
    {
        DatedCash[] cash = [new(365, 6), new(730, 6), new(1095, 106)];
        var lattice = Lattice(0.01, 0.03, 15, 365, 730, 1095);
        ExerciseRight Right(bool investor, double cost) => new(investor, 365, [new(365, 106)], cost);
        var plain = lattice.SolveSpread(cash, [], 101).Spread!.Value;
        foreach (var right in new[] { Right(false, 0), Right(false, 0.75), Right(true, 0) })
        {
            var solved = lattice.SolveSpread(cash, [right], 101);
            solved.Status.Should().Be(SpreadStatus.Solved);
            lattice.Value(cash, [right], solved.Spread!.Value).Should().BeApproximately(101, 1e-8);
            (solved.Spread.Value - plain).Should().Match(d => right.HeldByInvestor ? (double)d > 0 : (double)d < 0);
        }
        lattice.SolveSpread(cash, [Right(false, 0)], 250).Status.Should().Be(SpreadStatus.PriceTooHigh);
        lattice.SolveSpread(cash, [], 0.0001).Status.Should().Be(SpreadStatus.PriceTooLow);
    }

    [Fact]
    public void Issuer_cost_can_admit_several_spreads_and_the_widest_is_chosen()
    {
        DatedCash[] cash = [new(1825, 130)];
        var lattice = Lattice(0.002, 0, 30, 90, 1825);
        ExerciseRight call = new(false, 90, [new(90, 100)], 8);
        // Tight spreads trigger the call and leave about 100, so value peaks and then falls back.
        lattice.Value(cash, [call], -0.05).Should().BeLessThan(101);
        var spread = lattice.SolveSpread(cash, [call], 103).Spread!.Value;
        lattice.Value(cash, [call], spread).Should().BeApproximately(103, 1e-8);
        spread.Should().BeApproximately(lattice.SolveSpread(cash, [], 103).Spread!.Value, 1e-4);

        // A high-yielding loan is already past its call trigger at ordinary spreads.
        DatedCash[] loan = [new(1825, 200)];
        var wide = lattice.SolveSpread(loan, [call], 103);
        wide.Status.Should().Be(SpreadStatus.Solved);
        wide.Spread!.Value.Should().BeGreaterThan(0.08);
    }

    [Fact]
    public void Invalid_models_days_and_settlements_are_refused()
    {
        DatedCash[] cash = [new(365, 100)];
        var lattice = Lattice(0.01, 0, 30, 100, 365);
        foreach (Action invalid in new Action[]
        {
            () => Lattice(0, 0, 30, 365), () => Lattice(0.01, -1, 30, 365), () => Lattice(0.01, 0, 0, 365), () => Lattice(0.01, 0, 30, 0),
            () => lattice.Value([new(51, 1)], [], 0), () => lattice.Value([new(0, 1)], [], 0), () => lattice.Value(cash, [], double.NaN),
            () => lattice.Value(cash, [new(false, 100, [], 0)], 0),
            () => lattice.Value(cash, [new(false, 365, [new(100, 1)], 0)], 0),
            () => lattice.Value(cash, [new(false, 100, [new(100, 1)], -1)], 0)
        })
            invalid.Should().Throw<ArgumentException>();
    }
}
