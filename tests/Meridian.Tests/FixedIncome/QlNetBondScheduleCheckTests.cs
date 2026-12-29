using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;
using Meridian.Instruments.FixedIncome.Verification;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Schedule-level differential regression: QLNet rebuilds each synthetic bond from its declared
/// terms (its own schedule, coupons, accrual and discount times) and must agree with
/// <see cref="BondAnalyticsService"/>. Expectations come from QLNet, closed forms or published
/// examples, never from Meridian's own output; tampered inputs must be detected.
/// </summary>
public sealed class QlNetBondScheduleCheckTests
{
    private static readonly Guid SecurityId = Guid.Parse("7b0c4fd4-5d55-4a8a-9d77-3c6f1f1b5e10");
    private static readonly DateTimeOffset AsOf = new(2026, 4, 2, 0, 0, 0, TimeSpan.Zero);
    private readonly QlNetBondScheduleCheck _check = new();

    public static TheoryData<string, string, string, decimal> ConventionMatrix()
    {
        var data = new TheoryData<string, string, string, decimal>();
        string[] dayCounts = ["30/360", "30E/360", "30E/360 ISDA", "ACT/360", "ACT/365", "ACT/ACT ISDA", "ACT/ACT ICMA"];
        string[] frequencies = ["Annual", "SemiAnnual", "Quarterly", "Monthly"];
        string[] bases = ["Level", "DayCount"];
        foreach (var dayCount in dayCounts)
            foreach (var frequency in frequencies)
                foreach (var basis in bases)
                    data.Add(dayCount, frequency, basis, 4.375m);
        return data;
    }

