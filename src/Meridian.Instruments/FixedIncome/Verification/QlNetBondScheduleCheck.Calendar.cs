using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster.Schedules;
using QLNet;
using Convention = Meridian.Contracts.Calendars.BusinessDayConvention;
using QlConvention = QLNet.BusinessDayConvention;

namespace Meridian.Instruments.FixedIncome.Verification;

public sealed partial class QlNetBondScheduleCheck
{
    private const string CalendarMethod = "QLNet Schedule, governed calendar adjust/advance, FixedRateCoupon, coupon-grid time plus Actual/365 Fixed delay. " +
        QlNetBondPricingCheck.MethodDescription;

    private static bool NeedsCalendar(ScheduleSpec spec) => spec.PaymentLagBusinessDays != 0 ||
        !IsUnadjusted(spec.AccrualAdjustment) || !IsUnadjusted(spec.PaymentAdjustment) ||
        !IsUnadjusted(spec.EffectiveDateAdjustment) || !IsUnadjusted(spec.TerminationDateAdjustment);

    // Share the governed open/closed observations only. QLNet owns all rolling and counting.
    private sealed class Observations(IBusinessDayCalendar source, CancellationToken ct) : CalendarImpl
    {
        public override string name() => source.CalendarId;
        public override bool isWeekend(DayOfWeek day) => throw new NotSupportedException("A weekend mask cannot be inferred from closures.");

        public override bool isBusinessDay(Date date)
        {
            ct.ThrowIfCancellationRequested();
            var day = ToDateOnly(date);
            if (!source.Coverage.Covers(day))
                throw new ArgumentException($"Outside calendar coverage for {source.CalendarId} on {day:yyyy-MM-dd}.");
            return source.IsBusinessDay(day);
        }
    }

    private sealed class GovernedCalendar(IBusinessDayCalendar source, CancellationToken ct)
        : Calendar(new Observations(source, ct));

    private static string DescribeCalendar(IBusinessDayCalendar calendar)
    {
        var version = calendar is HolidayBusinessDayCalendar holidays ? $" v{holidays.Version}" : "";
        return FormattableString.Invariant($"{calendar.CalendarId}{version} ({calendar.ContentHash}, coverage {calendar.Coverage.From:yyyy-MM-dd}..{calendar.Coverage.To:yyyy-MM-dd})");
    }

