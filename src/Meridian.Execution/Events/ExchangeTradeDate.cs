using Meridian.Contracts.Services;

namespace Meridian.Execution.Events;

/// <summary>
/// The US-equity trade date a fill belongs to. The UTC calendar day is wrong for a US venue: an
/// after-hours fill at 19:30 Eastern is already the next day in UTC.
/// </summary>
/// <remarks>
/// The extended session closes at 20:00 Eastern. A fill before that belongs to the same Eastern
/// date; a fill at or after it, or on a day the exchange is closed, belongs to the next trading
/// day. Without a calendar only weekends are known to be closed. This covers the US cash equities
/// that automatic fill accounting supports; a venue on another calendar needs its own rule.
/// </remarks>
public static class ExchangeTradeDate
{
    private const string Market = "US";
    private static readonly TimeSpan SessionCutoff = new(20, 0, 0);
    private static readonly TimeZoneInfo ExchangeZone = ResolveExchangeZone();

    public static DateOnly For(DateTimeOffset occurredAt, IOperationalTradingCalendar? calendar = null)
    {
        var local = TimeZoneInfo.ConvertTime(occurredAt, ExchangeZone);
        var date = DateOnly.FromDateTime(local.DateTime);
        return local.TimeOfDay < SessionCutoff && IsTradingDay(date, calendar)
            ? date
            : NextTradingDay(date, calendar);
    }

    /// <summary>The Eastern calendar date of an instant, without moving to the next session.</summary>
    public static DateOnly CalendarDate(DateTimeOffset instant)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, ExchangeZone).DateTime);

    /// <summary>The last instant whose fills belong to the Eastern date.</summary>
    public static DateTimeOffset SessionEnd(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.FromTimeSpan(SessionCutoff)).AddTicks(-1);
        return new DateTimeOffset(local, ExchangeZone.GetUtcOffset(local)).ToUniversalTime();
    }

    private static bool IsTradingDay(DateOnly date, IOperationalTradingCalendar? calendar) =>
        calendar?.IsTradingDay(date, Market)
        ?? date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    private static DateOnly NextTradingDay(DateOnly after, IOperationalTradingCalendar? calendar)
    {
        if (calendar is not null)
            return calendar.GetNextTradingDay(after, Market);

        var next = after.AddDays(1);
        while (!IsTradingDay(next, calendar: null))
            next = next.AddDays(1);
        return next;
    }

    private static TimeZoneInfo ResolveExchangeZone()
    {
        // The IANA id is available on Linux and, through ICU, on current Windows builds; the
        // Windows registry id is the fallback for hosts without it.
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }
}
