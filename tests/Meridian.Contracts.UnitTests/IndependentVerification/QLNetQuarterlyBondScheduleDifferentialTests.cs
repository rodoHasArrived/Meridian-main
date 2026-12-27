using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;
using QLNet;
using QlConvention = QLNet.BusinessDayConvention;
using static Meridian.Contracts.UnitTests.IndependentVerification.QLNetReference;

namespace Meridian.Contracts.UnitTests.IndependentVerification;

/// <summary>Compare declared bond dates only. Pricing a delayed payment is a separate check.</summary>
public sealed class QLNetQuarterlyBondScheduleDifferentialTests
{
    [Theory]
    [InlineData(QlConvention.ModifiedFollowing, false, 0)]
    [InlineData(QlConvention.Following, false, 0)]
    [InlineData(QlConvention.Unadjusted, false, 2)]
    [InlineData(QlConvention.Following, true, 2)]
    [InlineData(QlConvention.ModifiedFollowing, true, 2)]
    [InlineData(QlConvention.Preceding, true, 1)]
    [InlineData(QlConvention.Following, true, 2, DateGeneration.Rule.Forward, 15)]
    [InlineData(QlConvention.ModifiedFollowing, true, 2, DateGeneration.Rule.Backward, 15)]
    public void DeclaredQuarterlyBond_MatchesIndependentGridAccrualAndPaymentDates(
        QlConvention convention, bool adjustAccrual, int lag,
        DateGeneration.Rule direction = DateGeneration.Rule.Forward, int maturityDay = 31)
    {
        var issue = new DateOnly(2026, 1, 31);
        var maturity = new DateOnly(2027, 1, maturityDay);
        // Friday closure before a Saturday coupon and Monday closure after it distinguish
        // rolling before counting from counting directly from the unadjusted boundary.
        DateOnly[] holidays = [new(2026, 10, 30), new(2026, 11, 2), new(2027, 2, 1)];
        var calendar = new HolidayBusinessDayCalendar("SYNTH", 1, holidays);
        var terms = JsonSerializer.SerializeToElement(new
        {
            assetClassTermsVersion = 2,
            issueDate = issue,
            maturity,
            couponType = "Fixed",
            couponRate = 4.5m,
            dayCount = "ACT/360",
            par = 1000,
            paymentFrequency = "Quarterly",
            scheduleConventions = new
            {
                direction = direction.ToString(),
                paymentCalendars = new[] { calendar.CalendarId },
                businessDayConvention = convention.ToString(),
                accrualAdjusted = adjustAccrual,
                paymentLagBusinessDays = lag
            }
        });
        var bond = new SecurityDetailDto(
            Guid.Parse("1741820e-e31c-46ee-99f9-cd2ef638aa29"), "Bond", SecurityStatusDto.Active,
            "Synthetic bond", "USD", JsonSerializer.SerializeToElement(new { currency = "USD" }),
            terms, [], [], 1, DateTimeOffset.UnixEpoch, null);
        var resolution = ScheduleSpecFactory.Resolve(bond, StructuredCashFlowTermsResolver.Resolve(bond),
            new StaticBusinessDayCalendarSource([calendar]));
        resolution.Status.Should().Be(DeclaredScheduleStatus.Declared, resolution.Refusal?.Message);
        var actual = ScheduleGenerator.Generate(resolution.Spec!);
        actual.Succeeded.Should().BeTrue(actual.Failure?.Message);
        actual.Diagnostics.Should().BeEmpty();
        actual.CalendarsUsed.Should().Contain(c => c.Purpose == ScheduleCalendarPurpose.Payment
            && c.CalendarId == calendar.CalendarId && c.ContentHash == calendar.ContentHash);

        // Only raw contract inputs and explicit closures are shared with the reference engine.
        var reference = new BespokeCalendar("SYNTH");
        reference.addWeekend(DayOfWeek.Saturday);
        reference.addWeekend(DayOfWeek.Sunday);
        foreach (var holiday in holidays)
            reference.addHoliday(ToQl(holiday));

        var grid = new Schedule(ToQl(issue), ToQl(maturity), new Period(Frequency.Quarterly),
            new NullCalendar(), QlConvention.Unadjusted, QlConvention.Unadjusted,
            direction, false).dates();
        grid.Should().HaveCount(5);
        actual.Periods.Should().HaveCount(grid.Count - 1);
        var accrual = adjustAccrual ? convention : QlConvention.Unadjusted;
        for (var i = 0; i < actual.Periods.Count; i++)
        {
            var period = actual.Periods[i];
            var end = reference.adjust(grid[i + 1], accrual);
            var payment = lag == 0
                ? reference.adjust(end, convention)
                : reference.advance(end, lag, TimeUnit.Days);
            period.IsStub.Should().Be(maturityDay != 31 && i == (direction == DateGeneration.Rule.Forward ? 3 : 0));
            period.UnadjustedStart.Should().Be(FromQl(grid[i]));
            period.UnadjustedEnd.Should().Be(FromQl(grid[i + 1]));
            period.AccrualStart.Should().Be(FromQl(reference.adjust(grid[i], accrual)));
            period.AccrualEnd.Should().Be(FromQl(end));
            period.PaymentDate.Should().Be(FromQl(payment), "period {0} must agree with {1}", i + 1, Engine);
        }
    }
}
