using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Services;

namespace Meridian.Platform.Scheduling;

/// <summary>
/// Provides US market trading calendar functionality including:
/// - Market holidays (NYSE/NASDAQ)
/// - Half-day trading sessions
/// - Regular, pre-market, and after-hours session times
/// - Timezone-aware market status queries
/// </summary>
/// <remarks>
/// Recurring holidays come from rules; one-off closures and early closes are listed by date. Trading
/// days match two independent sources, LEAN's exchange-hours database (1998 onward) and
/// exchange_calendars XNYS (1981 onward); early closes match from 1993, except 1999-12-31, which LEAN
/// lists as a full day. Earlier years follow the modern rules and are approximate.
/// <see cref="ExchangeHoursCheck"/> repeats the LEAN comparison.
/// <para>
/// From <see cref="UsEquityTradeDate.FirstOvernightDate"/> the exchanges also trade overnight and
/// after an early close. Overnight trading is reported by <see cref="GetStatusAt"/> and
/// <see cref="GetOvernightSession"/> but is not one of the day sessions operational scheduling uses:
/// maintenance runs overnight, and most feeds carry no overnight data.
/// </para>
/// </remarks>
public sealed class TradingCalendar : IOperationalTradingCalendar
{
    private readonly TimeZoneInfo _easternTimeZone;

    // Guards every read and write of the lazily extended calendar sets. A concurrent
    // reader calling Contains/Any while another thread mutates a HashSet would corrupt it
    // or throw.
    private readonly Lock _holidaysLock = new();
    private readonly Lock _halfDaysLock = new();
    private readonly HashSet<DateOnly> _holidays;
    private readonly HashSet<int> _generatedHolidayYears;
    private readonly HashSet<DateOnly> _halfDays;
    private readonly HashSet<int> _generatedHalfDayYears;

    /// <summary>
    /// Pre-market session start time (4:00 AM ET).
    /// </summary>
    public static readonly TimeOnly PreMarketOpen = new(4, 0);

    /// <summary>
    /// Regular session start time (9:30 AM ET).
    /// </summary>
    public static readonly TimeOnly RegularMarketOpen = new(9, 30);

    /// <summary>
    /// Regular session end time (4:00 PM ET).
    /// </summary>
    public static readonly TimeOnly RegularMarketClose = new(16, 0);

    /// <summary>
    /// Half-day session end time (1:00 PM ET).
    /// </summary>
    public static readonly TimeOnly HalfDayClose = new(13, 0);

    /// <summary>
    /// After-hours session end time (8:00 PM ET).
    /// </summary>
    public static readonly TimeOnly AfterHoursClose = new(20, 0);

    /// <summary>
    /// After-hours end on an early-close day (5:00 PM ET).
    /// </summary>
    public static readonly TimeOnly HalfDayAfterHoursClose = new(17, 0);

    /// <summary>
    /// Overnight session start, on the evening before its trading day (9:00 PM ET). It ends at
    /// <see cref="PreMarketOpen"/>.
    /// </summary>
    public static readonly TimeOnly OvernightOpen = new(21, 0);

    /// <summary>
    /// The first year the exchange closed for Martin Luther King Jr. Day.
    /// </summary>
    private const int FirstMartinLutherKingYear = 1998;

    /// <summary>
    /// The first year July 3 rather than July 5 was the early close when July 4 is a Thursday.
    /// </summary>
    private const int FirstJulyThirdBeforeThursdayYear = 2013;

    /// <summary>Full-day closures that no recurring rule produces.</summary>
    private static readonly Dictionary<DateOnly, string> UnscheduledClosures = new()
    {
        [new(1985, 9, 27)] = "Hurricane Gloria",
        [new(1994, 4, 27)] = "National Day of Mourning for President Nixon",
        [new(2001, 9, 11)] = "September 11 attacks",
        [new(2001, 9, 12)] = "September 11 attacks",
        [new(2001, 9, 13)] = "September 11 attacks",
        [new(2001, 9, 14)] = "September 11 attacks",
        [new(2004, 6, 11)] = "National Day of Mourning for President Reagan",
        [new(2007, 1, 2)] = "National Day of Mourning for President Ford",
        [new(2012, 10, 29)] = "Hurricane Sandy",
        [new(2012, 10, 30)] = "Hurricane Sandy",
        [new(2018, 12, 5)] = "National Day of Mourning for President George H. W. Bush",
        [new(2025, 1, 9)] = "National Day of Mourning for President Carter",
    };

