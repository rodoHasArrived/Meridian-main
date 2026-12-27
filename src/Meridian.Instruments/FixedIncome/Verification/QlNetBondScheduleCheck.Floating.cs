using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;
using QLNet;
using QlDate = QLNet.Date;

namespace Meridian.Instruments.FixedIncome.Verification;

/// <summary>
/// Floating coupons. Reused upstream code: <c>FloatingRateCoupon</c> (rate, amount, accrual),
/// <c>CappedFlooredCoupon</c> (cap/floor decomposition into caplets and floorlets),
/// <c>BlackIborCouponPricer</c> with a zero normal volatility (intrinsic value, valid for negative
/// strikes), <c>LinearInterpolation</c> (projected fixings) and <c>InterestRateIndex.fixing</c>
/// (observed-versus-forecast dispatch on the evaluation date).
/// </summary>
public sealed partial class QlNetBondScheduleCheck
{
    public const string FloatingMethodDescription =
        "QLNet FloatingRateCoupon/CappedFlooredCoupon with BlackIborCouponPricer (zero normal volatility: intrinsic caps and floors); " +
        "retained fixings on or before the economic date, QLNet LinearInterpolation of the retained forward curve after it. ";

    internal const decimal FloatingRateTolerance = 0.00000000001m; // 1e-11 as an annual fraction
    private const double OneBasisPoint = 0.0001d;

    private static string DescribeMethod(BondScheduleIndependentCheckInput input)
        => (input.Floating is null ? string.Empty : FloatingMethodDescription) + (NeedsCalendar(input.Spec) ? CalendarMethod : MethodDescription);

    private static BondScheduleIndependentCheckResult ForFloating(BondScheduleIndependentCheckResult result,
        IReadOnlyList<BondScheduleFloatingCouponComparison>? coupons)
        => coupons is null ? result : result with { FloatingCoupons = coupons, Scope = BondScheduleIndependentCheckResult.FloatingDisclaimer };

    private static bool TryValidateFloating(BondScheduleFloatingTerms terms, out string? reason)
    {
        reason = null;
        if (terms.RateUnit is not (SecurityCouponRateUnit.Percent or SecurityCouponRateUnit.Fraction)
            || terms.ObservedFixings.Any(static f => f.Unit is not (SecurityCouponRateUnit.Percent or SecurityCouponRateUnit.Fraction)))
            return Fail("Floating rates require an explicit Percent or Fraction unit.", out reason);
        if (terms.CapRate < terms.FloorRate)
            return Fail("The declared floor rate exceeds the cap rate.", out reason);
        if (terms.ObservedFixings.GroupBy(static f => f.ResetDate).Any(static g => g.Count() > 1))
            return Fail("More than one observed fixing is supplied for one reset date.", out reason);
        var points = terms.ForwardCurve?.Points ?? [];
        if (points.GroupBy(static p => p.Date).Any(static g => g.Count() > 1))
            return Fail("The forward curve carries more than one rate for one date.", out reason);
        // The curve contract stores fractions but documents values above 1 as percentages; guessing a unit would hide a real error.
        if (points.Any(static p => Math.Abs(p.Rate) > 1m))
            return Fail("The forward curve carries a rate above 1, so its unit is ambiguous.", out reason);
        return true;
    }

    /// <summary>
    /// QLNet adds floorlets to a rate it first scales by the accrual period, so a coupon floored at zero can come out
    /// around -1e-18. Drop only what rounds to zero at Meridian's twelve decimals; larger negatives stay visible.
    /// </summary>
    private static double WithoutResidue(double amount) => amount is < 0d and > -5e-13 ? 0d : amount;

    private static double ToFraction(decimal rate, SecurityCouponRateUnit unit)
        => unit == SecurityCouponRateUnit.Percent ? (double)rate / 100d : (double)rate;

    private static IReadOnlyList<BondScheduleFloatingCouponComparison> CompareFloatingCoupons(
        BondScheduleIndependentCheckInput input, IEnumerable<FloatingRateCoupon> coupons)
    {
        var economicDate = input.Floating!.EconomicDate;
        var meridian = input.MeridianCashFlows.ToLookup(static flow => flow.AccrualStart);
        var seen = new HashSet<DateOnly>();
        var comparisons = new List<BondScheduleFloatingCouponComparison>();
        foreach (var coupon in coupons)
        {
            var reset = ToDateOnly(coupon.fixingDate());
            seen.Add(reset);
            var index = ToDecimal(coupon.indexFixing());
            var rate = ToDecimal(coupon.rate());
            var spreadBps = ToDecimal(coupon.spread() * 10_000d);
            var observed = reset <= economicDate;
            var flows = meridian[reset].ToArray();
            // Meridian omits a coupon that pays nothing; there is no evidence row to compare.
            if (flows.Length == 0 && rate == 0m)
                continue;
            var reported = flows.Length == 1 ? flows[0].FloatingCoupon : null;
            var matches = reported is not null && reported.ResetDate == reset && reported.IsObserved == observed
                && Math.Abs(reported.SpreadBps - spreadBps) <= FloatingRateTolerance * 10_000m
                && Math.Abs(reported.IndexRate - index) <= FloatingRateTolerance
                && Math.Abs(reported.CouponRate - rate) <= FloatingRateTolerance;
            comparisons.Add(new(reset, reported?.IsObserved, observed, reported?.IndexRate, index, reported?.CouponRate, rate,
                FloatingRateTolerance, matches)
            { MeridianSpreadBps = reported?.SpreadBps, IndependentSpreadBps = spreadBps });
        }
        foreach (var flow in input.MeridianCashFlows.Where(flow => !seen.Contains(flow.AccrualStart)))
            comparisons.Add(new(flow.AccrualStart, flow.FloatingCoupon?.IsObserved, null, flow.FloatingCoupon?.IndexRate, null,
                flow.FloatingCoupon?.CouponRate, null, FloatingRateTolerance, false)
            { MeridianSpreadBps = flow.FloatingCoupon?.SpreadBps });
        return comparisons;
    }

