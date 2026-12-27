using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;
using QLNet;
using MeridianBusinessDayConvention = Meridian.Contracts.Calendars.BusinessDayConvention;
using MeridianBusinessDayAdjustment = Meridian.Contracts.Calendars.BusinessDayAdjustment;
using QlBusinessDayConvention = QLNet.BusinessDayConvention;
using QlDate = QLNet.Date;

namespace Meridian.Instruments.FixedIncome.Verification;

/// <summary>
/// Schedule-level independent check: rebuilds a fixed-rate, zero-coupon or floating-rate bond from its declared
/// terms as a QLNet <c>FixedRateBond</c>, <c>ZeroCouponBond</c> or <c>Bond</c> of <c>FloatingRateCoupon</c>s (BSD-3-Clause, a C# port of
/// QuantLib) and compares the generated coupon schedule, coupon amounts, accrued interest, prices,
/// re-solved yield, durations, convexity and DV01 with what Meridian reported.
/// </summary>
/// <remarks>
/// <para>
/// Reused upstream code: QLNet <c>Schedule</c> (date generation), <c>FixedRateLeg</c>/<c>FixedRateCoupon</c>
/// (coupon amounts and accrual), the QLNet day counters (30/360 bond basis, 30E/360, 30E/360 ISDA,
/// Actual/360, Actual/365 Fixed, Actual/Actual ISDA and ISMA), <c>CashFlows</c> stepwise discounting
/// and <c>BondFunctions</c> (dirty/clean price, yield solve, duration, convexity).
/// </para>
/// <para>
/// Convention alignment, not shared arithmetic: Meridian's nominal periodic yield discounts on the
/// coupon grid, so each period counts as one compounding period and a partial period as the
/// declared day-count ratio of its part to the whole. QLNet expresses this through a day counter,
/// so <see cref="CouponPeriodRatioDayCounter"/> supplies year fractions
/// <c>dc(d1, d2) / dc(refStart, refEnd) / f</c> with QLNet's own day counter and QLNet's own
/// reference periods. The same counter supplies <c>Level</c> coupon cash (a regular period pays
/// exactly coupon / f). Every other figure is QLNet's.
/// </para>
/// <para>
/// Out of scope (reported as <see cref="BondPricingIndependentCheckStatus.NotComparable"/>): business-day
/// adjusted ICMA accruals, long stubs, IMM or non-anchor rolls, compounded month-end anchors,
/// day counts without a QLNet equivalent, simple-yield coupon bonds, and exercise scenarios. Floating
/// coupons (see the <c>Floating</c> part) reset at accrual start with unit gearing and intrinsic bounds.
/// QLNet uses binary floating point; tolerances below are per measure and looser than Meridian's
/// twelve-decimal rounding. Provenance: docs/reference/third-party-components.md.
/// </para>
/// </remarks>
public sealed partial class QlNetBondScheduleCheck : IBondScheduleIndependentCheck
{
    public const string MethodDescription =
        "QLNet Schedule + FixedRateBond/ZeroCouponBond from declared terms (NullCalendar, Unadjusted); QLNet day counters and accrual; " +
        "BondFunctions dirty/clean price, yield (accuracy 1e-14), duration and convexity with QLNet stepwise discounting on the coupon-period grid.";

    // Per-measure tolerances. Amounts and prices are per 100 face; yields are annual fractions; durations in years.
    internal const decimal CashFlowTolerance = 0.000000001m;     // 1e-9 per 100 face
    internal const decimal AccruedTolerance = 0.000000001m;      // 1e-9 per 100 face
    internal const decimal PriceTolerance = 0.000001m;           // 1e-6 per 100 face
    internal const decimal YieldTolerance = 0.000000001m;        // 1e-9 (0.00001 bp)
    internal const decimal DurationTolerance = 0.000001m;        // 1e-6 years
    internal const decimal ConvexityRelativeTolerance = 0.00001m; // 1e-5 of convexity
    internal const decimal Dv01Tolerance = 0.00000001m;          // 1e-8 per 100 face

    private const double Face = 100d;