    /// <summary>
    /// 1:00 PM closes that no recurring rule produces: two Fridays after a Thursday Christmas, and the
    /// last trading day before the year 2000.
    /// </summary>
    private static readonly DateOnly[] UnscheduledHalfDays = [new(1997, 12, 26), new(1999, 12, 31), new(2003, 12, 26)];

    /// <summary>
    /// Creates a new trading calendar with US market holidays.
    /// </summary>
    public TradingCalendar()
    {
        _easternTimeZone = TimeZoneInfo.FindSystemTimeZoneById(GetEasternTimeZoneId());
        var firstSeedYear = DateTime.UtcNow.Year - 1;
        var lastSeedYear = DateTime.UtcNow.Year + 2;
        _holidays = GenerateHolidays(firstSeedYear, lastSeedYear);
        _generatedHolidayYears = Enumerable.Range(firstSeedYear, lastSeedYear - firstSeedYear + 1).ToHashSet();
        _halfDays = GenerateHalfDays(firstSeedYear, lastSeedYear);
        _generatedHalfDayYears = Enumerable.Range(firstSeedYear, lastSeedYear - firstSeedYear + 1).ToHashSet();
    }

    /// <summary>
    /// Gets the current market status.
    /// </summary>
    public MarketStatus GetCurrentStatus()
    {
        return GetStatusAt(DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Gets the market status at a specific time.
    /// </summary>
    public MarketStatus GetStatusAt(DateTimeOffset utcTime)
    {
        var easternTime = TimeZoneInfo.ConvertTime(utcTime, _easternTimeZone);
        var date = DateOnly.FromDateTime(easternTime.DateTime);
        var time = TimeOnly.FromDateTime(easternTime.DateTime);

        if (OvernightTradingDay(date, time) is { } overnightDay)
        {
            return new MarketStatus(
                State: MarketState.Overnight,
                Reason: "Overnight session",
                CurrentSessionStart: CombineDateTime(overnightDay.AddDays(-1), OvernightOpen, _easternTimeZone),
                CurrentSessionEnd: CombineDateTime(overnightDay, PreMarketOpen, _easternTimeZone),
                NextSessionStart: CombineDateTime(overnightDay, PreMarketOpen, _easternTimeZone),
                IsHalfDay: IsHalfDay(overnightDay),
                EasternTime: easternTime
            );
        }

        // Check if it's a weekend
        if (easternTime.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return new MarketStatus(
                State: MarketState.Closed,
                Reason: "Weekend",
                CurrentSessionStart: null,
                CurrentSessionEnd: null,
                NextSessionStart: GetNextTradingDayOpen(date),
                IsHalfDay: false,
                EasternTime: easternTime
            );
        }

        // Check if it's a holiday
        if (ContainsHoliday(date))
        {
            return new MarketStatus(
                State: MarketState.Closed,
                Reason: GetHolidayName(date),
                CurrentSessionStart: null,
                CurrentSessionEnd: null,
                NextSessionStart: GetNextTradingDayOpen(date),
                IsHalfDay: false,
                EasternTime: easternTime
            );
        }

        var isHalfDay = IsHalfDay(date);
        var closeTime = isHalfDay ? HalfDayClose : RegularMarketClose;

        // Determine session
        if (time < PreMarketOpen)
        {
            return new MarketStatus(
                State: MarketState.Closed,
                Reason: "Before pre-market",
                CurrentSessionStart: null,
                CurrentSessionEnd: null,
                NextSessionStart: CombineDateTime(date, PreMarketOpen, _easternTimeZone),
                IsHalfDay: isHalfDay,
                EasternTime: easternTime
            );
        }

        if (time >= PreMarketOpen && time < RegularMarketOpen)
        {
            return new MarketStatus(
                State: MarketState.PreMarket,
                Reason: "Pre-market session",
                CurrentSessionStart: CombineDateTime(date, PreMarketOpen, _easternTimeZone),
                CurrentSessionEnd: CombineDateTime(date, RegularMarketOpen, _easternTimeZone),
                NextSessionStart: CombineDateTime(date, RegularMarketOpen, _easternTimeZone),
                IsHalfDay: isHalfDay,
                EasternTime: easternTime
            );
        }

        if (time >= RegularMarketOpen && time < closeTime)
        {
            return new MarketStatus(
                State: MarketState.Open,
                Reason: "Regular trading session",
                CurrentSessionStart: CombineDateTime(date, RegularMarketOpen, _easternTimeZone),
                CurrentSessionEnd: CombineDateTime(date, closeTime, _easternTimeZone),
                NextSessionStart: null,
                IsHalfDay: isHalfDay,
                EasternTime: easternTime
            );
        }

        // After regular close
        var afterHoursClose = AfterHoursCloseOn(date);
        if (afterHoursClose is null)
        {
            return new MarketStatus(
                State: MarketState.Closed,
                Reason: "Half-day close",
                CurrentSessionStart: null,
                CurrentSessionEnd: null,
                NextSessionStart: GetNextTradingDayOpen(date),
                IsHalfDay: true,
                EasternTime: easternTime
            );
        }

        if (time < afterHoursClose)
        {
            return new MarketStatus(
                State: MarketState.AfterHours,
                Reason: "After-hours session",
                CurrentSessionStart: CombineDateTime(date, closeTime, _easternTimeZone),
                CurrentSessionEnd: CombineDateTime(date, afterHoursClose.Value, _easternTimeZone),
                NextSessionStart: GetNextTradingDayOpen(date),
                IsHalfDay: isHalfDay,
                EasternTime: easternTime
            );
        }

        // After the last day session
        return new MarketStatus(
            State: MarketState.Closed,
            Reason: "After market hours",
            CurrentSessionStart: null,
            CurrentSessionEnd: null,
            NextSessionStart: GetNextTradingDayOpen(date),
            IsHalfDay: isHalfDay,
            EasternTime: easternTime
        );
    }

    /// <summary>
    /// The overnight session that belongs to a trading day: 9:00 PM the evening before to 4:00 AM.
    /// Null when the day has none. The evening before a closure has no session, and Sunday evening
    /// belongs to Monday.
    /// </summary>
    public TradingSession? GetOvernightSession(DateOnly tradingDay) =>
        HasOvernightSession(tradingDay)
            ? new(
                Exchange: "US",
                Market: "US",
                SessionType: "overnight",
                OpenTime: CombineDateTime(tradingDay.AddDays(-1), OvernightOpen, _easternTimeZone),
                CloseTime: CombineDateTime(tradingDay, PreMarketOpen, _easternTimeZone))
            : null;

    private bool HasOvernightSession(DateOnly tradingDay) =>
        tradingDay >= UsEquityTradeDate.FirstOvernightDate && IsTradingDay(tradingDay);

    /// <summary>The trading day whose overnight session contains an Eastern time, or null.</summary>
    private DateOnly? OvernightTradingDay(DateOnly date, TimeOnly time)
    {
        var tradingDay = time >= OvernightOpen ? date.AddDays(1) : date;
        return (time >= OvernightOpen || time < PreMarketOpen) && HasOvernightSession(tradingDay) ? tradingDay : null;
    }

    /// <summary>When after-hours trading ends on a trading day, or null when it has none.</summary>
    private TimeOnly? AfterHoursCloseOn(DateOnly tradingDay) =>
        !IsHalfDay(tradingDay) ? AfterHoursClose
        : tradingDay >= UsEquityTradeDate.FirstOvernightDate ? HalfDayAfterHoursClose
        : null;

    /// <summary>
    /// Checks if a specific date is a trading day.
    /// </summary>
    public bool IsTradingDay(DateOnly date)
    {
        var dayOfWeek = date.DayOfWeek;
        if (dayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return false;

        return !ContainsHoliday(date);
    }

    /// <summary>
    /// Checks if a specific date is a half trading day.
    /// </summary>
    public bool IsHalfDay(DateOnly date)
    {
        lock (_halfDaysLock)
        {
            EnsureHalfDayCoverage(date.Year);
            return _halfDays.Contains(date);
        }
    }

    /// <summary>
    /// Checks if today is a trading day.
    /// </summary>
    public bool IsTodayTradingDay()
    {
        var easternNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _easternTimeZone);
        return IsTradingDay(DateOnly.FromDateTime(easternNow.DateTime));
    }

    /// <summary>
    /// Gets the next trading day from a given date.
    /// </summary>
    public DateOnly GetNextTradingDay(DateOnly fromDate)
    {
        var nextDate = fromDate.AddDays(1);
        while (!IsTradingDay(nextDate))
        {
            nextDate = nextDate.AddDays(1);
        }
        return nextDate;
    }

    /// <summary>
    /// Gets the previous trading day from a given date.
    /// </summary>
    public DateOnly GetPreviousTradingDay(DateOnly fromDate)
    {
        var prevDate = fromDate.AddDays(-1);
        while (!IsTradingDay(prevDate))
        {
            prevDate = prevDate.AddDays(-1);
        }
        return prevDate;
    }

    /// <summary>
    /// Gets a list of trading days within a date range.
    /// </summary>
    public IReadOnlyList<DateOnly> GetTradingDays(DateOnly startDate, DateOnly endDate)
    {
        var tradingDays = new List<DateOnly>();
        var current = startDate;
        while (current <= endDate)
        {
            if (IsTradingDay(current))
                tradingDays.Add(current);
            current = current.AddDays(1);
        }
        return tradingDays;
    }

    /// <summary>
    /// Gets the count of trading days within a date range.
    /// </summary>
    public int GetTradingDayCount(DateOnly startDate, DateOnly endDate)
    {
        return GetTradingDays(startDate, endDate).Count;
    }

    /// <summary>
    /// Gets the time until market open (regular session).
    /// Returns null if market is currently open.
    /// </summary>
    public TimeSpan? GetTimeUntilOpen()
    {
        var status = GetCurrentStatus();
        if (status.State == MarketState.Open)
            return null;

        if (status.NextSessionStart.HasValue)
            return status.NextSessionStart.Value - DateTimeOffset.UtcNow;

        return null;
    }

    /// <summary>
    /// Gets the time until market close.
    /// Returns null if market is currently closed.
    /// </summary>
    public TimeSpan? GetTimeUntilClose()
    {
        var status = GetCurrentStatus();
        if (status.IsAnySessionActive)
        {
            if (status.CurrentSessionEnd.HasValue)
                return status.CurrentSessionEnd.Value - DateTimeOffset.UtcNow;
        }

        return null;
    }

    /// <summary>
    /// Gets all holidays for a given year.
    /// </summary>
    public IReadOnlyList<MarketHoliday> GetHolidays(int year)
    {
        // The lazy add and the enumeration below must share one lock so a concurrent
        // reader never observes a partially mutated set.
        lock (_holidaysLock)
        {
            EnsureHolidayCoverage(year);

            return _holidays
                .Where(d => d.Year == year)
                .Select(d => new MarketHoliday(d, GetHolidayName(d)))
                .OrderBy(h => h.Date)
                .ToList();
        }
    }

    /// <summary>
    /// Gets all half-days for a given year.
    /// </summary>
    public IReadOnlyList<DateOnly> GetHalfDays(int year)
    {
        lock (_halfDaysLock)
        {
            EnsureHalfDayCoverage(year);
            return _halfDays.Where(d => d.Year == year).OrderBy(d => d).ToList();
        }
    }

    bool IOperationalTradingCalendar.IsTradingDay(DateOnly date, string market) => IsTradingDay(date);

    IReadOnlyList<TradingSession> IOperationalTradingCalendar.GetTradingSessions(DateOnly date, string market)
    {
        if (!IsTradingDay(date))
            return [];

        var regularClose = IsHalfDay(date) ? HalfDayClose : RegularMarketClose;
        var sessions = new List<TradingSession>
        {
            new(
                Exchange: "NYSE",
                Market: market,
                SessionType: "pre-market",
                OpenTime: CombineDateTime(date, PreMarketOpen, _easternTimeZone),
                CloseTime: CombineDateTime(date, RegularMarketOpen, _easternTimeZone)),
            new(
                Exchange: "NYSE",
                Market: market,
                SessionType: "regular",
                OpenTime: CombineDateTime(date, RegularMarketOpen, _easternTimeZone),
                CloseTime: CombineDateTime(date, regularClose, _easternTimeZone))
        };

        if (AfterHoursCloseOn(date) is { } afterHoursClose)
        {
            sessions.Add(new(
                Exchange: "NYSE",
                Market: market,
                SessionType: "after-hours",
                OpenTime: CombineDateTime(date, regularClose, _easternTimeZone),
                CloseTime: CombineDateTime(date, afterHoursClose, _easternTimeZone)));
        }

        return sessions;
    }

    DateOnly IOperationalTradingCalendar.GetNextTradingDay(DateOnly after, string market) => GetNextTradingDay(after);

    IReadOnlyList<DateOnly> IOperationalTradingCalendar.GetHolidays(int year, string market)
        => GetHolidays(year).Select(holiday => holiday.Date).ToList();

    private bool ContainsHoliday(DateOnly date)
    {
        lock (_holidaysLock)
        {
            EnsureHolidayCoverage(date.Year);
            return _holidays.Contains(date);
        }
    }

    private void EnsureHolidayCoverage(int calendarYear)
    {
        AddHolidaySourceYear(calendarYear);
    }

    private void AddHolidaySourceYear(int holidayYear)
    {
        if (!_generatedHolidayYears.Add(holidayYear))
        {
            return;
        }

        _holidays.UnionWith(GenerateHolidays(holidayYear, holidayYear));
    }

    private void EnsureHalfDayCoverage(int year)
    {
        if (!_generatedHalfDayYears.Add(year))
        {
            return;
        }

        _halfDays.UnionWith(GenerateHalfDays(year, year));
    }

    private DateTimeOffset GetNextTradingDayOpen(DateOnly currentDate)
    {
        var nextTradingDay = GetNextTradingDay(currentDate);
        if (GetOvernightSession(nextTradingDay) is { } overnight)
            return overnight.OpenTime;
        return CombineDateTime(nextTradingDay, PreMarketOpen, _easternTimeZone);
    }

    private static DateTimeOffset CombineDateTime(DateOnly date, TimeOnly time, TimeZoneInfo tz)
    {
        var dt = date.ToDateTime(time);
        return new DateTimeOffset(dt, tz.GetUtcOffset(dt));
    }

    private static string GetEasternTimeZoneId()
    {
        // Handle cross-platform timezone ID differences
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York").Id;
        }
        catch
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time").Id;
        }
    }