    [Theory]
    [MemberData(nameof(ConventionMatrix))]
    public async Task DeclaredConventionMatrix_QlNetRebuildsTheSameBond(string dayCount, string frequency, string basis, decimal coupon)
    {
        var result = await Analyse(Bond(dayCount: dayCount, frequency: frequency, basis: basis, coupon: coupon), cleanPrice: 97.125m);

        result.Blockers.Should().BeEmpty();
        var check = result.IndependentScheduleCheck!;
        check.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(check));
        check.Comparisons.Select(static c => c.Measure).Should().Equal("AccruedInterest", "DirtyPrice", "CleanPrice",
            "YieldFromCleanPrice", "MacaulayDuration", "ModifiedDuration", "Convexity", "Dv01");
        check.CashFlows.Should().HaveCount(result.CashFlows.Select(static f => f.PaymentDate).Distinct().Count())
            .And.OnlyContain(static f => f.Matches);
        check.EngineVersion.Should().StartWith("1.13.2");
    }

    [Theory]
    [InlineData("Forward", "2031-03-10")]   // short final stub
    [InlineData("Backward", "2031-03-10")]  // short initial stub
    [InlineData("Forward", "2036-01-15")]   // regular
    public async Task StubSchedules_AreGeneratedIdentically(string direction, string maturity)
    {
        var result = await Analyse(Bond(maturity: maturity, direction: direction, basis: "DayCount"), cleanPrice: 101.5m);

        result.Blockers.Should().BeEmpty();
        result.IndependentScheduleCheck!.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(result.IndependentScheduleCheck));
    }

    [Theory]
    [InlineData(-0.005)]
    [InlineData(0.0)]
    [InlineData(0.000001)]
    [InlineData(0.18)]
    public async Task YieldExtremes_AgreeAtMeridiansYield(double yield)
    {
        var result = await Analyse(Bond(), yield: (decimal)yield);

        result.IndependentScheduleCheck!.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(result.IndependentScheduleCheck));
    }

    [Theory]
    [InlineData(0.000001)]
    [InlineData(0.0)]
    [InlineData(15.0)]
    public async Task CouponExtremes_IncludingZeroCouponRate_Agree(double coupon)
    {
        var result = await Analyse(Bond(coupon: (decimal)coupon), cleanPrice: 88.5m);

        result.IndependentScheduleCheck!.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(result.IndependentScheduleCheck));
    }

    [Fact]
    public async Task PublishedExcelYieldExample_IsReproducedByQlNetFromDeclaredTerms()
    {
        // Microsoft's YIELD example: US 30/360, settlement 2008-02-15, maturity 2016-11-15, 5.75%,
        // clean 95.04287, semiannual -> 6.5%. QLNet's own accrued is 3 months of 2.875 = 1.4375.
        // https://support.microsoft.com/en-us/office/yield-function-f5f5ca43-c4bd-434f-8bd2-ed3c9727a4fe
        var bond = Bond(issue: "2007-11-15", maturity: "2016-11-15", coupon: 5.75m, frequency: "SemiAnnual", dayCount: "30/360");
        var context = new BondCalculationContext(new DateTimeOffset(2008, 2, 15, 0, 0, 0, TimeSpan.Zero));
        var result = (await Service(bond).CalculateAsync(new(SecurityId, context, CleanPrice: 95.04287m) { IncludeIndependentCheck = true }))!;

        var check = result.IndependentScheduleCheck!;
        check.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(check));
        Independent(check, "AccruedInterest").Should().BeApproximately(1.4375m, 0.000000001m);
        Independent(check, "YieldFromCleanPrice").Should().BeApproximately(0.065m, 0.0000001m);
        check.CashFlows.Should().HaveCount(18);
        check.CashFlows[0].IndependentPaymentDate.Should().Be(new DateOnly(2008, 5, 15));
        check.CashFlows[0].IndependentInterest.Should().BeApproximately(2.875m, 0.000000001m);
        check.CashFlows[^1].IndependentPrincipal.Should().BeApproximately(100m, 0.000000001m);
    }

    [Theory]
    [InlineData(BondYieldConvention.AnnualEffective)]
    [InlineData(BondYieldConvention.Simple)]
    public async Task ZeroCoupon_AgreesWithClosedForm(BondYieldConvention convention)
    {
        var bond = Bond(kind: "ZeroCoupon", coupon: null, frequency: "AtMaturity", issue: "2026-01-15", maturity: "2028-01-15");
        var context = new BondCalculationContext(new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero));
        var result = (await Service(bond).CalculateAsync(new(SecurityId, context, Yield: 0.05m, YieldConvention: convention)
        { IncludeIndependentCheck = true }))!;

        var check = result.IndependentScheduleCheck!;
        check.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(check));
        // 730 days = exactly 2.0 Actual/365 years.
        var expected = convention == BondYieldConvention.AnnualEffective ? 100m / 1.1025m : 100m / 1.1m;
        Independent(check, "DirtyPrice").Should().BeApproximately(expected, 0.0000001m);
        Independent(check, "AccruedInterest").Should().Be(0m);
    }

    // ---- Discrepancy injection: a check that cannot fail proves nothing. ----

    [Fact]
    public async Task InjectedAccruedError_IsDetected()
    {
        var input = await RealInput();
        var result = _check.Check(input with { AccruedInterest = input.AccruedInterest + 0.01m });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.Comparisons.Single(static c => c.Measure == "AccruedInterest").WithinTolerance.Should().BeFalse();
        result.Reason.Should().Contain("AccruedInterest");
    }

    [Fact]
    public async Task InjectedCouponAmountError_IsDetectedOnThatDateOnly()
    {
        var input = await RealInput();
        var flows = input.MeridianCashFlows.ToArray();
        flows[2] = flows[2] with { Interest = flows[2].Interest + 0.000001m };
        var result = _check.Check(input with { MeridianCashFlows = flows });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.CashFlows.Where(static f => !f.Matches).Should().ContainSingle()
            .Which.MeridianPaymentDate.Should().Be(flows[2].PaymentDate);
        result.Reason.Should().Contain("1 cash-flow date(s) differ");
    }

    [Fact]
    public async Task InjectedDuplicatedPayment_IsDetected()
    {
        var input = await RealInput();
        var result = _check.Check(input with { MeridianCashFlows = [.. input.MeridianCashFlows, input.MeridianCashFlows[1]] });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.CashFlows.Single(f => f.MeridianPaymentDate == input.MeridianCashFlows[1].PaymentDate).Matches.Should().BeFalse();
    }

    [Fact]
    public async Task InjectedMissingPaymentAndShiftedDate_AreBothReported()
    {
        var input = await RealInput();
        var flows = input.MeridianCashFlows.ToList();
        var removed = flows[0];
        flows.RemoveAt(0);
        flows[0] = flows[0] with { PaymentDate = flows[0].PaymentDate.AddDays(1) };
        var result = _check.Check(input with { MeridianCashFlows = flows });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.CashFlows.Should().Contain(f => f.IndependentPaymentDate == removed.PaymentDate && f.MeridianPaymentDate == null);
        result.CashFlows.Should().Contain(f => f.MeridianPaymentDate == flows[0].PaymentDate && f.IndependentPaymentDate == null);
    }

    [Theory]
    [InlineData("DirtyPrice")]
    [InlineData("CleanPrice")]
    [InlineData("ModifiedDuration")]
    [InlineData("Convexity")]
    [InlineData("Dv01")]
    public async Task InjectedMeasureError_IsDetected(string measure)
    {
        var input = await RealInput();
        var m = input.MeridianMeasures;
        var tampered = measure switch
        {
            "DirtyPrice" => input with { MeridianMeasures = m with { DirtyPrice = m.DirtyPrice + 0.0001m } },
            "CleanPrice" => input with { CleanPrice = input.CleanPrice + 0.0001m },
            "ModifiedDuration" => input with { MeridianMeasures = m with { ModifiedDuration = m.ModifiedDuration + 0.0001m } },
            "Convexity" => input with { MeridianMeasures = m with { Convexity = m.Convexity * 1.001m } },
            _ => input with { MeridianMeasures = m with { Dv01 = m.Dv01 + 0.000001m } }
        };

        var result = _check.Check(tampered);

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.Comparisons.Should().Contain(c => c.Measure == measure && !c.WithinTolerance);
    }

    [Fact]
    public async Task InjectedCouponRateError_ChangesEveryCouponAndIsDetected()
    {
        // A wrong economic term on the declared side surfaces as a cash-flow and measure divergence.
        var input = await RealInput();
        var result = _check.Check(input with { AnnualCouponRate = input.AnnualCouponRate + 0.0001m });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.CashFlows.Where(static f => f.MeridianInterest > 0m).Should().OnlyContain(static f => !f.Matches);
    }

    // ---- Explicit unsupported outcomes. ----

    [Theory]
    [InlineData("Following", false, 0, "Level", "2027-02-01")]
    [InlineData("ModifiedFollowing", false, 0, "DayCount", "2027-01-29")]
    [InlineData("Following", true, 2, "Level", "2027-02-03")]
    [InlineData("ModifiedFollowing", true, 2, "DayCount", "2027-02-02")]
    [InlineData("Unadjusted", false, 2, "Level", "2027-02-02")]
    public async Task GovernedPayments_RebuildDatesCouponsAndRisk(string convention, bool adjust, int lag,
        string basis, string redemption)
    {
        var result = await Analyse(Bond(issue: "2026-01-31", maturity: "2027-01-31", frequency: "Quarterly",
            basis: basis, adjustment: convention, adjusted: adjust, lag: lag), cleanPrice: 98m);
        result.Blockers.Should().BeEmpty();
        var check = result.IndependentScheduleCheck!;
        check.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(check));
        check.Comparisons.Should().HaveCount(8).And.OnlyContain(c => c.WithinTolerance);
        check.CashFlows.Should().HaveCount(4).And.OnlyContain(c => c.Matches);
        check.CashFlows[^1].IndependentPaymentDate.Should().Be(DateOnly.ParseExact(redemption, "yyyy-MM-dd"));
        check.Method.Should().Contain(BusinessDayCalendars.WeekendsOnly.ContentHash);
    }

    [Theory]
    [InlineData("Forward", BondYieldConvention.AnnualEffective)]
    [InlineData("Backward", BondYieldConvention.NominalPeriodic)]
    public async Task LaggedStub_ChecksTheIndependentReferencePeriod(string direction, BondYieldConvention yieldConvention)
    {
        var bond = Bond(maturity: "2031-03-10", direction: direction, dayCount: "ACT/365",
            adjustment: "Unadjusted", lag: 2);
        var result = (await Service(bond).CalculateAsync(new(SecurityId, new(AsOf), Yield: 0.05m,
            YieldConvention: yieldConvention)
        { IncludeIndependentCheck = true }))!;
        result.Blockers.Should().BeEmpty();
        var check = result.IndependentScheduleCheck!;
        check.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(check));
    }

    [Fact]
    public async Task IsdaFebruaryException_UsesAdjustedTerminationBeforePaymentLag()
    {
        var bond = Bond(issue: "2024-03-01", maturity: "2025-03-01", basis: "DayCount",
            dayCount: "30E/360 ISDA", adjustment: "Preceding", adjusted: true, lag: 2);
        var context = new BondCalculationContext(new DateTimeOffset(2024, 10, 1, 0, 0, 0, TimeSpan.Zero));
        var result = (await Service(bond).CalculateAsync(new(SecurityId, context, Yield: 0.05m)
        { IncludeIndependentCheck = true }))!;

        result.Blockers.Should().BeEmpty();
        var check = result.IndependentScheduleCheck!;
        // Aug 30 to Feb 28 counts 178 days because February month-end is the final accrual end.
        check.CashFlows.Single().IndependentInterest.Should().BeApproximately(5m * 178 / 360, 0.000000001m);
        check.CashFlows.Single().IndependentPaymentDate.Should().Be(new DateOnly(2025, 3, 4));
        check.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(check));
    }

    [Fact]
    public async Task LaggedZeroCoupon_RedeemsOnBusinessDay()
    {
        var bond = Bond(kind: "ZeroCoupon", coupon: null, frequency: "AtMaturity", maturity: "2028-01-15",
            adjustment: "Unadjusted", lag: 2);
        var result = (await Service(bond).CalculateAsync(new(SecurityId, new(AsOf), Yield: 0.05m,
            YieldConvention: BondYieldConvention.Simple)
        { IncludeIndependentCheck = true }))!;
        result.Blockers.Should().BeEmpty();
        var check = result.IndependentScheduleCheck!;
        check.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, Describe(check));
        check.CashFlows.Single().IndependentPaymentDate.Should().Be(new DateOnly(2028, 1, 18));
    }

    [Fact]
    public async Task InjectedAdjustment_ShowsDatedDifferences_AndUnknownCoverageRefuses()
    {
        var input = await RealInput();
        var holiday = new HolidayBusinessDayCalendar("SYNTH", 2, [input.MeridianCashFlows[0].PaymentDate]);
        var spec = input.Spec with { PaymentAdjustment = BusinessDayAdjustment.Of(BusinessDayConvention.Following, holiday) };
        var result = _check.Check(input with { Spec = spec });
        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.CashFlows.Should().Contain(f => f.IndependentPaymentDate == new DateOnly(2026, 7, 16) && !f.Matches);
        _check.Check(input with { Spec = spec, Compatibility = BondEconomicsCompatibility.AnalyticsV1 })
            .Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        var expired = new HolidayBusinessDayCalendar("SYNTH", 3, coverage: new(null, input.SettlementDate));
        spec = spec with { PaymentAdjustment = BusinessDayAdjustment.Of(BusinessDayConvention.Following, expired) };
        result = _check.Check(input with { Spec = spec });
        result.Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        result.Reason.Should().Contain("coverage");
    }

    [Theory]
    [InlineData(DayCountConvention.Business252)]
    [InlineData(DayCountConvention.Nl365)]
    [InlineData(DayCountConvention.Actual36525)]
    public async Task DayCountWithoutQlNetEquivalent_IsNotComparable(DayCountConvention dayCount)
    {
        var input = await RealInput();
        var result = _check.Check(input with { DayCount = dayCount });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        result.Reason.Should().Contain(dayCount.ToString());
    }

    [Fact]
    public async Task OtherUnsupportedShapes_AreNotComparable()
    {
        var input = await RealInput();
        _check.Check(input with { Spec = input.Spec with { PaymentLagBusinessDays = 2 } }).Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        _check.Check(input with { Spec = input.Spec with { StubPolicy = Meridian.Contracts.SecurityMaster.Schedules.ScheduleStubPolicy.Long } })
            .Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        _check.Check(input with { Convention = BondYieldConvention.Simple }).Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        _check.Check(input with { CouponCashBasis = null }).Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        _check.Check(input with { SettlementDate = input.MaturityDate }).Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
    }

    // ---- Unavailability and isolation. ----

    [Fact]
    public async Task NotRequested_OmitsTheCheckAndItsJson()
    {
        var result = (await Service(Bond()).CalculateAsync(new(SecurityId, new(AsOf), Yield: 0.05m)))!;
        result.IndependentScheduleCheck.Should().BeNull();
        JsonSerializer.Serialize(result).Should().NotContain("IndependentScheduleCheck");
    }

    [Fact]
    public async Task NoRegisteredEngine_IsUnavailableAndMeridianFiguresAreUnchanged()
    {
        var plain = (await Service(Bond(), null).CalculateAsync(new(SecurityId, new(AsOf), Yield: 0.05m)))!;
        var requested = (await Service(Bond(), null).CalculateAsync(new(SecurityId, new(AsOf), Yield: 0.05m) { IncludeIndependentCheck = true }))!;

        requested.IndependentScheduleCheck!.Status.Should().Be(BondPricingIndependentCheckStatus.Unavailable);
        requested.IndependentScheduleCheck.Reason.Should().Contain("No independent schedule engine");
        (requested with { IndependentCheck = null, IndependentScheduleCheck = null }).Should().BeEquivalentTo(plain);
    }

    [Fact]
    public async Task ThrowingEngine_IsUnavailableAndDoesNotBlock()
    {
        var failing = Substitute.For<IBondScheduleIndependentCheck>();
        failing.Check(Arg.Any<BondScheduleIndependentCheckInput>(), Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("worker crashed"));
        var result = (await Service(Bond(), failing).CalculateAsync(new(SecurityId, new(AsOf), Yield: 0.05m) { IncludeIndependentCheck = true }))!;

        result.Blockers.Should().BeEmpty();
        result.DirtyPrice.Should().NotBeNull();
        result.IndependentScheduleCheck!.Status.Should().Be(BondPricingIndependentCheckStatus.Unavailable);
        result.IndependentScheduleCheck.Reason.Should().Contain("worker crashed");
    }

    [Fact]
    public async Task CancelledCheck_IsUnavailableRatherThanPartial()
    {
        var input = await RealInput();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var result = _check.Check(input, cts.Token);

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Unavailable);
        result.Comparisons.Should().BeEmpty();
    }

    [Fact]
    public async Task BlockedResult_RunsNoScheduleCheck()
    {
        var result = await Service(Bond(), _check).CalculateAsync(new(SecurityId, new(AsOf), Yield: 0.05m)
        {
            IncludeIndependentCheck = true,
            CalculationVersion = BondAnalyticsService.FloatingModelVersion
        });

        // The fixed fixture is refused by the floating model; no check runs on a blocked result.
        result!.IsBlocked.Should().BeTrue();
        result.IndependentScheduleCheck.Should().BeNull();
    }

    [Fact]
    public async Task EvaluationDate_IsRestoredForOtherQlNetUsersOnTheThread()
    {
        var before = QLNet.Settings.evaluationDate();
        _check.Check(await RealInput());
        QLNet.Settings.evaluationDate().Should().Be(before);
    }

    [Fact]
    public async Task RepeatedChecks_AreDeterministic()
    {
        var input = await RealInput();
        var first = _check.Check(input);
        var second = _check.Check(input);
        second.Comparisons.Should().Equal(first.Comparisons);
        second.CashFlows.Should().Equal(first.CashFlows);
    }

    // ---- Helpers ----

    private async Task<BondScheduleIndependentCheckInput> RealInput()
    {
        // Capture exactly what BondAnalyticsService hands the engine for a semiannual 30/360 bond.
        BondScheduleIndependentCheckInput? captured = null;
        var spy = Substitute.For<IBondScheduleIndependentCheck>();
        spy.Check(Arg.Do<BondScheduleIndependentCheckInput>(i => captured = i), Arg.Any<CancellationToken>())
            .Returns(BondScheduleIndependentCheckResult.Unavailable("spy", null, "captured"));
        await Service(Bond(), spy).CalculateAsync(new(SecurityId, new(AsOf), CleanPrice: 99.25m) { IncludeIndependentCheck = true });
        captured.Should().NotBeNull();
        _check.Check(captured!).Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, "the untampered input is the control");
        return captured!;
    }

    private async Task<BondAnalyticsResult> Analyse(SecurityDetailDto bond, decimal? cleanPrice = null, decimal? yield = null)
        => (await Service(bond).CalculateAsync(new(SecurityId, new(AsOf), cleanPrice, yield) { IncludeIndependentCheck = true }))!;

    private BondAnalyticsService Service(SecurityDetailDto security) => Service(security, _check);

    private static BondAnalyticsService Service(SecurityDetailDto security, IBondScheduleIndependentCheck? check)
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        return new(query, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]), scheduleCheck: check);
    }

    private static decimal Independent(BondScheduleIndependentCheckResult check, string measure)
        => check.Comparisons.Single(c => c.Measure == measure).Independent;

    private static string Describe(BondScheduleIndependentCheckResult check)
        => $"{check.Reason} | " + string.Join("; ", check.Comparisons.Where(static c => !c.WithinTolerance)
            .Select(static c => $"{c.Measure}: M={c.Meridian} Q={c.Independent} d={c.AbsoluteDifference}"))
           + " | " + string.Join("; ", check.CashFlows.Where(static f => !f.Matches)
            .Select(static f => $"{f.MeridianPaymentDate}/{f.IndependentPaymentDate} I {f.MeridianInterest}/{f.IndependentInterest} P {f.MeridianPrincipal}/{f.IndependentPrincipal}"));

    private static SecurityDetailDto Bond(string kind = "Fixed", decimal? coupon = 5m, string frequency = "SemiAnnual",
        string dayCount = "30/360", string basis = "Level", string issue = "2026-01-15", string maturity = "2036-01-15",
        string? direction = null, string? adjustment = null, bool adjusted = false, int lag = 0)
    {
        var conventions = new Dictionary<string, object?>
        {
            ["accrualAdjusted"] = false,
            ["couponRateUnit"] = "Percent",
            ["couponCashBasis"] = basis
        };
        if (adjustment is not null)
        {
            conventions["businessDayConvention"] = adjustment;
            conventions["accrualAdjusted"] = adjusted;
            conventions["paymentLagBusinessDays"] = lag;
            conventions["paymentCalendars"] = new[] { "WEEKENDS" };
        }
        if (direction is not null)
            conventions["direction"] = direction;
        var payload = new Dictionary<string, object?>
        {
            ["assetClassTermsVersion"] = 2,
            ["issueDate"] = issue,
            ["maturity"] = maturity,
            ["couponType"] = kind,
            ["couponRate"] = coupon,
            ["dayCount"] = dayCount,
            ["par"] = 100m,
            ["paymentFrequency"] = frequency,
            ["isCallable"] = false,
            ["scheduleConventions"] = conventions
        };
        return new(SecurityId, "Bond", SecurityStatusDto.Active, "Schedule check bond", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(payload), [], [],
            3, DateTimeOffset.Parse(issue + "T00:00:00Z"), null);
    }
}