    public BondScheduleIndependentCheckResult Check(BondScheduleIndependentCheckInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var engine = QlNetBondPricingCheck.EngineName;
        var version = QlNetBondPricingCheck.EngineVersion;
        if (ct.IsCancellationRequested)
            return BondScheduleIndependentCheckResult.Unavailable(engine, version, "The independent check was cancelled.");
        var method = DescribeMethod(input);
        var previous = Settings.evaluationDate();
        // Floating coupons, indexes and pricers subscribe to each other and to process-wide lists; nothing here
        // outlives the call or needs notifying, so skip that bookkeeping on this thread.
        using var quiet = input.Floating is null ? default : WeakEventSource.SuppressNotifications();
        try
        {
            if (!TryMapContract(input, out var plan, out var reason))
                return BondScheduleIndependentCheckResult.NotComparable(engine, version, method, reason!);
            var settlement = ToQl(input.SettlementDate);
            // QLNet's evaluation date is thread-static; every call below also passes settlement explicitly.
            // For floating bonds it separates observed resets from projected ones, so it is the economic date.
            Settings.setEvaluationDate(input.Floating is { } floating ? ToQl(floating.EconomicDate) : settlement);
            if (NeedsCalendar(input.Spec))
                return CheckCalendarSchedule(input, plan, settlement, ct);
            var bond = plan.BuildBond();
            ct.ThrowIfCancellationRequested();

            var flows = CompareFlows(input, bond, settlement);
            var floatingCoupons = plan.Floating is null ? null : CompareFloatingCoupons(input,
                bond.cashflows().OfType<FloatingRateCoupon>().Where(coupon => coupon.date() > settlement));
            var yield = (double)input.AnnualYield;
            var rate = new InterestRate(yield, plan.DiscountDayCounter, plan.Compounding, plan.Frequency);
            var accrued = bond.accruedAmount(settlement);
            var dirty = BondFunctions.dirtyPrice(bond, rate, settlement);
            var clean = BondFunctions.cleanPrice(bond, rate, settlement);
            // QLNet's "Simple" duration is the PV-weighted mean time, which is Meridian's Macaulay definition
            // for every yield convention; QLNet's Macaulay type is defined only for compounded rates.
            var macaulay = BondFunctions.duration(bond, rate, Duration.Type.Simple, settlement);
            var modified = BondFunctions.duration(bond, rate, Duration.Type.Modified, settlement);
            var convexity = BondFunctions.convexity(bond, rate, settlement);
            var dv01 = modified * dirty * 0.0001d;
            ct.ThrowIfCancellationRequested();
            // QLNet's bracketing grows its step from the guess, so an exactly-zero guess cannot bracket a root
            // at zero; the guess only seeds the search and never decides the solved value.
            var guess = Math.Abs(yield) < 1e-4 ? 0.01d : yield;
            var solved = BondFunctions.yield(bond, (double)input.CleanPrice, plan.DiscountDayCounter, plan.Compounding,
                plan.Frequency, settlement, 1e-14, 500, guess);

            var meridian = input.MeridianMeasures;
            var convexityTolerance = Math.Max(0.000001m, Math.Abs(meridian.Convexity) * ConvexityRelativeTolerance);
            List<BondPricingMeasureComparison> comparisons =
            [
                Compare("AccruedInterest", input.AccruedInterest, accrued, AccruedTolerance),
                Compare("DirtyPrice", meridian.DirtyPrice, dirty, PriceTolerance),
                Compare("CleanPrice", input.CleanPrice, clean, PriceTolerance),
                Compare("YieldFromCleanPrice", input.AnnualYield, solved, YieldTolerance),
                Compare("MacaulayDuration", meridian.MacaulayDuration, macaulay, DurationTolerance),
                Compare("ModifiedDuration", meridian.ModifiedDuration, modified, DurationTolerance),
                Compare("Convexity", meridian.Convexity, convexity, convexityTolerance),
                Compare("Dv01", meridian.Dv01, dv01, Dv01Tolerance)
            ];
            if (plan.Floating is { } coupons && input.Floating!.SpreadDv01 is { } spreadDv01)
                comparisons.Add(Compare("SpreadDv01", spreadDv01,
                    BondFunctions.dirtyPrice(coupons.BuildBond(OneBasisPoint), rate, settlement) - dirty, Dv01Tolerance));
            var failedMeasures = comparisons.Where(static c => !c.WithinTolerance).Select(static c => c.Measure).ToList();
            var failedFlows = flows.Count(static f => !f.Matches);
            var failedResets = floatingCoupons?.Count(static c => !c.Matches) ?? 0;
            var status = failedMeasures.Count == 0 && failedFlows == 0 && failedResets == 0
                ? BondPricingIndependentCheckStatus.Agreed
                : BondPricingIndependentCheckStatus.Diverged;
            string? why = null;
            if (status == BondPricingIndependentCheckStatus.Diverged)
            {
                var parts = new List<string>();
                if (failedFlows > 0)
                    parts.Add($"{failedFlows} cash-flow date(s) differ");
                if (failedResets > 0)
                    parts.Add($"{failedResets} floating reset(s) differ");
                if (failedMeasures.Count > 0)
                    parts.Add("measures outside tolerance: " + string.Join(", ", failedMeasures));
                why = string.Join("; ", parts) + ".";
            }
            return ForFloating(new(status, engine, version, method, comparisons, flows, why), floatingCoupons);
        }
        catch (OperationCanceledException)
        {
            return BondScheduleIndependentCheckResult.Unavailable(engine, version, "The independent check was cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // QLNet reports precondition failures and non-bracketed solves through exceptions; an engine
            // refusal must never fail or alter the Meridian calculation.
            return BondScheduleIndependentCheckResult.NotComparable(engine, version, method,
                "QLNet refused the contract: " + ex.Message);
        }
        finally
        {
            Settings.setEvaluationDate(previous);
        }
    }

    /// <summary>The QLNet objects one declared contract maps to.</summary>
    private sealed record ContractPlan(
        Func<Bond> BuildBond,
        DayCounter DiscountDayCounter,
        Compounding Compounding,
        Frequency Frequency, Schedule? Grid = null, FloatingLeg? Floating = null);

    private static bool TryMapContract(BondScheduleIndependentCheckInput input, out ContractPlan plan, out string? reason)
    {
        plan = null!;
        reason = null;
        if (input.MaturityDate <= input.IssueDate || input.SettlementDate < input.IssueDate || input.SettlementDate >= input.MaturityDate)
            return Fail("Settlement must fall within the bond's life.", out reason);
        if (input.CleanPrice <= 0m || input.AnnualCouponRate < 0m)
            return Fail("A positive clean price and nonnegative coupon are required.", out reason);
        var spec = input.Spec;
        if (spec.EffectiveDate != input.IssueDate || spec.TerminationDate != input.MaturityDate)
            return Fail("The declared schedule does not span issue to maturity.", out reason);
        if (spec.PaymentLagBusinessDays is < 0 or > 3660 || (spec.PaymentLagBusinessDays > 0 && spec.PaymentAdjustment?.Calendar is null))
            return Fail("Payment lag must be 0–3660 business days and positive lags require a calendar.", out reason);
        if (!input.ZeroCoupon && input.DayCount == DayCountConvention.ActualActualIcma &&
            (!IsUnadjusted(spec.AccrualAdjustment) || !IsUnadjusted(spec.EffectiveDateAdjustment) || !IsUnadjusted(spec.TerminationDateAdjustment)))
            return Fail("Adjusted ICMA reference periods are not mapped.", out reason);

        if (NeedsCalendar(spec) && input.Compatibility != BondEconomicsCompatibility.Current)
            return Fail("Legacy calendar discounting is not mapped.", out reason);
        if (NeedsCalendar(spec) && input.ZeroCoupon && spec.Tenor.Unit != ScheduleTenorUnit.Term)
            return Fail("Calendar-adjusted zero coupons require an at-maturity tenor.", out reason);
        if (input.ZeroCoupon)
            return TryMapZero(input, out plan, out reason);

        if (spec.Tenor.Unit is not (ScheduleTenorUnit.Month or ScheduleTenorUnit.Year)
            || spec.Tenor.PeriodsPerYear is not { } periodsPerYear || ToFrequency(periodsPerYear) is not { } frequency)
            return Fail("Only 1, 2, 3, 4, 6 or 12 coupons per year are re-derived.", out reason);
        if (input.Convention == BondYieldConvention.NominalPeriodic && input.PaymentsPerYear != periodsPerYear)
            return Fail("The compounding frequency differs from the declared coupon frequency.", out reason);
        if (input.Convention == BondYieldConvention.Simple)
            return Fail("Simple-yield pricing of coupon bonds has no stepwise QLNet equivalent.", out reason);
        if (spec.StubPolicy == ScheduleStubPolicy.Long)
            return Fail("Long stubs are not re-derived; QLNet's generation rules produce short stubs.", out reason);
        var anchor = spec.Direction == ScheduleDirection.Forward
            ? spec.FirstRegularDate ?? spec.EffectiveDate
            : spec.LastRegularDate ?? spec.TerminationDate;
        bool endOfMonth;
        switch (spec.Roll.Kind)
        {
            case ScheduleRollKind.AnchorDay:
                endOfMonth = false;
                break;
            case ScheduleRollKind.FixedDay when spec.Roll.DayOfMonth == anchor.Day:
                endOfMonth = false;
                break;
            case ScheduleRollKind.EndOfMonth when anchor.Day == DateTime.DaysInMonth(anchor.Year, anchor.Month):
                endOfMonth = true;
                break;
            default:
                return Fail("Only anchor-day and month-end rolls anchored on the schedule's own end are re-derived.", out reason);
        }
        if (spec.AnchorMode == ScheduleAnchorMode.Compounded && anchor.Day > 28)
            return Fail("Compounded month-end anchors drift by design and have no QLNet equivalent.", out reason);
        if (input.CouponCashBasis is not ("Level" or "DayCount"))
            return Fail("Declare Level or DayCount coupon cash basis.", out reason);
        if (!IsMappedDayCount(input.DayCount))
            return Fail($"Day count {input.DayCount} has no QLNet equivalent in this check.", out reason);

        if (input.Floating is not null && !TryValidateFloating(input.Floating, out reason))
            return false;

        var rule = spec.Direction == ScheduleDirection.Backward ? DateGeneration.Rule.Backward : DateGeneration.Rule.Forward;
        var level = input.CouponCashBasis == "Level";
        var schedule = new Schedule(ToQl(input.IssueDate), ToQl(input.MaturityDate), new Period(frequency), new NullCalendar(),
            QlBusinessDayConvention.Unadjusted, QlBusinessDayConvention.Unadjusted, rule, endOfMonth,
            spec.FirstRegularDate is { } first ? ToQl(first) : null,
            spec.LastRegularDate is { } last ? ToQl(last) : null);
        var dayCounter = MapDayCount(input.DayCount, input.MaturityDate, schedule);
        var periodRatio = new CouponPeriodRatioDayCounter(dayCounter, periodsPerYear);
        var coupon = (double)input.AnnualCouponRate;
        var issue = ToQl(input.IssueDate);
        Bond Build() => new FixedRateBond(0, Face, schedule, [coupon], level ? periodRatio : dayCounter,
            QlBusinessDayConvention.Unadjusted, Face, issue, new NullCalendar(), null, null,
            QlBusinessDayConvention.Unadjusted, false);
        var floatingLeg = input.Floating is null ? null
            : new FloatingLeg(input.Floating, ToQl(input.SettlementDate), issue, Build, level ? periodRatio : dayCounter);
        Func<Bond> build = floatingLeg is null ? Build : () => floatingLeg.BuildBond(0d);
        plan = input.Convention == BondYieldConvention.NominalPeriodic
            ? new ContractPlan(build, periodRatio, Compounding.Compounded, frequency, schedule, floatingLeg)
            : new ContractPlan(build, new Actual365Fixed(), Compounding.Compounded, Frequency.Annual, schedule, floatingLeg);
        return true;
    }

    private static bool TryMapZero(BondScheduleIndependentCheckInput input, out ContractPlan plan, out string? reason)
    {
        plan = null!;
        reason = null;
        if (input.AnnualCouponRate != 0m)
            return Fail("A zero-coupon bond must declare no coupon.", out reason);
        var (compounding, frequency) = input.Convention switch
        {
            BondYieldConvention.AnnualEffective => (Compounding.Compounded, Frequency.Annual),
            BondYieldConvention.Simple => (Compounding.Simple, Frequency.Annual),
            _ => (Compounding.Continuous, Frequency.NoFrequency)
        };
        if (compounding == Compounding.Continuous)
            return Fail("Zero-coupon bonds are re-derived for annual-effective or simple yields only.", out reason);
        var maturity = ToQl(input.MaturityDate);
        var issue = ToQl(input.IssueDate);
        plan = new ContractPlan(
            () => new ZeroCouponBond(0, new NullCalendar(), Face, maturity, QlBusinessDayConvention.Unadjusted, Face, issue),
            new Actual365Fixed(), compounding, frequency);
        return true;
    }

    private static IReadOnlyList<BondScheduleFlowComparison> CompareFlows(BondScheduleIndependentCheckInput input, Bond bond, QlDate settlement)
    {
        var independent = new SortedDictionary<DateOnly, (decimal Interest, decimal Principal)>();
        foreach (var flow in bond.cashflows())
        {
            if (flow.date() <= settlement)
                continue;
            var date = ToDateOnly(flow.date());
            var amount = ToDecimal(flow.amount());
            var entry = independent.GetValueOrDefault(date);
            independent[date] = flow is Coupon
                ? (entry.Interest + amount, entry.Principal)
                : (entry.Interest, entry.Principal + amount);
        }
        return CompareAmounts(input, independent);
    }

    private static IReadOnlyList<BondScheduleFlowComparison> CompareAmounts(BondScheduleIndependentCheckInput input,
        SortedDictionary<DateOnly, (decimal Interest, decimal Principal)> independent)
    {
        var meridian = new SortedDictionary<DateOnly, (decimal Interest, decimal Principal)>();
        foreach (var flow in input.MeridianCashFlows)
        {
            var entry = meridian.GetValueOrDefault(flow.PaymentDate);
            meridian[flow.PaymentDate] = (entry.Interest + flow.Interest, entry.Principal + flow.Principal);
        }
        // Meridian omits zero-interest periods before maturity (zero coupons); drop the engine's equivalents.
        foreach (var date in independent.Keys.ToArray())
            if (!meridian.ContainsKey(date) && independent[date] is { Interest: 0m, Principal: 0m })
                independent.Remove(date);

        var comparisons = new List<BondScheduleFlowComparison>();
        foreach (var date in meridian.Keys.Union(independent.Keys).Order())
        {
            var hasMeridian = meridian.TryGetValue(date, out var m);
            var hasIndependent = independent.TryGetValue(date, out var q);
            var matches = hasMeridian && hasIndependent
                && Math.Abs(m.Interest - q.Interest) <= CashFlowTolerance
                && Math.Abs(m.Principal - q.Principal) <= CashFlowTolerance;
            comparisons.Add(new(hasMeridian ? date : null, hasIndependent ? date : null,
                hasMeridian ? m.Interest : null, hasIndependent ? q.Interest : null,
                hasMeridian ? m.Principal : null, hasIndependent ? q.Principal : null,
                CashFlowTolerance, matches));
        }
        return comparisons;
    }

    private static bool IsUnadjusted(MeridianBusinessDayAdjustment? adjustment)
        => adjustment is null || adjustment.Convention == MeridianBusinessDayConvention.Unadjusted;

    private static bool IsMappedDayCount(DayCountConvention convention) => convention is DayCountConvention.Thirty360
        or DayCountConvention.ThirtyE360 or DayCountConvention.ThirtyE360Isda or DayCountConvention.Actual360
        or DayCountConvention.Actual365 or DayCountConvention.ActualActualIsda or DayCountConvention.ActualActualIcma;

    /// <summary>
    /// Meridian conventions (ISDA 2006 §4.16) to QLNet day counters. 30/360 US bond basis is QLNet's
    /// <c>BondBasis</c> (§4.16(f)), not its SIFMA <c>USA</c> variant with February month-end rules.
    /// </summary>
    private static DayCounter MapDayCount(DayCountConvention convention, DateOnly maturity, Schedule schedule) => convention switch
    {
        DayCountConvention.Thirty360 => new Thirty360(Thirty360.Thirty360Convention.BondBasis, null),
        DayCountConvention.ThirtyE360 => new Thirty360(Thirty360.Thirty360Convention.European, null),
        DayCountConvention.ThirtyE360Isda => new Thirty360(Thirty360.Thirty360Convention.German, ToQl(maturity)),
        DayCountConvention.Actual360 => new Actual360(),
        DayCountConvention.Actual365 => new Actual365Fixed(),
        DayCountConvention.ActualActualIsda => new ActualActual(ActualActual.Convention.ISDA, null),
        DayCountConvention.ActualActualIcma => new ActualActual(ActualActual.Convention.ISMA, schedule),
        _ => throw new ArgumentOutOfRangeException(nameof(convention), convention, "Unmapped day count.")
    };

    private static Frequency? ToFrequency(int periodsPerYear) => periodsPerYear switch
    {
        1 => Frequency.Annual,
        2 => Frequency.Semiannual,
        3 => Frequency.EveryFourthMonth,
        4 => Frequency.Quarterly,
        6 => Frequency.Bimonthly,
        12 => Frequency.Monthly,
        _ => null
    };

    private static bool Fail(string message, out string? reason)
    {
        reason = message;
        return false;
    }

    private static QlDate ToQl(DateOnly date) => new(date.Day, (Month)date.Month, date.Year);

    private static DateOnly ToDateOnly(QlDate date) => new(date.year(), date.month(), date.Day);

    private static decimal ToDecimal(double value)
        => double.IsFinite(value) && Math.Abs(value) < 1e15 ? decimal.Round((decimal)value, 12, MidpointRounding.AwayFromZero) : decimal.MaxValue;

    private static BondPricingMeasureComparison Compare(string measure, decimal meridian, double independent, decimal tolerance)
    {
        if (!double.IsFinite(independent) || Math.Abs(independent) > 1e15)
            return new(measure, meridian, 0m, decimal.MaxValue, tolerance, false);
        var value = decimal.Round((decimal)independent, 12, MidpointRounding.AwayFromZero);
        var difference = Math.Abs(meridian - value);
        return new(measure, meridian, value, difference, tolerance, difference <= tolerance);
    }

    /// <summary>
    /// A QLNet day counter whose year fraction is the coupon-period share of <c>dc(d1, d2)</c>:
    /// <c>dc(d1, d2) / dc(refStart, refEnd) / f</c>. A regular period is exactly <c>1 / f</c>, and a
    /// partial or stub period is its declared day-count share of the (notional) regular period that
    /// QLNet supplies as the reference period.
    /// </summary>
    internal sealed class CouponPeriodRatioDayCounter(DayCounter underlying, int periodsPerYear)
        : DayCounter(new Impl(underlying, periodsPerYear))
    {
        private sealed class Impl(DayCounter underlying, int periodsPerYear) : DayCounterImpl
        {
            public override string name() => $"CouponPeriodRatio({underlying.name()}, {periodsPerYear})";

            public override int dayCount(QlDate d1, QlDate d2) => underlying.dayCount(d1, d2);

            public override double yearFraction(QlDate d1, QlDate d2, QlDate refPeriodStart, QlDate refPeriodEnd)
            {
                if (d1 == d2)
                    return 0d;
                if (refPeriodStart is null || refPeriodEnd is null || refPeriodStart >= refPeriodEnd)
                    throw new ArgumentException("A coupon reference period is required for a coupon-period ratio.");
                var whole = underlying.yearFraction(refPeriodStart, refPeriodEnd, refPeriodStart, refPeriodEnd);
                if (!(whole > 0d))
                    throw new ArgumentException("The coupon reference period has no positive day-count fraction.");
                return underlying.yearFraction(d1, d2, refPeriodStart, refPeriodEnd) / whole / periodsPerYear;
            }
        }
    }
}
