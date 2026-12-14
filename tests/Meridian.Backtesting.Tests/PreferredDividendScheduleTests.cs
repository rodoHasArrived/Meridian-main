using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

namespace Meridian.Backtesting.Tests;

public sealed class PreferredDividendScheduleTests
{
    [Fact]
    public void Create_DefaultQuarterlySchedule_PaysAQuarterOfTheCouponEachPaymentMonth()
    {
        var events = PreferredDividendSchedule.Create(
            "pcg-pa", 1.50m, new DateOnly(2016, 1, 1), new DateOnly(2016, 12, 31));

        events.Select(e => DateOnly.FromDateTime(e.EffectiveAt.UtcDateTime)).Should().Equal(
            new DateOnly(2016, 2, 15), new DateOnly(2016, 5, 15), new DateOnly(2016, 8, 15), new DateOnly(2016, 11, 15));
        events.Should().OnlyContain(e =>
            e.Symbol == "PCG-PA" && e.EventType == AssetEventType.Dividend && e.CashPerShare == 0.375m);
    }

    [Fact]
    public void Create_ExcludesDatesOutsideRangeAndInsideSuspension()
    {
        var events = PreferredDividendSchedule.Create(
            "PCG-PB", 1.375m, new DateOnly(2017, 3, 1), new DateOnly(2018, 12, 31),
            suspendedFrom: new DateOnly(2018, 1, 1));

        events.Select(e => DateOnly.FromDateTime(e.EffectiveAt.UtcDateTime)).Should().Equal(
            new DateOnly(2017, 5, 15), new DateOnly(2017, 8, 15), new DateOnly(2017, 11, 15));
    }

    [Fact]
    public void Create_ClampsPaymentDayToMonthLength()
    {
        var events = PreferredDividendSchedule.Create(
            "X", 1m, new DateOnly(2015, 1, 1), new DateOnly(2015, 12, 31), paymentMonths: [2], paymentDay: 31);

        events.Should().ContainSingle()
            .Which.EffectiveAt.UtcDateTime.Should().Be(new DateTime(2015, 2, 28, 0, 0, 0, DateTimeKind.Utc));
    }
}
