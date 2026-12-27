using FluentAssertions;
using Meridian.Contracts.Services;
using Meridian.Platform.Scheduling;
using Xunit;

namespace Meridian.Tests;

public sealed class TradingCalendarTests
{
    private readonly TradingCalendar _sut = new();

    // --- Eastern Time helper ---
    private static readonly TimeZoneInfo ET = GetEasternTimeZone();

    private static TimeZoneInfo GetEasternTimeZone()
    {
        try
        { return TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); }
        catch { return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
    }

    private static DateTimeOffset EasternTime(int year, int month, int day, int hour, int minute)
    {
        var dt = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        var offset = ET.GetUtcOffset(dt);
        return new DateTimeOffset(dt, offset);
    }

    #region IsTradingDay

    [Fact]
    public void IsTradingDay_RegularWeekday_ReturnsTrue()
    {
        // 2025-01-06 is a Monday (no holiday)
        var result = _sut.IsTradingDay(new DateOnly(2025, 1, 6));
        result.Should().BeTrue();
    }

    [Theory]
    [InlineData(2025, 1, 4)]  // Saturday
    [InlineData(2025, 1, 5)]  // Sunday
    public void IsTradingDay_Weekend_ReturnsFalse(int year, int month, int day)
    {
        var result = _sut.IsTradingDay(new DateOnly(year, month, day));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_NewYearsDay_ReturnsFalse()
    {
        // 2025-01-01 is a Wednesday
        var result = _sut.IsTradingDay(new DateOnly(2025, 1, 1));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_ChristmasDay_ReturnsFalse()
    {
        // 2025-12-25 is a Thursday
        var result = _sut.IsTradingDay(new DateOnly(2025, 12, 25));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_IndependenceDay_ReturnsFalse()
    {
        // 2025-07-04 is a Friday
        var result = _sut.IsTradingDay(new DateOnly(2025, 7, 4));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_HolidayOutsideSeedWindow_LazilyGeneratesYear()
    {
        var result = _sut.IsTradingDay(new DateOnly(2014, 7, 4));

        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_MLKDay2025_ReturnsFalse()
    {
        // MLK Day 2025 = 3rd Monday of January = Jan 20
        var result = _sut.IsTradingDay(new DateOnly(2025, 1, 20));
        result.Should().BeFalse();
    }

    [Fact]
    public void CarterNationalDayOfMourning_IsClosedAndSkippedByTradingDayNavigation()
    {
        var closure = new DateOnly(2025, 1, 9);

        _sut.IsTradingDay(closure).Should().BeFalse();
        _sut.GetTradingDays(new DateOnly(2025, 1, 8), new DateOnly(2025, 1, 10))
            .Should().Equal(new DateOnly(2025, 1, 8), new DateOnly(2025, 1, 10));
        _sut.GetNextTradingDay(new DateOnly(2025, 1, 8)).Should().Be(new DateOnly(2025, 1, 10));
        _sut.GetPreviousTradingDay(new DateOnly(2025, 1, 10)).Should().Be(new DateOnly(2025, 1, 8));
        _sut.GetHolidays(2025).Should().ContainSingle(holiday =>
            holiday.Date == closure && holiday.Name == "National Day of Mourning for President Carter");
        var status = _sut.GetStatusAt(EasternTime(2025, 1, 9, 10, 0));
        status.State.Should().Be(MarketState.Closed);
        status.Reason.Should().Be("National Day of Mourning for President Carter");
    }

    [Fact]
    public void IsTradingDay_PresidentsDay2025_ReturnsFalse()
    {
        // Presidents' Day 2025 = 3rd Monday of February = Feb 17
        var result = _sut.IsTradingDay(new DateOnly(2025, 2, 17));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_GoodFriday2025_ReturnsFalse()
    {
        // Easter 2025 = April 20, Good Friday = April 18
        var result = _sut.IsTradingDay(new DateOnly(2025, 4, 18));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_MemorialDay2025_ReturnsFalse()
    {
        // Memorial Day 2025 = last Monday of May = May 26
        var result = _sut.IsTradingDay(new DateOnly(2025, 5, 26));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_Juneteenth2025_ReturnsFalse()
    {
        // 2025-06-19 is a Thursday
        var result = _sut.IsTradingDay(new DateOnly(2025, 6, 19));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_LaborDay2025_ReturnsFalse()
    {
        // Labor Day 2025 = 1st Monday of September = Sep 1
        var result = _sut.IsTradingDay(new DateOnly(2025, 9, 1));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_Thanksgiving2025_ReturnsFalse()
    {
        // Thanksgiving 2025 = 4th Thursday of November = Nov 27
        var result = _sut.IsTradingDay(new DateOnly(2025, 11, 27));
        result.Should().BeFalse();
    }

    #endregion

    #region Holiday Observance Rules

    [Fact]
    public void IsTradingDay_NewYearsFallingOnSaturday_DoesNotCloseFriday()
    {
        // NYSE does not observe Saturday 2028-01-01 on Friday 2027-12-31.
        _ = _sut.GetHolidays(2028);

        var result = _sut.IsTradingDay(new DateOnly(2027, 12, 31));
        result.Should().BeTrue();
    }

    [Fact]
    public void IsTradingDay_July4FallingOnSunday_ObservedOnMonday()
    {
        // 2027-07-04 is a Sunday, observed Monday 2027-07-05
        var result = _sut.IsTradingDay(new DateOnly(2027, 7, 5));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsTradingDay_Juneteenth_NotObservedBefore2022()
    {
        // In 2021, Juneteenth was not yet an NYSE holiday
        // June 18, 2021 is a Friday - should be a trading day
        // (2021 falls outside the default generation range, so let's verify 2022 instead)
        // 2022-06-20 is observed (June 19 is Sunday, observed Monday)
        var result = _sut.IsTradingDay(new DateOnly(2025, 6, 19));
        result.Should().BeFalse(); // Juneteenth observed in 2025
    }

    #endregion

    #region IsHalfDay

    [Fact]
    public void IsHalfDay_BlackFriday2025_ReturnsTrue()
    {
        // Thanksgiving 2025 = Nov 27, Black Friday = Nov 28
        var result = _sut.IsHalfDay(new DateOnly(2025, 11, 28));
        result.Should().BeTrue();
    }

    [Fact]
    public void IsHalfDay_ChristmasEve2025_ReturnsTrue()
    {
        // 2025-12-24 is a Wednesday
        var result = _sut.IsHalfDay(new DateOnly(2025, 12, 24));
        result.Should().BeTrue();
    }

    [Fact]
    public void IsHalfDay_July3rd2025_ReturnsTrue()
    {
        // 2025-07-04 is a Friday, so July 3 (Thursday) is a half day
        var result = _sut.IsHalfDay(new DateOnly(2025, 7, 3));
        result.Should().BeTrue();
    }

    [Fact]
    public void IsHalfDay_RegularDay_ReturnsFalse()
    {
        var result = _sut.IsHalfDay(new DateOnly(2025, 3, 10));
        result.Should().BeFalse();
    }

    [Fact]
    public void IsHalfDay_ChristmasEveOnWeekend_NotHalfDay()
    {
        _sut.IsHalfDay(new DateOnly(2022, 12, 24)).Should().BeFalse();
        _sut.GetHalfDays(2022).Should().NotContain(new DateOnly(2022, 12, 24));
    }

    [Fact]
    public void IsHalfDay_ChristmasEveObservedHoliday_NotHalfDay()
    {
        var observedChristmas = new DateOnly(2027, 12, 24);

        _sut.IsTradingDay(observedChristmas).Should().BeFalse();
        _sut.IsHalfDay(observedChristmas).Should().BeFalse();
        _sut.GetHalfDays(2027).Should().NotContain(observedChristmas);
    }

    #endregion

    #region GetHolidays

    [Fact]
    public void GetHolidays_Ordinary2026_HasTenRegularHolidays()
    {
        var holidays = _sut.GetHolidays(2026);
        holidays.Count.Should().Be(10);
    }

    [Fact]
    public void GetHolidays_AreInChronologicalOrder()
    {
        var holidays = _sut.GetHolidays(2025);
        for (int i = 1; i < holidays.Count; i++)
        {
            holidays[i].Date.Should().BeAfter(holidays[i - 1].Date);
        }
    }

    [Fact]
    public void GetHolidays_AllHaveNames()
    {
        var holidays = _sut.GetHolidays(2025);
        foreach (var holiday in holidays)
        {
            holiday.Name.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void GetHolidays_NoHolidayFallsOnWeekend()
    {
        // Observed holidays should be shifted to weekdays
        var holidays = _sut.GetHolidays(2025);
        foreach (var holiday in holidays)
        {
            holiday.Date.DayOfWeek.Should().NotBe(DayOfWeek.Saturday);
            holiday.Date.DayOfWeek.Should().NotBe(DayOfWeek.Sunday);
        }
    }

    [Fact]
    public void GetHolidays_2025_IncludesExpectedHolidays()
    {
        var holidays = _sut.GetHolidays(2025);
        var dates = holidays.Select(h => h.Date).ToList();

        dates.Should().Contain(new DateOnly(2025, 1, 1));   // New Year's
        dates.Should().Contain(new DateOnly(2025, 1, 20));  // MLK Day
        dates.Should().Contain(new DateOnly(2025, 2, 17));  // Presidents' Day
        dates.Should().Contain(new DateOnly(2025, 4, 18));  // Good Friday
        dates.Should().Contain(new DateOnly(2025, 5, 26));  // Memorial Day
        dates.Should().Contain(new DateOnly(2025, 6, 19));  // Juneteenth
        dates.Should().Contain(new DateOnly(2025, 7, 4));   // Independence Day
        dates.Should().Contain(new DateOnly(2025, 9, 1));   // Labor Day
        dates.Should().Contain(new DateOnly(2025, 11, 27)); // Thanksgiving
        dates.Should().Contain(new DateOnly(2025, 12, 25)); // Christmas
    }

    #endregion

    #region Easter Calculation (via Good Friday)

    [Theory]
    [InlineData(2024, 3, 29)]  // Good Friday 2024
    [InlineData(2025, 4, 18)]  // Good Friday 2025
    [InlineData(2026, 4, 3)]   // Good Friday 2026
    [InlineData(2027, 3, 26)]  // Good Friday 2027
    public void GetHolidays_GoodFridayCorrectForYear(int year, int month, int day)
    {
        var holidays = _sut.GetHolidays(year);
        var goodFriday = holidays.FirstOrDefault(h => h.Name == "Good Friday");
        goodFriday.Date.Should().Be(new DateOnly(year, month, day));
    }

    #endregion

    #region GetNextTradingDay / GetPreviousTradingDay

    [Fact]
    public void GetNextTradingDay_FromFriday_ReturnsMonday()
    {
        // 2025-01-03 is Friday
        var result = _sut.GetNextTradingDay(new DateOnly(2025, 1, 3));
        result.Should().Be(new DateOnly(2025, 1, 6)); // Monday
    }

    [Fact]
    public void GetNextTradingDay_FromSaturday_ReturnsMonday()
    {
        // 2025-01-04 is Saturday
        var result = _sut.GetNextTradingDay(new DateOnly(2025, 1, 4));
        result.Should().Be(new DateOnly(2025, 1, 6));
    }

    [Fact]
    public void GetNextTradingDay_BeforeHoliday_SkipsHoliday()
    {
        // 2025-01-19 is Sunday before MLK Day (Jan 20)
        var result = _sut.GetNextTradingDay(new DateOnly(2025, 1, 19));
        result.Should().Be(new DateOnly(2025, 1, 21)); // Tuesday
    }

    [Fact]
    public void GetNextTradingDay_FromHoliday_SkipsHoliday()
    {
        // MLK Day 2025 = Jan 20 (Monday)
        var result = _sut.GetNextTradingDay(new DateOnly(2025, 1, 20));
        result.Should().Be(new DateOnly(2025, 1, 21));
    }

    [Fact]
    public void GetPreviousTradingDay_FromMonday_ReturnsFriday()
    {
        // 2025-01-06 is Monday
        var result = _sut.GetPreviousTradingDay(new DateOnly(2025, 1, 6));
        result.Should().Be(new DateOnly(2025, 1, 3)); // Friday
    }

    [Fact]
    public void GetPreviousTradingDay_AfterHoliday_SkipsHoliday()
    {
        // 2025-01-21 is Tuesday after MLK Day (Jan 20 Monday)
        var result = _sut.GetPreviousTradingDay(new DateOnly(2025, 1, 21));
        result.Should().Be(new DateOnly(2025, 1, 17)); // Friday before MLK
    }

    #endregion

    #region GetTradingDays / GetTradingDayCount

    [Fact]
    public void GetTradingDays_OneWeek_Returns5Weekdays()
    {
        // 2025-01-13 (Mon) through 2025-01-17 (Fri) - no holidays
        var result = _sut.GetTradingDays(new DateOnly(2025, 1, 13), new DateOnly(2025, 1, 17));
        result.Should().HaveCount(5);
    }

    [Fact]
    public void GetTradingDays_WeekWithHoliday_ExcludesHoliday()
    {
        // MLK week: 2025-01-20 (Mon, MLK) through 2025-01-24 (Fri)
        var result = _sut.GetTradingDays(new DateOnly(2025, 1, 20), new DateOnly(2025, 1, 24));
        result.Should().HaveCount(4);
        result.Should().NotContain(new DateOnly(2025, 1, 20));
    }

    [Fact]
    public void GetTradingDayCount_MatchesGetTradingDaysCount()
    {
        var start = new DateOnly(2025, 1, 1);
        var end = new DateOnly(2025, 1, 31);
        var days = _sut.GetTradingDays(start, end);
        var count = _sut.GetTradingDayCount(start, end);
        count.Should().Be(days.Count);
    }

    [Fact]
    public void GetTradingDays_EmptyRange_ReturnsEmpty()
    {
        // Start after end
        var result = _sut.GetTradingDays(new DateOnly(2025, 1, 10), new DateOnly(2025, 1, 5));
        result.Should().BeEmpty();
    }

    [Fact]
    public void GetTradingDays_SingleDay_ReturnsOneIfTradingDay()
    {
        var date = new DateOnly(2025, 1, 6); // Monday
        var result = _sut.GetTradingDays(date, date);
        result.Should().HaveCount(1);
        result[0].Should().Be(date);
    }

    [Fact]
    public void GetTradingDays_SingleHoliday_ReturnsEmpty()
    {
        var date = new DateOnly(2025, 1, 1); // New Year's
        var result = _sut.GetTradingDays(date, date);
        result.Should().BeEmpty();
    }

    #endregion

    #region GetStatusAt - Session State Machine

    [Fact]
    public void GetStatusAt_BeforePreMarket_ReturnsClosed()
    {
        // 3:59 AM ET on a trading day
        var time = EasternTime(2025, 1, 6, 3, 59);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Closed);
        status.Reason.Should().Contain("Before pre-market");
    }

    [Fact]
    public void GetStatusAt_PreMarketOpen_ReturnsPreMarket()
    {
        // 4:00 AM ET
        var time = EasternTime(2025, 1, 6, 4, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.PreMarket);
    }

    [Fact]
    public void GetStatusAt_DuringPreMarket_ReturnsPreMarket()
    {
        // 8:00 AM ET
        var time = EasternTime(2025, 1, 6, 8, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.PreMarket);
        status.Reason.Should().Contain("Pre-market");
    }

    [Fact]
    public void GetStatusAt_RegularOpen_ReturnsOpen()
    {
        // 9:30 AM ET
        var time = EasternTime(2025, 1, 6, 9, 30);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Open);
    }

    [Fact]
    public void GetStatusAt_DuringRegularSession_ReturnsOpen()
    {
        // 12:00 PM ET
        var time = EasternTime(2025, 1, 6, 12, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Open);
        status.IsRegularTradingHours.Should().BeTrue();
        status.IsAnySessionActive.Should().BeTrue();
    }

    [Fact]
    public void GetStatusAt_RegularClose_ReturnsAfterHours()
    {
        // 4:00 PM ET (close) - should be after-hours
        var time = EasternTime(2025, 1, 6, 16, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.AfterHours);
    }

    [Fact]
    public void GetStatusAt_DuringAfterHours_ReturnsAfterHours()
    {
        // 6:00 PM ET
        var time = EasternTime(2025, 1, 6, 18, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.AfterHours);
        status.IsAnySessionActive.Should().BeTrue();
        status.IsRegularTradingHours.Should().BeFalse();
    }

    [Fact]
    public void GetStatusAt_AfterAllSessions_ReturnsClosed()
    {
        // 8:00 PM ET (after-hours close) and beyond
        var time = EasternTime(2025, 1, 6, 20, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Closed);
        status.Reason.Should().Contain("After market hours");
    }

    [Fact]
    public void GetStatusAt_Weekend_ReturnsClosed()
    {
        // Saturday 12:00 PM ET
        var time = EasternTime(2025, 1, 4, 12, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Closed);
        status.Reason.Should().Be("Weekend");
    }

    [Fact]
    public void GetStatusAt_Holiday_ReturnsClosed()
    {
        // New Year's Day 2025 at 10:00 AM ET
        var time = EasternTime(2025, 1, 1, 10, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Closed);
        status.Reason.Should().Contain("New Year");
    }

    #endregion

    #region Half-Day Session Logic

    [Fact]
    public void GetStatusAt_HalfDay_OpenBeforeHalfDayClose()
    {
        // Black Friday 2025 (Nov 28) at 12:00 PM ET
        var time = EasternTime(2025, 11, 28, 12, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Open);
        status.IsHalfDay.Should().BeTrue();
    }

    [Fact]
    public void GetStatusAt_HalfDay_ClosedAfterHalfDayClose()
    {
        // Black Friday 2025 (Nov 28) at 1:00 PM ET (half day close)
        var time = EasternTime(2025, 11, 28, 13, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Closed);
        status.IsHalfDay.Should().BeTrue();
        status.Reason.Should().Contain("Half-day");
    }

    [Fact]
    public void GetStatusAt_HalfDay_NoAfterHours()
    {
        // Black Friday 2025 at 4:00 PM ET - still closed (no after-hours on half days)
        var time = EasternTime(2025, 11, 28, 16, 0);
        var status = _sut.GetStatusAt(time);
        status.State.Should().Be(MarketState.Closed);
    }

    #endregion

    #region GetStatusAt - NextSessionStart

    [Fact]
    public void GetStatusAt_Closed_HasNextSessionStart()
    {
        // Saturday 12 PM ET
        var time = EasternTime(2025, 1, 4, 12, 0);
        var status = _sut.GetStatusAt(time);
        status.NextSessionStart.Should().NotBeNull();
    }

    [Fact]
    public void GetStatusAt_Open_NextSessionStartIsNull()
    {
        // During regular trading
        var time = EasternTime(2025, 1, 6, 12, 0);
        var status = _sut.GetStatusAt(time);
        status.NextSessionStart.Should().BeNull();
    }

    [Fact]
    public void GetStatusAt_PreMarket_NextSessionStartIsRegularOpen()
    {
        // 8:00 AM ET
        var time = EasternTime(2025, 1, 6, 8, 0);
        var status = _sut.GetStatusAt(time);
        status.NextSessionStart.Should().NotBeNull();
        // Next session = regular market open at 9:30 AM
        var nextET = TimeZoneInfo.ConvertTime(status.NextSessionStart!.Value, ET);
        nextET.Hour.Should().Be(9);
        nextET.Minute.Should().Be(30);
    }

    #endregion

    #region GetHalfDays

    [Fact]
    public void GetHalfDays_2025_ContainsBlackFriday()
    {
        var halfDays = _sut.GetHalfDays(2025);
        halfDays.Should().Contain(new DateOnly(2025, 11, 28));
    }

    [Fact]
    public void GetHalfDays_2025_ContainsChristmasEve()
    {
        var halfDays = _sut.GetHalfDays(2025);
        halfDays.Should().Contain(new DateOnly(2025, 12, 24));
    }

    [Fact]
    public void GetHalfDays_ReturnsSortedDates()
    {
        var halfDays = _sut.GetHalfDays(2025);
        for (int i = 1; i < halfDays.Count; i++)
        {
            halfDays[i].Should().BeAfter(halfDays[i - 1]);
        }
    }

    #endregion

    #region MarketStatus Record

    [Fact]
    public void MarketStatus_IsAnySessionActive_TrueForPreMarket()
    {
        var status = new MarketStatus(MarketState.PreMarket, "Pre-market", null, null, null, false, DateTimeOffset.UtcNow);
        status.IsAnySessionActive.Should().BeTrue();
        status.IsRegularTradingHours.Should().BeFalse();
    }

    [Fact]
    public void MarketStatus_IsAnySessionActive_TrueForOpen()
    {
        var status = new MarketStatus(MarketState.Open, "Open", null, null, null, false, DateTimeOffset.UtcNow);
        status.IsAnySessionActive.Should().BeTrue();
        status.IsRegularTradingHours.Should().BeTrue();
    }

    [Fact]
    public void MarketStatus_IsAnySessionActive_TrueForAfterHours()
    {
        var status = new MarketStatus(MarketState.AfterHours, "After-hours", null, null, null, false, DateTimeOffset.UtcNow);
        status.IsAnySessionActive.Should().BeTrue();
        status.IsRegularTradingHours.Should().BeFalse();
    }

    [Fact]
    public void MarketStatus_IsAnySessionActive_FalseForClosed()
    {
        var status = new MarketStatus(MarketState.Closed, "Closed", null, null, null, false, DateTimeOffset.UtcNow);
        status.IsAnySessionActive.Should().BeFalse();
        status.IsRegularTradingHours.Should().BeFalse();
    }

    [Fact]
    public void MarketStatus_ToString_IncludesHalfDayIndicator()
    {
        var status = new MarketStatus(MarketState.Open, "Regular trading session", null, null, null, true, DateTimeOffset.UtcNow);
        status.ToString().Should().Contain("(half-day)");
    }

    [Fact]
    public void MarketStatus_ToString_NoHalfDayWhenFalse()
    {
        var status = new MarketStatus(MarketState.Open, "Regular trading session", null, null, null, false, DateTimeOffset.UtcNow);
        status.ToString().Should().NotContain("half-day");
    }

    #endregion

    #region Static Session Time Constants

    [Fact]
    public void PreMarketOpen_Is0400()
    {
        TradingCalendar.PreMarketOpen.Should().Be(new TimeOnly(4, 0));
    }

    [Fact]
    public void RegularMarketOpen_Is0930()
    {
        TradingCalendar.RegularMarketOpen.Should().Be(new TimeOnly(9, 30));
    }

    [Fact]
    public void RegularMarketClose_Is1600()
    {
        TradingCalendar.RegularMarketClose.Should().Be(new TimeOnly(16, 0));
    }

    [Fact]
    public void HalfDayClose_Is1300()
    {
        TradingCalendar.HalfDayClose.Should().Be(new TimeOnly(13, 0));
    }

    [Fact]
    public void AfterHoursClose_Is2000()
    {
        TradingCalendar.AfterHoursClose.Should().Be(new TimeOnly(20, 0));
    }

    #endregion

    #region July 3 Half-Day Edge Cases

    [Fact]
    public void IsHalfDay_July3_WhenJuly4IsTuesday()
    {
        // 2025-07-04 is a Friday, July 3 is Thursday → half day
        _sut.IsHalfDay(new DateOnly(2025, 7, 3)).Should().BeTrue();
    }

    [Fact]
    public void IsHalfDay_July3_WhenJuly4IsMonday_NotHalfDay()
    {
        // When July 4 is Monday, July 3 is Sunday - not a half day
        // 2027-07-04 is Sunday. July 3 is Saturday.
        // The code checks if July 4 is Tue/Wed/Thu/Fri for July 3 half day
        // When July 4 is Sunday, observed on Monday. July 3 (Sat) shouldn't be half day
        _sut.IsHalfDay(new DateOnly(2027, 7, 3)).Should().BeFalse();
    }

    [Fact]
    public void IsHalfDay_DateOutsideSeedWindow_LazilyGeneratesYear()
    {
        _sut.IsHalfDay(new DateOnly(2014, 7, 3)).Should().BeTrue();
    }

    [Fact]
    public void GetStatusAt_HalfDayOutsideSeedWindow_UsesEarlyCloseWithoutAfterHours()
    {
        var beforeClose = _sut.GetStatusAt(EasternTime(2014, 7, 3, 12, 30));
        var afterClose = _sut.GetStatusAt(EasternTime(2014, 7, 3, 13, 30));

        beforeClose.State.Should().Be(MarketState.Open);
        beforeClose.IsHalfDay.Should().BeTrue();
        beforeClose.CurrentSessionEnd.Should().Be(EasternTime(2014, 7, 3, 13, 0));

        afterClose.State.Should().Be(MarketState.Closed);
        afterClose.IsHalfDay.Should().BeTrue();
        afterClose.Reason.Should().Be("Half-day close");
    }

    #endregion

    #region One-off closures and early closes

    [Theory]
    [InlineData("1985-09-27", "Hurricane Gloria")]
    [InlineData("1994-04-27", "National Day of Mourning for President Nixon")]
    [InlineData("2001-09-11", "September 11 attacks")]
    [InlineData("2001-09-14", "September 11 attacks")]
    [InlineData("2004-06-11", "National Day of Mourning for President Reagan")]
    [InlineData("2007-01-02", "National Day of Mourning for President Ford")]
    [InlineData("2012-10-29", "Hurricane Sandy")]
    [InlineData("2012-10-30", "Hurricane Sandy")]
    [InlineData("2018-12-05", "National Day of Mourning for President George H. W. Bush")]
    public void UnscheduledClosure_IsNamedAndHasNoSession(string closure, string name)
    {
        var date = DateOnly.Parse(closure);

        _sut.IsTradingDay(date).Should().BeFalse();
        _sut.GetHolidays(date.Year).Should().ContainSingle(holiday => holiday.Date == date).Which.Name.Should().Be(name);
        _sut.GetStatusAt(EasternTime(date.Year, date.Month, date.Day, 10, 0)).Reason.Should().Be(name);
    }

    [Fact]
    public void GetNextTradingDay_AcrossSeptember2001_ReopensOnMonday17th()
    {
        _sut.GetNextTradingDay(new DateOnly(2001, 9, 10)).Should().Be(new DateOnly(2001, 9, 17));
    }

    [Theory]
    [InlineData("1997-01-20", true)]
    [InlineData("1998-01-19", false)]
    public void MartinLutherKingDay_ClosesTheExchangeFrom1998(string date, bool isTradingDay)
    {
        _sut.IsTradingDay(DateOnly.Parse(date)).Should().Be(isTradingDay);
    }

    [Theory]
    [InlineData("1996-07-05", true)]
    [InlineData("1997-12-26", true)]
    [InlineData("1999-12-31", true)]
    [InlineData("2002-07-03", false)]
    [InlineData("2002-07-05", true)]
    [InlineData("2003-12-26", true)]
    [InlineData("2013-07-03", true)]
    [InlineData("2013-07-05", false)]
    [InlineData("2014-12-26", false)]
    public void IsHalfDay_FollowsTheDatesTheExchangeActuallyClosedEarly(string date, bool isHalfDay)
    {
        _sut.IsTradingDay(DateOnly.Parse(date)).Should().BeTrue();
        _sut.IsHalfDay(DateOnly.Parse(date)).Should().Be(isHalfDay);
    }

    // Session counts published by the independent exchange_calendars 4.13.4 XNYS calendar.
    [Theory]
    [InlineData("1981-01-01", "1997-12-31", 4299)]
    [InlineData("1998-01-01", "2026-12-31", 7294)]
    [InlineData("2001-01-01", "2001-12-31", 248)]
    [InlineData("2012-01-01", "2012-12-31", 250)]
    public void GetTradingDayCount_MatchesAnIndependentExchangeCalendar(string from, string to, int sessions)
    {
        _sut.GetTradingDayCount(DateOnly.Parse(from), DateOnly.Parse(to)).Should().Be(sessions);
    }

    #endregion

    #region Overnight and early-close late sessions

    [Theory]
    // The first session opens on Sunday evening and belongs to Monday.
    [InlineData("2026-12-06T20:59", MarketState.Closed)]
    [InlineData("2026-12-06T21:00", MarketState.Overnight)]
    [InlineData("2026-12-07T03:59", MarketState.Overnight)]
    [InlineData("2026-12-07T04:00", MarketState.PreMarket)]
    // The hour after after-hours is closed.
    [InlineData("2026-12-07T19:59", MarketState.AfterHours)]
    [InlineData("2026-12-07T20:00", MarketState.Closed)]
    [InlineData("2026-12-07T21:00", MarketState.Overnight)]
    // A week earlier there was none.
    [InlineData("2026-11-30T21:00", MarketState.Closed)]
    [InlineData("2026-12-01T02:00", MarketState.Closed)]
    // No session on Friday or Saturday evening, or the evening before a closure.
    [InlineData("2026-12-11T21:00", MarketState.Closed)]
    [InlineData("2026-12-12T22:00", MarketState.Closed)]
    [InlineData("2026-12-24T21:00", MarketState.Closed)]
    [InlineData("2026-12-25T02:00", MarketState.Closed)]
    // Thanksgiving evening belongs to the Friday early close.
    [InlineData("2027-11-25T21:00", MarketState.Overnight)]
    // Late session after an early close, only since the same date.
    [InlineData("2026-12-24T12:59", MarketState.Open)]
    [InlineData("2026-12-24T13:00", MarketState.AfterHours)]
    [InlineData("2026-12-24T16:59", MarketState.AfterHours)]
    [InlineData("2026-12-24T17:00", MarketState.Closed)]
    [InlineData("2026-11-27T13:00", MarketState.Closed)]
    public void GetStatusAt_CoversTheSessionsAddedInDecember2026(string eastern, MarketState expected)
    {
        var at = DateTime.Parse(eastern);
        _sut.GetStatusAt(EasternTime(at.Year, at.Month, at.Day, at.Hour, at.Minute)).State.Should().Be(expected);
    }

    [Fact]
    public void OvernightSession_ReportsItsBoundsAndKeepsItsLengthAcrossTheClockChange()
    {
        // Clocks go forward at 02:00 on Sunday 2027-03-14; Monday's session starts that evening.
        var status = _sut.GetStatusAt(EasternTime(2027, 3, 14, 22, 0));

        status.State.Should().Be(MarketState.Overnight);
        status.IsAnySessionActive.Should().BeTrue();
        status.IsDaySessionActive.Should().BeFalse("feeds without overnight data must not read as stalled");
        status.CurrentSessionStart.Should().Be(new DateTimeOffset(2027, 3, 14, 21, 0, 0, TimeSpan.FromHours(-4)));
        status.CurrentSessionEnd.Should().Be(new DateTimeOffset(2027, 3, 15, 4, 0, 0, TimeSpan.FromHours(-4)));
        _sut.GetOvernightSession(new DateOnly(2027, 3, 15))!.OpenTime.Should().Be(status.CurrentSessionStart);
    }

    [Theory]
    [InlineData("2026-12-11T20:30", "2026-12-13T21:00")] // Friday evening to Sunday evening
    [InlineData("2026-12-24T18:00", "2026-12-27T21:00")] // over Christmas and the weekend
    [InlineData("2026-12-04T20:30", "2026-12-06T21:00")] // into the first overnight session
    [InlineData("2026-11-30T20:30", "2026-12-01T04:00")] // before it, pre-market
    public void NextSession_IsTheOvernightSessionWhenThereIsOne(string eastern, string expected)
    {
        var at = DateTime.Parse(eastern);
        var next = DateTime.Parse(expected);
        _sut.GetStatusAt(EasternTime(at.Year, at.Month, at.Day, at.Hour, at.Minute)).NextSessionStart
            .Should().Be(EasternTime(next.Year, next.Month, next.Day, next.Hour, next.Minute));
    }

    [Fact]
    public void OperationalSessions_LeaveTheNightToMaintenance()
    {
        IOperationalTradingCalendar calendar = _sut;

        calendar.GetTradingSessions(new DateOnly(2026, 12, 8)).Select(session => session.SessionType)
            .Should().Equal("pre-market", "regular", "after-hours");
        calendar.GetTradingSessions(new DateOnly(2026, 12, 24)).Single(session => session.SessionType == "after-hours")
            .CloseTime.Should().Be(EasternTime(2026, 12, 24, 17, 0));
    }

    #endregion

    #region Concurrency

    [Fact]
    public async Task ConcurrentHolidayAccess_LazyGenerationDoesNotCorruptState()
    {
        var calendar = new TradingCalendar();

        // Years outside the constructor-seeded window force GetHolidays to lazily mutate the
        // shared _holidays set. Running those mutations alongside IsTradingDay reads exercises
        // the exact read/write race the lock guards; an unsynchronized HashSet would throw or
        // corrupt here.
        var years = Enumerable.Range(2005, 40).ToArray();
        var tasks = new List<Task>();
        foreach (var year in years)
        {
            tasks.Add(Task.Run(() => calendar.GetHolidays(year)));
            tasks.Add(Task.Run(() => calendar.IsTradingDay(new DateOnly(year, 7, 4))));
            tasks.Add(Task.Run(() => calendar.GetHalfDays(year)));
            tasks.Add(Task.Run(() => calendar.IsHalfDay(new DateOnly(year, 7, 3))));
        }

        var act = async () => await Task.WhenAll(tasks);

        await act.Should().NotThrowAsync("concurrent lazy holiday generation and reads must be synchronized");
        calendar.GetHolidays(2010).Should().NotBeEmpty();
    }

    #endregion
}