    /// <summary>
    /// Generates US market holidays for a range of years.
    /// NYSE/NASDAQ observe the same holidays.
    /// </summary>
    private static HashSet<DateOnly> GenerateHolidays(int startYear, int endYear)
    {
        var holidays = new HashSet<DateOnly>();

        for (var year = startYear; year <= endYear; year++)
        {
            // New Year's Day (Jan 1). Unlike other fixed-date NYSE holidays,
            // a Saturday New Year's Day does not create a Friday observance.
            var newYearsDay = new DateOnly(year, 1, 1);
            if (newYearsDay.DayOfWeek != DayOfWeek.Saturday)
            {
                holidays.Add(GetObservedHoliday(newYearsDay));
            }

            // Martin Luther King Jr. Day (3rd Monday of January)
            if (year >= FirstMartinLutherKingYear)
                holidays.Add(GetNthWeekdayOfMonth(year, 1, DayOfWeek.Monday, 3));

            holidays.UnionWith(UnscheduledClosures.Keys.Where(date => date.Year == year));

            // Presidents' Day (3rd Monday of February)
            holidays.Add(GetNthWeekdayOfMonth(year, 2, DayOfWeek.Monday, 3));

            // Good Friday (Friday before Easter Sunday)
            holidays.Add(GetGoodFriday(year));

            // Memorial Day (Last Monday of May)
            holidays.Add(GetLastWeekdayOfMonth(year, 5, DayOfWeek.Monday));

            // Juneteenth (June 19, observed) - NYSE began observing in 2022
            if (year >= 2022)
            {
                holidays.Add(GetObservedHoliday(new DateOnly(year, 6, 19)));
            }

            // Independence Day (July 4, observed)
            holidays.Add(GetObservedHoliday(new DateOnly(year, 7, 4)));

            // Labor Day (1st Monday of September)
            holidays.Add(GetNthWeekdayOfMonth(year, 9, DayOfWeek.Monday, 1));

            // Thanksgiving Day (4th Thursday of November)
            holidays.Add(GetNthWeekdayOfMonth(year, 11, DayOfWeek.Thursday, 4));

            // Christmas Day (Dec 25, observed)
            holidays.Add(GetObservedHoliday(new DateOnly(year, 12, 25)));
        }

        return holidays;
    }