    /// <summary>Builds QLNet floating coupons over the periods and reference dates QLNet generated for the contract.</summary>
    private sealed class FloatingLeg(BondScheduleFloatingTerms terms, QlDate settlement, QlDate issue, Func<Bond> periods, DayCounter accrual)
    {
        private readonly RetainedIndex _index = new(terms, settlement);
        private readonly BlackIborCouponPricer _pricer =
            new(new Handle<OptionletVolatilityStructure>(new ZeroNormalVolatility(ToQl(terms.EconomicDate))));

        public Bond BuildBond(double spreadBump) => new(0, new NullCalendar(), issue,
            [.. periods().cashflows().OfType<Coupon>().Select(c => (CashFlow)Create(c.date(), c.accrualStartDate(), c.accrualEndDate(),
                c.referencePeriodStart, c.referencePeriodEnd, accrual, spreadBump))]);

        public FloatingRateCoupon Create(QlDate pay, QlDate start, QlDate end, QlDate refStart, QlDate refEnd, DayCounter basis, double spreadBump)
        {
            var coupon = new FloatingRateCoupon(pay, Face, start, end, 0, _index, 1d,
                (double)terms.SpreadBps / 10_000d + spreadBump, refStart, refEnd, basis);
            if (terms.CapRate is not null || terms.FloorRate is not null)
                coupon = new CappedFlooredCoupon(coupon,
                    terms.CapRate is { } cap ? ToFraction(cap, terms.RateUnit) : null,
                    terms.FloorRate is { } floor ? ToFraction(floor, terms.RateUnit) : null);
            coupon.setPricer(_pricer);
            return coupon;
        }
    }

    /// <summary>
    /// A QLNet index over one calculation's retained evidence. The parameterless base constructor keeps it out of
    /// QLNet's <c>IndexManager</c>, a process-wide, unsynchronized fixing store that concurrent requests would share.
    /// </summary>
    private sealed class RetainedIndex : IborIndex
    {
        private readonly BondScheduleFloatingTerms _terms;
        private readonly Calendar _calendar = new NullCalendar();
        private readonly double[] _dates;
        private readonly double[] _rates;
        private readonly LinearInterpolation? _forward;

        public RetainedIndex(BondScheduleFloatingTerms terms, QlDate settlement)
        {
            _terms = terms;
            name_ = familyName_ = terms.IndexName;
            tenor_ = new Period(1, TimeUnit.Days);
            fixingDays_ = 0;
            dayCounter_ = new Actual365Fixed();
            // The pricer multiplies and divides by this curve's discount factor; a zero rate keeps it at one.
            termStructure_ = new Handle<YieldTermStructure>(new FlatForward(settlement, 0d, dayCounter_));
            var points = (terms.ForwardCurve?.Points ?? []).OrderBy(static p => p.Date).ToArray();
            _dates = [.. points.Select(static p => (double)p.Date.DayNumber)];
            _rates = [.. points.Select(static p => (double)p.Rate)];
            _forward = points.Length < 2 ? null : new LinearInterpolation([.. _dates], _dates.Length, [.. _rates]);
        }

        public override Calendar fixingCalendar() => _calendar;

        public override double? pastFixing(QlDate fixingDate)
        {
            var date = ToDateOnly(fixingDate);
            return _terms.ObservedFixings.SingleOrDefault(f => f.ResetDate == date) is { } fixing ? ToFraction(fixing.Rate, fixing.Unit) : null;
        }

        public override double forecastFixing(QlDate fixingDate)
        {
            var date = ToDateOnly(fixingDate);
            // QLNet falls back to a forecast when today's fixing is missing; an already-reset coupon must never be projected.
            if (date <= _terms.EconomicDate)
                throw new ArgumentException(FormattableString.Invariant($"No observed fixing is retained for the reset on {date:yyyy-MM-dd}."));
            if (_dates.Length == 0)
                throw new ArgumentException("A retained forward curve is required to project future resets.");
            double day = date.DayNumber;
            return day <= _dates[0] ? _rates[0] : day >= _dates[^1] ? _rates[^1] : _forward!.value(day);
        }
    }

    /// <summary>Zero normal volatility: QLNet's Bachelier formula then returns intrinsic value for any strike sign.</summary>
    private sealed class ZeroNormalVolatility(QlDate reference)
        : ConstantOptionletVolatility(reference, new NullCalendar(), QLNet.BusinessDayConvention.Unadjusted, 0d, new Actual365Fixed())
    {
        public override VolatilityType volatilityType() => VolatilityType.Normal;
    }
}
