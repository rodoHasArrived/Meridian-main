using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;
using Ql = QLNet;
using static Meridian.Contracts.UnitTests.IndependentVerification.QLNetReference;

namespace Meridian.Contracts.UnitTests.IndependentVerification;

/// <summary>
/// Check dates independently of pricing. Both engines receive the same raw bond terms and synthetic
/// closures. QLNet never receives Meridian's resolved grid, adjusted boundaries or payment dates.
/// </summary>
[Trait("Category", "Unit")]
public sealed class QLNetBondScheduleDifferentialTests
{
    private static readonly Guid BondId = new("59ba16b1-f390-478d-943d-b93197fc044a");
    private static readonly DateOnly Holiday = new(2024, 9, 2);
    private static readonly HolidayBusinessDayCalendar Payments = new("TEST", 1, [Holiday]);

    // Saturday 31 August followed by a Monday holiday distinguishes lagging from rolling then lagging.
    [Theory]
    [InlineData("Following", false, 0, "2024-09-03")]
    [InlineData("ModifiedFollowing", false, 0, "2024-08-30")]
    [InlineData("Preceding", false, 0, "2024-08-30")]
    [InlineData(null, false, 1, "2024-09-03")]
    [InlineData(null, false, 2, "2024-09-04")]
    [InlineData("Following", true, 2, "2024-09-05")]
    [InlineData("ModifiedFollowing", true, 2, "2024-09-04")]
    public void Declared_month_end_coupon_dates_match_QLNet(
        string? convention, bool accrualAdjusted, int lag, string augustPayment)
    {
        var issue = new DateOnly(2023, 11, 30);
        var maturity = new DateOnly(2025, 11, 30);
        var result = Generate(issue, maturity, new
        {
            endOfMonthRule = true,
            businessDayConvention = convention,
            accrualAdjusted,
            paymentCalendars = new[] { Payments.CalendarId },
            paymentLagBusinessDays = lag
        });

        var rule = convention switch
        {
            null => Ql.BusinessDayConvention.Unadjusted,
            "Following" => Ql.BusinessDayConvention.Following,
            "ModifiedFollowing" => Ql.BusinessDayConvention.ModifiedFollowing,
            "Preceding" => Ql.BusinessDayConvention.Preceding,
            _ => throw new ArgumentOutOfRangeException(nameof(convention))
        };
        var grid = Grid(issue, maturity, Ql.DateGeneration.Rule.Forward, endOfMonth: true);
        Verify(result, grid, rule, accrualAdjusted, lag);
        result.Periods[0].UnadjustedEnd.Should().Be(new DateOnly(2024, 2, 29));
        result.Periods[2].PaymentDate.Should().Be(DateOnly.ParseExact(augustPayment, "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("Forward", "Short", SchedulePeriodKind.ShortFinalStub)]
    [InlineData("Forward", "Long", SchedulePeriodKind.LongFinalStub)]
    [InlineData("Backward", "Short", SchedulePeriodKind.ShortInitialStub)]
    [InlineData("Backward", "Long", SchedulePeriodKind.LongInitialStub)]
    public void Declared_stub_and_lag_match_an_independently_anchored_grid(
        string direction, string stubPolicy, SchedulePeriodKind expectedKind)
    {
        var issue = new DateOnly(2024, 1, 15);
        var maturity = new DateOnly(2025, 3, 15);
        var result = Generate(issue, maturity, new
        {
            direction,
            stubPolicy,
            paymentCalendars = new[] { Payments.CalendarId },
            paymentLagBusinessDays = 2
        });

        // QLNet generates short stubs by default. For long stubs supply the independently
        // calculated regular boundary, skipping 15 March 2024 or 15 January 2025 respectively.
        var grid = Grid(issue, maturity,
            direction == "Forward" ? Ql.DateGeneration.Rule.Forward : Ql.DateGeneration.Rule.Backward,
            first: expectedKind == SchedulePeriodKind.LongInitialStub ? new DateOnly(2024, 6, 15) : null,
            last: expectedKind == SchedulePeriodKind.LongFinalStub ? new DateOnly(2024, 10, 15) : null);
        Verify(result, grid, Ql.BusinessDayConvention.Unadjusted, accrualAdjusted: false, lag: 2);
        result.Periods.Single(p => p.IsStub).Kind.Should().Be(expectedKind);
    }

    private static ScheduleGenerationResult Generate(DateOnly issue, DateOnly maturity, object scheduleConventions)
    {
        var bond = new SecurityDetailDto(BondId, "Bond", SecurityStatusDto.Active, "Test bond", "USD",
            JsonSerializer.SerializeToElement(new { currency = "USD" }),
            JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = 3,
                issueDate = issue,
                maturity,
                paymentFrequency = "Quarterly",
                couponType = "Fixed",
                couponRate = 4.5m,
                dayCount = "ACT/360",
                par = 1000m,
                scheduleConventions
            }), [], [], 1, DateTimeOffset.UnixEpoch, null);
        var resolution = ScheduleSpecFactory.Resolve(bond, StructuredCashFlowTermsResolver.Resolve(bond),
            new StaticBusinessDayCalendarSource([Payments]));
        resolution.Status.Should().Be(DeclaredScheduleStatus.Declared, resolution.Refusal?.Message);
        var result = ScheduleGenerator.Generate(resolution.Spec!);
        result.Succeeded.Should().BeTrue(result.Failure?.Message);
        result.Diagnostics.Should().BeEmpty();
        result.CalendarsUsed.Should().Contain(new ScheduleCalendarUsage(
            Payments.CalendarId, Payments.ContentHash, ScheduleCalendarPurpose.Payment));
        return result;
    }

    // Generate the contractual grid before applying any business-day conventions.
    private static Ql.Schedule Grid(DateOnly issue, DateOnly maturity, Ql.DateGeneration.Rule direction,
        bool endOfMonth = false, DateOnly? first = null, DateOnly? last = null) =>
        new(ToQl(issue), ToQl(maturity), new Ql.Period(3, Ql.TimeUnit.Months), new Ql.NullCalendar(),
            Ql.BusinessDayConvention.Unadjusted, Ql.BusinessDayConvention.Unadjusted, direction, endOfMonth,
            first.HasValue ? ToQl(first.Value) : null, last.HasValue ? ToQl(last.Value) : null);

    private static void Verify(ScheduleGenerationResult result, Ql.Schedule grid,
        Ql.BusinessDayConvention rule, bool accrualAdjusted, int lag)
    {
        var calendar = new Ql.BespokeCalendar("Test payments");
        calendar.addWeekend(DayOfWeek.Saturday);
        calendar.addWeekend(DayOfWeek.Sunday);
        calendar.addHoliday(ToQl(Holiday));
        Ql.Date Accrual(Ql.Date date) => accrualAdjusted ? calendar.adjust(date, rule) : date;

        var dates = grid.dates();
        result.Periods.Should().HaveCount(dates.Count - 1, Engine);
        for (var i = 1; i < dates.Count; i++)
        {
            var actual = result.Periods[i - 1];
            var start = FromQl(dates[i - 1]);
            var end = FromQl(dates[i]);
            var accrualEnd = Accrual(dates[i]);
            var payment = lag == 0
                ? calendar.adjust(accrualEnd, rule)
                : calendar.advance(accrualEnd, lag, Ql.TimeUnit.Days);
            var context = $"{Engine}, period {i} ({start:yyyy-MM-dd}/{end:yyyy-MM-dd}), calendar {Payments.ContentHash}";
            actual.UnadjustedStart.Should().Be(start, context);
            actual.UnadjustedEnd.Should().Be(end, context);
            SchedulePeriodId.Derive(BondId, "coupon", actual).Should()
                .Be(SchedulePeriodId.Derive(BondId, "coupon", start, end), context);
            actual.IsStub.Should().Be(!grid.isRegular(i), context);
            actual.AccrualStart.Should().Be(FromQl(Accrual(dates[i - 1])), context);
            actual.AccrualEnd.Should().Be(FromQl(accrualEnd), context);
            actual.PaymentDate.Should().Be(FromQl(payment), context);
        }
    }
}