    /// <summary>
    /// Generates half trading days for a range of years.
    /// Markets close at 1:00 PM ET on these days.
    /// </summary>
    private static HashSet<DateOnly> GenerateHalfDays(int startYear, int endYear)
    {
        var halfDays = new HashSet<DateOnly>();
        var holidays = GenerateHolidays(startYear, endYear);

        for (var year = startYear; year <= endYear; year++)
        {
            // Day after Thanksgiving (Black Friday) - early close at 1 PM
            var thanksgiving = GetNthWeekdayOfMonth(year, 11, DayOfWeek.Thursday, 4);
            AddHalfDayIfOpen(thanksgiving.AddDays(1));

            // Christmas Eve (Dec 24) - if it falls on an open weekday
            var christmasEve = new DateOnly(year, 12, 24);
            AddHalfDayIfOpen(christmasEve);

            // July 3rd - if July 4th falls on a weekday (excluding Monday). Before 2013 a Thursday
            // July 4th was followed by an early close on the Friday instead.
            var july4 = new DateOnly(year, 7, 4);
            if (july4.DayOfWeek == DayOfWeek.Thursday && year < FirstJulyThirdBeforeThursdayYear)
            {
                AddHalfDayIfOpen(new DateOnly(year, 7, 5));
            }
            else if (july4.DayOfWeek is DayOfWeek.Tuesday or DayOfWeek.Wednesday or DayOfWeek.Thursday or DayOfWeek.Friday)
            {
                AddHalfDayIfOpen(new DateOnly(year, 7, 3));
            }

            halfDays.UnionWith(UnscheduledHalfDays.Where(date => date.Year == year));
        }

        return halfDays;

        void AddHalfDayIfOpen(DateOnly date)
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
                && !holidays.Contains(date))
            {
                halfDays.Add(date);
            }
        }
    }

    /// <summary>
    /// Gets the observed holiday date (moves weekend holidays to Friday/Monday).
    /// </summary>
    private static DateOnly GetObservedHoliday(DateOnly actualDate)
    {
        return actualDate.DayOfWeek switch
        {
            DayOfWeek.Saturday => actualDate.AddDays(-1), // Friday
            DayOfWeek.Sunday => actualDate.AddDays(1),    // Monday
            _ => actualDate
        };
    }

    /// <summary>
    /// Gets the Nth weekday of a month (e.g., 3rd Monday of January).
    /// </summary>
    private static DateOnly GetNthWeekdayOfMonth(int year, int month, DayOfWeek dayOfWeek, int n)
    {
        var firstOfMonth = new DateOnly(year, month, 1);
        var firstDayOfWeek = firstOfMonth;

        while (firstDayOfWeek.DayOfWeek != dayOfWeek)
        {
            firstDayOfWeek = firstDayOfWeek.AddDays(1);
        }

        return firstDayOfWeek.AddDays(7 * (n - 1));
    }

    /// <summary>
    /// Gets the last weekday of a month (e.g., last Monday of May).
    /// </summary>
    private static DateOnly GetLastWeekdayOfMonth(int year, int month, DayOfWeek dayOfWeek)
    {
        var lastOfMonth = new DateOnly(year, month, DateTime.DaysInMonth(year, month));

        while (lastOfMonth.DayOfWeek != dayOfWeek)
        {
            lastOfMonth = lastOfMonth.AddDays(-1);
        }

        return lastOfMonth;
    }

    /// <summary>
    /// Calculates Good Friday (Friday before Easter Sunday).
    /// Uses the Anonymous Gregorian algorithm for Easter calculation.
    /// </summary>
    private static DateOnly GetGoodFriday(int year)
    {
        var easter = CalculateEaster(year);
        return easter.AddDays(-2);
    }

    /// <summary>
    /// Calculates Easter Sunday using the Anonymous Gregorian algorithm.
    /// </summary>
    private static DateOnly CalculateEaster(int year)
    {
        var a = year % 19;
        var b = year / 100;
        var c = year % 100;
        var d = b / 4;
        var e = b % 4;
        var f = (b + 8) / 25;
        var g = (b - f + 1) / 3;
        var h = (19 * a + b - d - g + 15) % 30;
        var i = c / 4;
        var k = c % 4;
        var l = (32 + 2 * e + 2 * i - h - k) % 7;
        var m = (a + 11 * h + 22 * l) / 451;
        var month = (h + l - 7 * m + 114) / 31;
        var day = ((h + l - 7 * m + 114) % 31) + 1;

        return new DateOnly(year, month, day);
    }

    private static string GetHolidayName(DateOnly date)
    {
        var month = date.Month;
        var day = date.Day;

        if (UnscheduledClosures.TryGetValue(date, out var closure))
            return closure;

        // Check specific dates first
        if (month == 1 && day <= 2)
            return "New Year's Day";
        if (month == 6 && day >= 18 && day <= 20)
            return "Juneteenth";
        if (month == 7 && day >= 3 && day <= 5)
            return "Independence Day";
        if (month == 12 && day >= 24 && day <= 26)
            return "Christmas Day";

        // Check by month and weekday patterns
        if (month == 1 && date.DayOfWeek == DayOfWeek.Monday)
            return "Martin Luther King Jr. Day";
        if (month == 2 && date.DayOfWeek == DayOfWeek.Monday)
            return "Presidents' Day";

        // Good Friday - calculate precisely for the year
        if ((month == 3 || month == 4) && date.DayOfWeek == DayOfWeek.Friday)
        {
            var goodFriday = GetGoodFriday(date.Year);
            if (date == goodFriday)
                return "Good Friday";
        }

        if (month == 5 && date.DayOfWeek == DayOfWeek.Monday)
            return "Memorial Day";
        if (month == 9 && date.DayOfWeek == DayOfWeek.Monday)
            return "Labor Day";
        if (month == 11 && date.DayOfWeek == DayOfWeek.Thursday)
            return "Thanksgiving Day";

        return "Market Holiday";
    }
}

