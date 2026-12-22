using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;
using Meridian.Instruments.FixedIncome.Verification;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Floating-coupon differential regression. QLNet rebuilds each synthetic floater from its declared terms,
/// retained fixings and retained forward curve. Expected figures are hand arithmetic or closed forms; every
/// injected defect must be reported.
/// </summary>
public sealed class QlNetFloatingBondScheduleCheckTests
{
    private static readonly Guid SecurityId = Guid.Parse("0f6c1b52-6a5e-4b7c-9a53-2f0f0a3b9d61");
    private static readonly DateTimeOffset AsOf = new(2026, 2, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly SecurityForwardCurvePoint[] Sloped = [new(new(2026, 1, 1), 0.02m), new(new(2028, 1, 1), 0.04m)];
    private readonly QlNetBondScheduleCheck _check = new();

    [Fact]
    public async Task HandCalculatedFloater_IsReproducedFromDeclaredTerms()
    {
        var result = await Analyse(Floater(), Flat(0.02m), yield: 0.03m);

        var check = Agreed(result);
        // 3% observed + 100 bp, then 2% forward + 100 bp, on level semiannual coupons.
        check.CashFlows.Select(static f => f.IndependentInterest).Should().Equal(2m, 1.5m, 1.5m, 1.5m);
        check.CashFlows[^1].IndependentPrincipal.Should().Be(100m);
        Independent(check, "AccruedInterest").Should().BeApproximately(2m * 30m / 180m, 0.000000001m);
        // One basis point adds 0.005 to each coupon; its value is that annuity at 1.5% per half year.
        // One of the first period's six 30/360 months has elapsed.
        var annuity = Enumerable.Range(0, 4).Sum(i => 0.005 / Math.Pow(1.015, (5d / 6d) + i));
        Independent(check, "SpreadDv01").Should().BeApproximately((decimal)annuity, 0.000000001m);
        check.FloatingCoupons.Should().HaveCount(4);
        check.FloatingCoupons![0].Should().BeEquivalentTo(new
        {
            ResetDate = new DateOnly(2026, 1, 15),
            IndependentObserved = (bool?)true,
            IndependentIndexRate = (decimal?)0.03m,
            IndependentCouponRate = (decimal?)0.04m
        });
        check.FloatingCoupons.Skip(1).Should().OnlyContain(static c => c.IndependentObserved == false && c.IndependentCouponRate == 0.03m);
        check.Scope.Should().Be(BondScheduleIndependentCheckResult.FloatingDisclaimer);
        check.Method.Should().Contain("BlackIborCouponPricer");
        check.EngineVersion.Should().StartWith("1.13.2");
    }

    [Fact]
    public async Task ProjectedResets_AreInterpolatedOnCalendarDays_AndHeldFlatOutsideTheCurve()
    {
        var check = Agreed(await Analyse(Floater(maturity: "2029-01-15"), Sloped, cleanPrice: 99m));

        // 2026-07-15 is 195 of the curve's 730 days; 2028-01-15 and later lie beyond its last point.
        check.FloatingCoupons![1].IndependentIndexRate.Should().BeApproximately(0.02m + (0.02m * 195m / 730m), 0.00000000001m);
        check.FloatingCoupons.Where(static c => c.ResetDate >= new DateOnly(2028, 1, 1)).Should()
            .HaveCount(2).And.OnlyContain(static c => c.IndependentIndexRate == 0.04m);
    }

    public static TheoryData<string, string, string> ConventionMatrix()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var dayCount in new[] { "30/360", "30E/360", "30E/360 ISDA", "ACT/360", "ACT/365", "ACT/ACT ISDA", "ACT/ACT ICMA" })
            foreach (var frequency in new[] { "Annual", "SemiAnnual", "Quarterly", "Monthly" })
                foreach (var basis in new[] { "Level", "DayCount" })
                    data.Add(dayCount, frequency, basis);
        return data;
    }

    [Theory]
    [MemberData(nameof(ConventionMatrix))]
    public async Task DeclaredConventionMatrix_Agrees(string dayCount, string frequency, string basis)
    {
        // Settling within the first period keeps exactly one observed reset at every frequency.
        var context = new BondCalculationContext(new DateTimeOffset(2026, 2, 3, 0, 0, 0, TimeSpan.Zero));
        var check = Agreed(await Analyse(Floater(dayCount: dayCount, frequency: frequency, basis: basis), Sloped, cleanPrice: 98.75m, context: context));

        check.Comparisons.Select(static c => c.Measure).Should().Equal("AccruedInterest", "DirtyPrice", "CleanPrice",
            "YieldFromCleanPrice", "MacaulayDuration", "ModifiedDuration", "Convexity", "Dv01", "SpreadDv01");
    }

    [Theory]
    [InlineData("0.035", null, 0.035, 0.03)]     // the 4% observed coupon is capped
    [InlineData(null, "0.032", 0.04, 0.032)]     // the 3% projected coupons are floored
    [InlineData("0.035", "0.032", 0.035, 0.032)] // a collar binds on both sides
    [InlineData("0.005", null, 0.005, 0.005)]    // cap below the spread: a negative effective strike
    public async Task CapsAndFloors_AreAppliedByTheUpstreamCapletDecomposition(string? cap, string? floor, double observed, double projected)
    {
        var check = Agreed(await Analyse(Floater(cap: Decimal(cap), floor: Decimal(floor)), Flat(0.02m), yield: 0.03m));

        check.FloatingCoupons![0].IndependentCouponRate.Should().Be((decimal)observed);
        check.FloatingCoupons.Skip(1).Should().OnlyContain(c => c.IndependentCouponRate == (decimal)projected);
        check.FloatingCoupons[0].IndependentIndexRate.Should().Be(0.03m, "bounds never rewrite the fixing evidence");
    }

    [Fact]
    public async Task NegativeIndexRates_AreCarriedThroughTheSpreadAndAZeroFloor()
    {
        var spread = Agreed(await Analyse(Floater(fixing: -0.005m), Flat(-0.0025m), yield: 0.01m));
        spread.FloatingCoupons![0].IndependentCouponRate.Should().Be(0.005m);
        spread.FloatingCoupons[1].IndependentCouponRate.Should().Be(0.0075m);

        // Floored at zero, every coupon pays nothing: only redemption cash remains, and no reset is invented.
        var floored = Agreed(await Analyse(Floater(fixing: -0.02m, floor: 0m), Flat(-0.02m), yield: 0.01m));
        floored.CashFlows.Should().ContainSingle().Which.IndependentPrincipal.Should().Be(100m);
        Independent(floored, "SpreadDv01").Should().Be(0m, "a basis point does not lift a floored coupon");
    }

    [Fact]
    public async Task PercentUnits_ConvertFixingsAndBounds_ButNotCurveFractions()
    {
        var check = Agreed(await Analyse(Floater(unit: "Percent", fixing: 3m, cap: 3.5m, floor: 3.2m), Flat(0.02m), yield: 0.03m));

        check.FloatingCoupons![0].Should().BeEquivalentTo(new { IndependentIndexRate = 0.03m, IndependentCouponRate = 0.035m });
        check.FloatingCoupons[1].Should().BeEquivalentTo(new { IndependentIndexRate = 0.02m, IndependentCouponRate = 0.032m });
    }

    [Theory]
    [InlineData("Following", true, 0)]
    [InlineData("ModifiedFollowing", true, 2)]
    [InlineData("Following", false, 0)]
    [InlineData("Unadjusted", false, 2)]
    public async Task AdjustedDatesAndPaymentLags_Agree(string adjustment, bool adjusted, int lag)
    {
        // 2026-08-15, 2027-02-14/15 and 2027-08-15 exercise weekend rolls of accrual ends, resets and payments.
        var bond = Floater(issue: "2026-02-15", maturity: "2029-02-15", dayCount: "ACT/360", basis: "DayCount",
            adjustment: adjustment, adjusted: adjusted, lag: lag, resetDate: adjusted ? "2026-02-16" : "2026-02-15");
        var context = new BondCalculationContext(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        var check = Agreed(await Analyse(bond, Sloped, cleanPrice: 99.5m, context: context));

        check.Method.Should().Contain(BusinessDayCalendars.WeekendsOnly.ContentHash);
        check.Comparisons.Should().Contain(static c => c.Measure == "SpreadDv01");
        check.FloatingCoupons.Should().HaveCount(6);
        // 2026-08-15 is a Saturday: an adjusted accrual resets on Monday, an unadjusted one stays put.
        check.FloatingCoupons![1].ResetDate.Should().Be(adjusted ? new DateOnly(2026, 8, 17) : new DateOnly(2026, 8, 15));
    }

    [Theory]
    [InlineData("Forward")]
    [InlineData("Backward")]
    public async Task ShortStubs_Agree(string direction)
        => Agreed(await Analyse(Floater(maturity: "2028-03-10", direction: direction, basis: "DayCount", dayCount: "ACT/365"), Sloped, cleanPrice: 100.5m));

    [Fact]
    public async Task ResetBetweenEconomicDateAndSettlement_IsProjectedNotObserved()
    {
        var context = new BondCalculationContext(new DateTimeOffset(2026, 7, 14, 0, 0, 0, TimeSpan.Zero), SettlementDate: new DateOnly(2026, 7, 16));
        var check = Agreed(await Analyse(Floater(), Flat(0.02m), yield: 0.03m, context: context));

        check.FloatingCoupons![0].Should().BeEquivalentTo(new { ResetDate = new DateOnly(2026, 7, 15), IndependentObserved = false });
    }

    [Fact]
    public async Task SeededContracts_AgreeAcrossRatesBoundsAndConventions()
    {
        var random = new Random(20261222);
        string[] dayCounts = ["30/360", "ACT/360", "ACT/365", "ACT/ACT ISDA"];
        string[] frequencies = ["Annual", "SemiAnnual", "Quarterly"];
        for (var i = 0; i < 150; i++)
        {
            decimal Rate(int low, int high) => random.Next(low, high) / 1_000_000m;
            var floor = random.Next(2) == 0 ? Rate(0, 20_000) : (decimal?)null;
            var bond = Floater(maturity: $"{random.Next(2027, 2045)}-{random.Next(1, 13):00}-15", dayCount: dayCounts[random.Next(4)],
                frequency: frequencies[random.Next(3)], basis: random.Next(2) == 0 ? "Level" : "DayCount", fixing: Rate(0, 90_000),
                spreadBps: random.Next(0, 400), cap: random.Next(2) == 0 ? (floor ?? 0m) + Rate(1, 60_000) : null, floor: floor);
            SecurityForwardCurvePoint[] curve = [new(new(2026, 1, 1), Rate(0, 80_000)), new(new(2029, 6, 1), Rate(0, 80_000)), new(new(2038, 3, 9), Rate(0, 80_000))];
            var context = new BondCalculationContext(new DateTimeOffset(2026, 2, 3, 0, 0, 0, TimeSpan.Zero));
            Agreed(await Analyse(bond, curve, cleanPrice: 80m + (random.Next(0, 40_000) / 1000m), context: context), $"seeded case {i}");
        }
    }

    [Fact]
    public async Task CouponPaidBeforeItsAccrualEnds_DoesNotNeedItsExpiredFixing()
    {
        // The period ending Saturday 2026-08-15 pays on Friday 2026-08-14, the settlement date, so it is not a remaining flow.
        var context = new BondCalculationContext(new DateTimeOffset(2026, 8, 14, 0, 0, 0, TimeSpan.Zero));
        var bond = Floater(issue: "2026-02-15", maturity: "2028-02-15", adjustment: "Preceding", resetDate: "2025-01-01");
        var check = Agreed(await Analyse(bond, Flat(0.02m), yield: 0.03m, context: context));

        check.FloatingCoupons.Should().HaveCount(3).And.OnlyContain(static c => c.IndependentObserved == false);
    }

    [Fact]
    public async Task ZeroFlooredCoupons_OnAdjustedCalendars_LeaveNoRoundingRefusal()
    {
        // Upstream's floorlet arithmetic leaves residue of either sign, depending on the rate and accrual fraction.
        for (var step = 0; step < 60; step++)
        {
            var rate = -0.03m - (step * 0.00137m);
            var bond = Floater(issue: "2026-02-15", maturity: "2029-02-15", dayCount: "ACT/360", basis: "DayCount", fixing: rate,
                floor: 0m, adjustment: "Following", adjusted: true, resetDate: "2026-02-16");
            var context = new BondCalculationContext(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
            var check = Agreed(await Analyse(bond, Flat(rate), yield: 0.03m, context: context), $"index {rate}");
            check.CashFlows.Should().ContainSingle().Which.IndependentPrincipal.Should().Be(100m);
        }
    }

    // ---- Discrepancy injection. ----

    [Fact]
    public async Task MisreportedSpreadEvidence_IsDetectedEvenWhenRatesAndCashAreRight()
    {
        var input = await RealInput(Floater());
        var flows = input.MeridianCashFlows.ToArray();
        flows[0] = flows[0] with { FloatingCoupon = flows[0].FloatingCoupon! with { SpreadBps = 200m } };
        var result = _check.Check(input with { MeridianCashFlows = flows });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.FloatingCoupons!.Single(static c => !c.Matches).Should().BeEquivalentTo(new { MeridianSpreadBps = 200m, IndependentSpreadBps = 100m });
    }

    [Fact]
    public async Task WrongIndexHiddenByACap_IsStillDetected()
    {
        // The capped coupon pays 1.75 whether the fixing was 3% or 9%, so cash and price cannot reveal the error.
        var input = await RealInput(Floater(cap: 0.035m));
        var flows = input.MeridianCashFlows.ToArray();
        flows[0] = flows[0] with { FloatingCoupon = flows[0].FloatingCoupon! with { IndexRate = 0.09m } };
        var result = _check.Check(input with { MeridianCashFlows = flows });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        result.CashFlows.Should().OnlyContain(static f => f.Matches);
        result.Comparisons.Should().OnlyContain(static c => c.WithinTolerance);
        result.FloatingCoupons!.Where(static c => !c.Matches).Should().ContainSingle().Which.ResetDate.Should().Be(new DateOnly(2026, 1, 15));
        result.Reason.Should().Be("1 floating reset(s) differ.");
    }

    [Fact]
    public async Task EconomicDefects_AreDetected()
    {
        var input = await RealInput(Floater());
        var terms = input.Floating!;
        BondScheduleIndependentCheckResult With(BondScheduleFloatingTerms changed) => _check.Check(input with { Floating = changed });

        // A 1 bp spread, a percent-as-fraction fixing, an ignored cap and a shifted curve each reprice the bond.
        foreach (var defect in new[]
        {
            With(terms with { SpreadBps = terms.SpreadBps + 1m }),
            With(terms with { ObservedFixings = [new(new(2026, 1, 15), 0.03m, SecurityCouponRateUnit.Percent)] }),
            With(terms with { CapRate = 0.035m }),
            With(terms with { ForwardCurve = terms.ForwardCurve! with { Points = Flat(0.0201m) } })
        })
        {
            defect.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
            defect.FloatingCoupons.Should().Contain(static c => !c.Matches);
            defect.CashFlows.Should().Contain(static f => !f.Matches);
            defect.Comparisons.Single(static c => c.Measure == "DirtyPrice").WithinTolerance.Should().BeFalse();
        }

        var sensitivity = With(terms with { SpreadDv01 = terms.SpreadDv01 * 1.001m });
        sensitivity.Status.Should().Be(BondPricingIndependentCheckStatus.Diverged);
        sensitivity.Reason.Should().Be("measures outside tolerance: SpreadDv01.");
    }

    [Fact]
    public async Task ProjectionReportedAsObserved_AndMissingEvidence_AreDetected()
    {
        var input = await RealInput(Floater());
        var mislabelled = input.MeridianCashFlows.ToArray();
        mislabelled[1] = mislabelled[1] with { FloatingCoupon = mislabelled[1].FloatingCoupon! with { IsObserved = true } };
        var result = _check.Check(input with { MeridianCashFlows = mislabelled });
        result.FloatingCoupons!.Single(static c => !c.Matches).Should().BeEquivalentTo(new { MeridianObserved = true, IndependentObserved = false });

        var bare = input.MeridianCashFlows.Select(static f => f with { FloatingCoupon = null }).ToArray();
        _check.Check(input with { MeridianCashFlows = bare }).FloatingCoupons.Should().OnlyContain(static c => !c.Matches);
    }

    [Theory]
    [InlineData("2026-02-15")] // the reset is in the past
    [InlineData("2026-01-15")] // the reset is the economic date itself, where upstream would otherwise forecast
    public async Task MissingObservedFixing_IsNeverProjected(string economicDate)
    {
        var input = await RealInput(Floater());
        var result = _check.Check(input with
        {
            SettlementDate = DateOnly.Parse(economicDate),
            Floating = input.Floating! with { EconomicDate = DateOnly.Parse(economicDate), ObservedFixings = [] }
        });

        result.Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
        result.Reason.Should().ContainAny("Missing SOFR fixing", "No observed fixing is retained for the reset on 2026-01-15");
        result.Comparisons.Should().BeEmpty();
        result.FloatingCoupons.Should().BeNull();
    }

    [Fact]
    public async Task AmbiguousOrIncompleteEvidence_IsNotComparable()
    {
        var input = await RealInput(Floater());
        var terms = input.Floating!;
        var fixing = terms.ObservedFixings.Single();
        void Refused(BondScheduleFloatingTerms changed, string reason)
        {
            var result = _check.Check(input with { Floating = changed });
            result.Status.Should().Be(BondPricingIndependentCheckStatus.NotComparable);
            result.Reason.Should().Contain(reason);
        }

        Refused(terms with { ObservedFixings = [fixing, fixing] }, "More than one observed fixing");
        Refused(terms with { ForwardCurve = null }, "forward curve is required");
        Refused(terms with { ForwardCurve = terms.ForwardCurve! with { Points = Flat(2m) } }, "unit is ambiguous");
        Refused(terms with { ForwardCurve = terms.ForwardCurve! with { Points = [.. Flat(0.02m), .. Flat(0.03m)] } }, "more than one rate for one date");
        Refused(terms with { RateUnit = SecurityCouponRateUnit.Unspecified }, "explicit Percent or Fraction");
        Refused(terms with { CapRate = 0.01m, FloorRate = 0.02m }, "floor rate exceeds the cap");
    }

    // ---- Isolation. ----

    [Fact]
    public async Task Check_IsAdditive_AndFixedBondsCarryNoFloatingEvidence()
    {
        var plain = (await Service(Floater(), Flat(0.02m), _check).CalculateAsync(Request(yield: 0.03m, include: false)))!;
        var result = await Analyse(Floater(), Flat(0.02m), yield: 0.03m);
        (result with { IndependentCheck = null, IndependentScheduleCheck = null }).Should().BeEquivalentTo(plain);

        JsonSerializer.Serialize(BondScheduleIndependentCheckResult.NotComparable("QLNet", null, "", ""))
            .Should().NotContain("FloatingCoupons");
    }

    [Fact]
    public async Task ConcurrentChecks_DoNotShareFixingsOrLeaveUpstreamState()
    {
        var low = await RealInput(Floater(fixing: 0.01m));
        var high = await RealInput(Floater(fixing: 0.05m));
        var evaluation = QLNet.Settings.evaluationDate();

        var results = new BondScheduleIndependentCheckResult[200];
        Parallel.For(0, results.Length, i => results[i] = _check.Check(i % 2 == 0 ? low : high));
        _check.Check(low);

        results.Should().OnlyContain(static r => r.Status == BondPricingIndependentCheckStatus.Agreed);
        results.Where((_, i) => i % 2 == 0).Should().OnlyContain(static r => r.FloatingCoupons![0].IndependentIndexRate == 0.01m);
        results.Where((_, i) => i % 2 == 1).Should().OnlyContain(static r => r.FloatingCoupons![0].IndependentIndexRate == 0.05m);
        QLNet.IndexManager.instance().histories().Should().NotContain(static name => name.Contains("SOFR"), "fixings stay out of the process-wide store");
        QLNet.Settings.evaluationDate().Should().Be(evaluation);
        QLNet.WeakEventSource.NotificationsSuppressed.Should().BeFalse();
    }

    // ---- Helpers. ----

    private static BondScheduleIndependentCheckResult Agreed(BondAnalyticsResult result, string because = "")
    {
        result.Blockers.Should().BeEmpty(because);
        var check = result.IndependentScheduleCheck!;
        var detail = $"{because} {check.Reason} | " + string.Join("; ", check.Comparisons.Where(static c => !c.WithinTolerance)
            .Select(static c => $"{c.Measure}: M={c.Meridian} Q={c.Independent}")) + " | " + string.Join("; ", (check.FloatingCoupons ?? [])
            .Where(static c => !c.Matches));
        check.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, detail.Replace("{", "(").Replace("}", ")"));
        return check;
    }

    private async Task<BondScheduleIndependentCheckInput> RealInput(SecurityDetailDto bond)
    {
        BondScheduleIndependentCheckInput? captured = null;
        var spy = Substitute.For<IBondScheduleIndependentCheck>();
        spy.Check(Arg.Do<BondScheduleIndependentCheckInput>(input => captured = input), Arg.Any<CancellationToken>())
            .Returns(BondScheduleIndependentCheckResult.Unavailable("spy", null, "captured"));
        await Service(bond, Flat(0.02m), spy).CalculateAsync(Request(yield: 0.03m));
        _check.Check(captured!).Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, "the untampered input is the control");
        return captured!;
    }

    private async Task<BondAnalyticsResult> Analyse(SecurityDetailDto bond, SecurityForwardCurvePoint[] curve, decimal? cleanPrice = null,
        decimal? yield = null, BondCalculationContext? context = null)
        => (await Service(bond, curve, _check).CalculateAsync(Request(cleanPrice, yield, context)))!;

    private static BondAnalyticsRequest Request(decimal? cleanPrice = null, decimal? yield = null, BondCalculationContext? context = null, bool include = true)
        => new(SecurityId, context ?? new(AsOf), cleanPrice, yield)
        { CalculationVersion = BondAnalyticsService.FloatingModelVersion, IncludeIndependentCheck = include };

    private static BondAnalyticsService Service(SecurityDetailDto bond, SecurityForwardCurvePoint[] curve, IBondScheduleIndependentCheck check)
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(bond);
        var curves = Substitute.For<ISecurityForwardCurveProvider>();
        curves.GetForwardCurveAsync("SOFR", Arg.Any<BondCalculationContext>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityForwardCurve("SOFR", new DateOnly(2026, 1, 1), curve, "synthetic"));
        return new(query, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]), forwardCurves: curves, scheduleCheck: check);
    }

    private static SecurityForwardCurvePoint[] Flat(decimal rate) => [new(new(2026, 1, 1), rate)];

    private static decimal? Decimal(string? value) => value is null ? null : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static decimal Independent(BondScheduleIndependentCheckResult check, string measure)
        => check.Comparisons.Single(c => c.Measure == measure).Independent;

    private static SecurityDetailDto Floater(string issue = "2026-01-15", string maturity = "2028-01-15", string dayCount = "30/360",
        string frequency = "SemiAnnual", string basis = "Level", string unit = "Fraction", decimal fixing = 0.03m, int spreadBps = 100,
        decimal? cap = null, decimal? floor = null, string? direction = null, string? adjustment = null, bool adjusted = false, int lag = 0,
        string? resetDate = null)
    {
        var conventions = new Dictionary<string, object?>
        {
            ["accrualAdjusted"] = adjusted,
            ["couponRateUnit"] = unit,
            ["couponCashBasis"] = basis
        };
        if (adjustment is not null)
        {
            conventions["businessDayConvention"] = adjustment;
            conventions["paymentLagBusinessDays"] = lag;
            conventions["paymentCalendars"] = new[] { "WEEKENDS" };
        }
        if (direction is not null)
            conventions["direction"] = direction;
        var terms = new Dictionary<string, object?>
        {
            ["assetClassTermsVersion"] = 2,
            ["issueDate"] = issue,
            ["maturity"] = maturity,
            ["couponType"] = "Floating",
            ["floatingIndex"] = "SOFR",
            ["spreadBps"] = spreadBps,
            ["dayCount"] = dayCount,
            ["par"] = 100m,
            ["paymentFrequency"] = frequency,
            ["resetSchedule"] = new[] { new { resetDate = resetDate ?? issue, fixingRate = fixing } },
            ["scheduleConventions"] = conventions
        };
        if (cap is not null)
            terms["capRate"] = cap;
        if (floor is not null)
            terms["floorRate"] = floor;
        return new(SecurityId, "Bond", SecurityStatusDto.Active, "Synthetic floater", "USD", JsonSerializer.SerializeToElement(new { }),
            JsonSerializer.SerializeToElement(terms), [], [], 7, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null);
    }
}
