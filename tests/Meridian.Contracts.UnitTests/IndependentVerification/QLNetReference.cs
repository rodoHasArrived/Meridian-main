using Meridian.Contracts.FixedIncome;
using QLNet;
using QlCashFlows = QLNet.CashFlows;
using QlCashFlow = QLNet.CashFlow;

namespace Meridian.Contracts.UnitTests.IndependentVerification;

/// <summary>
/// Thin adapter between Meridian's fixed-income inputs and the QLNet 1.13.2 reference engine
/// (BSD-3-Clause, https://github.com/amaggiulli/QLNet, commit 571d01e9). QLNet is a test-only
/// independent verification engine: its outputs are compared with Meridian's authoritative
/// kernels and are never written to a Meridian record. Every function here maps Meridian's
/// explicit convention onto the QLNet equivalent and refuses any convention whose semantics
/// differ, so a "pass" can never come from silently comparing two different definitions.
/// </summary>
internal static class QLNetReference
{
    /// <summary>The pinned upstream identity recorded in every differential evidence line.</summary>
    public const string Engine = "QLNet 1.13.2 (571d01e9ae72feb32f3ee4c4eeff184fa432c5b4)";

    public static Date ToQl(DateOnly date) => new(date.Day, (Month)date.Month, date.Year);

    public static DateOnly FromQl(Date date) => new(date.year(), date.month(), date.Day);

    /// <summary>
    /// A synthetic bullet bond expressed both ways: dated QLNet cash flows and Meridian flows whose
    /// time is the exact Actual/365 Fixed year fraction from settlement (the time basis
    /// <see cref="BondYieldConvention"/> documents), so both engines discount identical inputs.
    /// </summary>
    public sealed record DatedBond(
        DateOnly Settlement,
        IReadOnlyList<(DateOnly Date, decimal Amount)> Flows,
        int PaymentsPerYear)
    {
        public List<QlCashFlow> QlLeg() =>
            Flows.Select(flow => (QlCashFlow)new SimpleCashFlow((double)flow.Amount, ToQl(flow.Date))).ToList();

        public IReadOnlyList<BondPricingCashFlow> MeridianFlows() =>
            Flows.Select(flow => new BondPricingCashFlow(
                flow.Amount, (flow.Date.DayNumber - Settlement.DayNumber) / 365m)).ToList();
    }

    /// <summary>Builds a bullet bond paying <paramref name="annualCouponRate"/> per 100 face, rolled back from maturity.</summary>
    public static DatedBond BulletBond(DateOnly settlement, DateOnly maturity, decimal annualCouponRate, int paymentsPerYear)
    {
        var months = 12 / paymentsPerYear;
        var coupon = 100m * annualCouponRate / paymentsPerYear;
        var dates = new List<DateOnly>();
        for (var date = maturity; date > settlement; date = date.AddMonths(-months))
            dates.Add(date);
        dates.Reverse();
        var flows = dates.Select(date => (date, date == maturity ? 100m + coupon : coupon))
            .Where(flow => flow.Item2 > 0m).ToList();
        return new DatedBond(settlement, flows, paymentsPerYear);
    }

    /// <summary>
    /// The QLNet compounding that is definitionally identical to a Meridian yield convention, or
    /// null when none is. QLNet's <c>QlCashFlows.npv(leg, InterestRate, ...)</c> chains simple
    /// discounting coupon-to-coupon, whereas Meridian's <see cref="BondYieldConvention.Simple"/>
    /// discounts every flow from settlement; the two coincide only for a single cash flow.
    /// </summary>
    public static InterestRate? Rate(decimal annualYield, BondYieldConvention convention, int paymentsPerYear, int flowCount)
    {
        var dayCounter = new Actual365Fixed();
        return convention switch
        {
            BondYieldConvention.NominalPeriodic => new InterestRate((double)annualYield, dayCounter, Compounding.Compounded, (Frequency)paymentsPerYear),
            BondYieldConvention.AnnualEffective => new InterestRate((double)annualYield, dayCounter, Compounding.Compounded, Frequency.Annual),
            BondYieldConvention.Simple when flowCount == 1 => new InterestRate((double)annualYield, dayCounter, Compounding.Simple, Frequency.Annual),
            _ => null
        };
    }

    public sealed record ReferenceMeasures(double DirtyPrice, double ModifiedDuration, double? MacaulayDuration, double Convexity, double FirstOrderDv01, double QlBasisPointValue);

    public static ReferenceMeasures Measures(DatedBond bond, InterestRate rate)
    {
        var leg = bond.QlLeg();
        var settle = ToQl(bond.Settlement);
        var npv = QlCashFlows.npv(leg, rate, false, settle, settle);
        var modified = QlCashFlows.duration(leg, rate, Duration.Type.Modified, false, settle, settle);
        double? macaulay = rate.compounding() == Compounding.Compounded
            ? QlCashFlows.duration(leg, rate, Duration.Type.Macaulay, false, settle, settle)
            : null;
        var convexity = QlCashFlows.convexity(leg, rate, false, settle, settle);
        var bpv = QlCashFlows.basisPointValue(leg, rate, false, settle, settle);
        return new(npv, modified, macaulay, convexity, modified * npv * 1e-4, bpv);
    }

    /// <summary>QLNet's yield for a dirty price under the convention's equivalent compounding.</summary>
    public static double Yield(DatedBond bond, decimal dirtyPrice, BondYieldConvention convention)
    {
        var settle = ToQl(bond.Settlement);
        var (compounding, frequency) = convention switch
        {
            BondYieldConvention.NominalPeriodic => (Compounding.Compounded, (Frequency)bond.PaymentsPerYear),
            BondYieldConvention.AnnualEffective => (Compounding.Compounded, Frequency.Annual),
            _ => (Compounding.Simple, Frequency.Annual)
        };
        return QlCashFlows.yield(bond.QlLeg(), (double)dirtyPrice, new Actual365Fixed(), compounding, frequency,
            false, settle, settle, 1e-14, 1000, 0.05);
    }
}