/// <summary>
/// Current market status information.
/// </summary>
public readonly record struct MarketStatus(
    MarketState State,
    string Reason,
    DateTimeOffset? CurrentSessionStart,
    DateTimeOffset? CurrentSessionEnd,
    DateTimeOffset? NextSessionStart,
    bool IsHalfDay,
    DateTimeOffset EasternTime
)
{
    /// <summary>
    /// Returns true if regular trading is currently active.
    /// </summary>
    public bool IsRegularTradingHours => State == MarketState.Open;

    /// <summary>
    /// Returns true if any trading session is active (overnight, pre-market, regular, or after-hours).
    /// </summary>
    public bool IsAnySessionActive => IsDaySessionActive || State == MarketState.Overnight;

    /// <summary>
    /// Returns true if a day session is active (pre-market, regular, or after-hours). Use this to
    /// decide whether market data should be arriving: most feeds are silent overnight.
    /// </summary>
    public bool IsDaySessionActive => State is MarketState.PreMarket or MarketState.Open or MarketState.AfterHours;

    /// <summary>
    /// Returns the time remaining in the current session, or null if no session is active.
    /// </summary>
    public TimeSpan? TimeRemainingInSession =>
        CurrentSessionEnd.HasValue ? CurrentSessionEnd.Value - DateTimeOffset.UtcNow : null;

    public override string ToString()
    {
        var halfDayIndicator = IsHalfDay ? " (half-day)" : "";
        return $"{State}: {Reason}{halfDayIndicator}";
    }
}

/// <summary>
/// Market trading state.
/// </summary>
public enum MarketState : byte
{
    /// <summary>Market is closed.</summary>
    Closed,

    /// <summary>Pre-market session (4:00 AM - 9:30 AM ET).</summary>
    PreMarket,

    /// <summary>Regular trading session (9:30 AM - 4:00 PM ET).</summary>
    Open,

    /// <summary>After-hours session (4:00 PM - 8:00 PM ET, or 1:00 PM - 5:00 PM ET after an early close).</summary>
    AfterHours,

    /// <summary>Overnight session (9:00 PM the evening before - 4:00 AM ET).</summary>
    Overnight
}

/// <summary>
/// Market holiday information.
/// </summary>
public readonly record struct MarketHoliday(DateOnly Date, string Name);