    private static BondScheduleIndependentCheckResult CheckCalendarSchedule(BondScheduleIndependentCheckInput input,
        ContractPlan plan, Date settlement, CancellationToken ct)
    {
        var spec = input.Spec;
        var calendars = new Dictionary<IBusinessDayCalendar, Calendar>(ReferenceEqualityComparer.Instance);
        Calendar Resolve(BusinessDayAdjustment? adjustment)
        {
            var source = adjustment?.Calendar ?? throw new ArgumentException("A governed calendar is required.");
            if (!calendars.TryGetValue(source, out var calendar))
                calendars[source] = calendar = new GovernedCalendar(source, ct);
            return calendar;
        }

        Date Adjust(Date date, BusinessDayAdjustment? adjustment) => IsUnadjusted(adjustment) ? date :
            Resolve(adjustment).adjust(date, adjustment!.Convention switch
            {
                Convention.Following => QlConvention.Following,
                Convention.ModifiedFollowing => QlConvention.ModifiedFollowing,
                Convention.Preceding => QlConvention.Preceding,
                Convention.ModifiedPreceding => QlConvention.ModifiedPreceding,
                _ => throw new ArgumentException("Unsupported business-day convention.")
            });

        var raw = plan.Grid;
        var count = raw is null ? 1 : raw.Count - 1;
        var start = Adjust(ToQl(input.IssueDate), spec.EffectiveDateAdjustment ?? spec.AccrualAdjustment);
        // The February exception in 30E/360 ISDA uses the last accrual end, before payment lag.
        var termination = Adjust(ToQl(input.MaturityDate), spec.TerminationDateAdjustment ?? spec.AccrualAdjustment);
        var actual = new Actual365Fixed();
        var dc = raw is null ? null : MapDayCount(input.DayCount, ToDateOnly(termination), raw);
        var ratio = raw is null ? null : new CouponPeriodRatioDayCounter(dc!, spec.Tenor.PeriodsPerYear!.Value);
        var contractual = raw is null ? [] : plan.BuildBond().cashflows().OfType<Coupon>().ToArray();
        var amounts = new SortedDictionary<DateOnly, (decimal Interest, decimal Principal)>();
        var prices = new List<BondPricingCashFlow>();
        var floating = new List<FloatingRateCoupon>();
        var spreadPrices = new List<BondPricingCashFlow>();
        var dates = new Dictionary<DateOnly, (DateOnly Start, DateOnly End, decimal Time)>();
        var accrued = 0d;
        var elapsed = 0d;
        for (var i = 1; i <= count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var final = i == count;
            var end = final ? termination : Adjust(raw![i], spec.AccrualAdjustment);
            if (end <= start)
                throw new ArgumentException("Adjusted accrual boundaries collapse.");
            var pay = spec.PaymentLagBusinessDays == 0 ? Adjust(end, spec.PaymentAdjustment)
                : Resolve(spec.PaymentAdjustment).advance(end, spec.PaymentLagBusinessDays, TimeUnit.Days);
            var time = actual.yearFraction(settlement, pay);
            var interest = 0d;
            var spreadInterest = 0d;
            if (!input.ZeroCoupon && end > settlement)
            {
                // Regular coupons use their adjusted span. For a stub, QLNet supplies the
                // notional reference dates from its independently generated contractual grid.
                var refStart = raw!.isRegular(i) ? start : contractual[i - 1].referencePeriodStart;
                var refEnd = raw.isRegular(i) ? end : contractual[i - 1].referencePeriodEnd;
                DayCounter basis = input.CouponCashBasis == "Level" ? ratio! : dc!;
                Coupon coupon = plan.Floating is { } leg
                    ? leg.Create(pay, start, end, refStart, refEnd, basis, 0d)
                    : new FixedRateCoupon(pay, Face, (double)input.AnnualCouponRate, basis, start, end, refStart, refEnd);
                if (coupon is FloatingRateCoupon floater && pay > settlement)
                {
                    floating.Add(floater);
                    spreadInterest = WithoutResidue(plan.Floating!.Create(pay, start, end, refStart, refEnd, basis, OneBasisPoint).amount());
                }
                // A coupon paid before its accrual ends (Preceding) is history: only its grid time still matters,
                // and a floating fixing for it may no longer be retained.
                interest = pay > settlement ? WithoutResidue(coupon.amount()) : 0d;
                if (!double.IsFinite(interest) || interest < 0)
                    throw new ArgumentException("Invalid coupon amount.");
                if (start < settlement && pay > settlement)
                    accrued = coupon.accruedAmount(settlement);
                if (input.Convention == BondYieldConvention.NominalPeriodic)
                {
                    var from = start > settlement ? start : settlement;
                    var full = ratio!.yearFraction(from, end, refStart, refEnd);
                    time = elapsed + (pay < end ? ratio.yearFraction(from, pay, refStart, refEnd)
                        : full + actual.yearFraction(end, pay));
                    elapsed += full;
                }
            }
            if (pay > settlement)
            {
                if (!input.ZeroCoupon && end <= settlement)
                    throw new ArgumentException("Settlement inside the delayed coupon window requires entitlement rules.");
                var date = ToDateOnly(pay);
                var principal = final ? 100m : 0m;
                if (plan.Floating is not null)
                    spreadPrices.Add(new((decimal)spreadInterest + principal, (decimal)time));
                if (interest > 0 || final)
                {
                    if (!double.IsFinite(time) || time <= 0)
                        throw new ArgumentException("Invalid coupon or discount time.");
                    amounts.Add(date, (ToDecimal(interest), principal));
                    dates.Add(date, (ToDateOnly(start), ToDateOnly(end), (decimal)time));
                    prices.Add(new((decimal)interest + principal, (decimal)time));
                }
            }
            start = end;
        }

        var method = DescribeMethod(input) + $" Lag {spec.PaymentLagBusinessDays} business days. " +
            string.Join(", ", calendars.Keys.Select(DescribeCalendar));
        var pricing = QlNetBondPricingCheck.Reprice(new(prices, input.Convention, input.PaymentsPerYear,
            input.AnnualYield, input.MeridianMeasures), input.CleanPrice + ToDecimal(accrued), ct);
        if (pricing.Status is BondPricingIndependentCheckStatus.Unavailable or BondPricingIndependentCheckStatus.NotComparable)
            return new(pricing.Status, pricing.Engine, pricing.EngineVersion, method, [], [], pricing.Reason);

        var byPayment = input.MeridianCashFlows.ToLookup(f => f.PaymentDate);
        var flows = CompareAmounts(input, amounts).Select(flow =>
        {
            if (flow.MeridianPaymentDate is not { } date || !dates.TryGetValue(date, out var expected))
                return flow;
            var observed = byPayment[date].ToArray();
            return flow with
            {
                Matches = flow.Matches && observed.Length == 1 && observed[0].AccrualStart == expected.Start
                    && observed[0].AccrualEnd == expected.End && Math.Abs(observed[0].TimeInYears - expected.Time) <= 1e-10m
            };
        }).ToArray();
        var comparisons = pricing.Comparisons.Select(c => c.Measure == "YieldFromDirtyPrice"
            ? c with { Measure = "YieldFromCleanPrice" } : c).ToList();
        var dirty = comparisons.Single(c => c.Measure == "DirtyPrice").Independent;
        comparisons.Add(Compare("AccruedInterest", input.AccruedInterest, accrued, AccruedTolerance));
        comparisons.Add(Compare("CleanPrice", input.CleanPrice, (double)dirty - accrued, PriceTolerance));
        if (plan.Floating is not null && input.Floating!.SpreadDv01 is { } spreadDv01)
        {
            if (!QlNetBondPricingCheck.TryDirtyPrice(spreadPrices, input.Convention, input.PaymentsPerYear, input.AnnualYield, out var bumped)
                || !QlNetBondPricingCheck.TryDirtyPrice(prices, input.Convention, input.PaymentsPerYear, input.AnnualYield, out var unbumped))
                throw new ArgumentException("The spread sensitivity cannot be discounted.");
            comparisons.Add(Compare("SpreadDv01", spreadDv01, bumped - unbumped, Dv01Tolerance));
        }
        var floatingCoupons = plan.Floating is null ? null : CompareFloatingCoupons(input, floating);
        var issues = comparisons.Where(c => !c.WithinTolerance).Select(c => c.Measure)
            .Concat(flows.Where(f => !f.Matches).Select(f => $"Flow {f.MeridianPaymentDate ?? f.IndependentPaymentDate:yyyy-MM-dd}"))
            .Concat((floatingCoupons ?? []).Where(c => !c.Matches).Select(c => $"Reset {c.ResetDate:yyyy-MM-dd}")).ToArray();
        return ForFloating(new(issues.Length == 0 ? BondPricingIndependentCheckStatus.Agreed : BondPricingIndependentCheckStatus.Diverged,
            pricing.Engine, pricing.EngineVersion, method, comparisons, flows,
            issues.Length == 0 ? null : "Differences in " + string.Join(", ", issues)), floatingCoupons);
    }
}
