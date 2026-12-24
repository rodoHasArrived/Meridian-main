using Meridian.Contracts.Services;

namespace Meridian.Platform.Scheduling;

/// <summary>What Meridian's calendar and the reference disagree about.</summary>
public enum ExchangeHoursDifferenceKind
{
    /// <summary>The reference is closed; Meridian expects a session.</summary>
    ClosureMissing,

    /// <summary>Meridian is closed; the reference has a session.</summary>
    ClosureExtra,

    /// <summary>The reference closes early; Meridian expects a full session.</summary>
    EarlyCloseMissing,

    /// <summary>Meridian closes early; the reference has a full session.</summary>
    EarlyCloseExtra,

    /// <summary>The regular session opens or closes at a different time.</summary>
    RegularHours,

    /// <summary>
    /// Trading outside the regular session differs. This does not change which days trade, so it
    /// does not make the calendars disagree.
    /// </summary>
    ExtendedHours,

    /// <summary>The reference is known to be wrong on this date, so it does not count either.</summary>
    ReferenceError
}

/// <summary>The outcome of comparing the dates the reference covers.</summary>
public enum ExchangeHoursCheckStatus
{
    /// <summary>Every compared date has the same trading day, early close and regular session.</summary>
    Agrees,

    /// <summary>At least one trading day, early close or regular session differs.</summary>
    Differs,

    /// <summary>The reference covers none of the requested dates, so nothing was checked.</summary>
    NotCovered
}

/// <summary>One difference, over the first to last trading day that shows it.</summary>
public sealed record ExchangeHoursDifference(
    ExchangeHoursDifferenceKind Kind, DateOnly From, DateOnly Through, int Days, string Detail);

/// <summary>Meridian's US equity calendar compared with <see cref="LeanUsEquityHours"/>.</summary>
/// <param name="Status">Whether dates and regular hours agree; extended-hours and reference-error rows do not count.</param>
/// <param name="ReferenceVersion">Upstream commit or file digest that was compared.</param>
/// <param name="RequestedFrom">First date the caller asked about.</param>
/// <param name="RequestedThrough">Last date the caller asked about.</param>
/// <param name="ComparedFrom">First compared date, or null when nothing was compared.</param>
/// <param name="ComparedThrough">Last compared date, or null when nothing was compared.</param>
/// <param name="EarlyClosesComparedFrom">First date whose early close was compared, or null.</param>
/// <param name="TradingDays">Meridian trading days inside the compared range.</param>
/// <param name="Differences">Date differences in date order, then session-hours differences.</param>
public sealed record ExchangeHoursCheckReport(
    ExchangeHoursCheckStatus Status,
    string ReferenceVersion,
    DateOnly RequestedFrom,
    DateOnly RequestedThrough,
    DateOnly? ComparedFrom,
    DateOnly? ComparedThrough,
    DateOnly? EarlyClosesComparedFrom,
    int TradingDays,
    IReadOnlyList<ExchangeHoursDifference> Differences);

/// <summary>
/// Compares <see cref="TradingCalendar"/> with LEAN's published US equity hours. The result is
/// evidence for a person to act on: it never changes the calendar.
/// </summary>
public static class ExchangeHoursCheck
{
    /// <summary>
    /// Dates on which LEAN is wrong and Meridian was confirmed against another record. An entry covers
    /// only the difference it names; when LEAN corrects the date it stops being reported.
    /// </summary>
    private static readonly Dictionary<(DateOnly Date, ExchangeHoursDifferenceKind Kind), string> ReferenceErrors = new()
    {
        [(new(1999, 12, 31), ExchangeHoursDifferenceKind.EarlyCloseExtra)] =
            "LEAN lists a full session, but the exchange closed at 13:00 ET (CBOE Regulatory Circular RG99-233, December 21, 1999)."
    };

    public static ExchangeHoursCheckReport Compare(
        TradingCalendar calendar, LeanUsEquityHours reference, DateOnly from, DateOnly through)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(reference);
        if (through < from)
            throw new ArgumentException("The last date must not precede the first.", nameof(through));

        var start = from > reference.From ? from : reference.From;
        var end = through < reference.Through ? through : reference.Through;
        if (end < start)
        {
            return new(ExchangeHoursCheckStatus.NotCovered, reference.Version, from, through, null, null, null, 0, []);
        }

        var dates = new List<ExchangeHoursDifference>();
        var hours = new Dictionary<(ExchangeHoursDifferenceKind Kind, string Detail), ExchangeHoursDifference>();
        var tradingDays = 0;
        for (var date = start; date <= end; date = date.AddDays(1))
        {
            var isTradingDay = calendar.IsTradingDay(date);
            if (isTradingDay)
                tradingDays++;

            if (isTradingDay == reference.IsClosed(date))
            {
                dates.Add(isTradingDay
                    ? new(ExchangeHoursDifferenceKind.ClosureMissing, date, date, 1, "LEAN is closed; Meridian expects a session.")
                    : new(ExchangeHoursDifferenceKind.ClosureExtra, date, date, 1, "Meridian is closed; LEAN has a session."));
                continue;
            }

            if (!isTradingDay)
                continue;

            var isHalfDay = calendar.IsHalfDay(date);
            if (isHalfDay != reference.IsEarlyClose(date))
            {
                if (date >= reference.EarlyClosesFrom)
                {
                    dates.Add(isHalfDay
                        ? new(ExchangeHoursDifferenceKind.EarlyCloseExtra, date, date, 1, "Meridian closes early; LEAN has a full session.")
                        : new(ExchangeHoursDifferenceKind.EarlyCloseMissing, date, date, 1, "LEAN closes early; Meridian expects a full session."));
                }

                continue;
            }

            CompareHours(calendar, reference, date, isHalfDay, hours);
        }

        var differences = dates
            .Select(static item => ReferenceErrors.TryGetValue((item.From, item.Kind), out var reason)
                ? item with { Kind = ExchangeHoursDifferenceKind.ReferenceError, Detail = reason }
                : item)
            .Concat(hours.Values.OrderBy(static item => item.From)).ToArray();
        return new(
            differences.Any(static item => item.Kind is not (ExchangeHoursDifferenceKind.ExtendedHours or ExchangeHoursDifferenceKind.ReferenceError))
                ? ExchangeHoursCheckStatus.Differs
                : ExchangeHoursCheckStatus.Agrees,
            reference.Version, from, through, start, end,
            end < reference.EarlyClosesFrom ? null : start > reference.EarlyClosesFrom ? start : reference.EarlyClosesFrom,
            tradingDays, differences);
    }

    // Hours repeat for years, so each distinct difference is one row over the days that show it.
    private static void CompareHours(
        TradingCalendar calendar, LeanUsEquityHours reference, DateOnly date, bool isHalfDay,
        Dictionary<(ExchangeHoursDifferenceKind Kind, string Detail), ExchangeHoursDifference> found)
    {
        var midnight = date.ToDateTime(TimeOnly.MinValue);
        var sessions = ((IOperationalTradingCalendar)calendar).GetTradingSessions(date).ToList();
        if (calendar.GetOvernightSession(date) is { } overnight)
            sessions.Add(overnight);
        var own = sessions.ToDictionary(
            static session => session.SessionType,
            session => $"{Clock(session.OpenTime.DateTime - midnight)}-{Clock(session.CloseTime.DateTime - midnight)}");
        var published = reference.SegmentsOn(date).ToDictionary(
            static segment => segment.SessionType, static segment => $"{Clock(segment.Start)}-{Clock(segment.End)}");

        foreach (var session in own.Keys.Union(published.Keys))
        {
            var ownHours = own.GetValueOrDefault(session, "none");
            var publishedHours = published.GetValueOrDefault(session, "none");
            if (ownHours == publishedHours)
                continue;

            var kind = session == "regular" ? ExchangeHoursDifferenceKind.RegularHours : ExchangeHoursDifferenceKind.ExtendedHours;
            var detail = $"{session} on {(isHalfDay ? "early-close" : "full")} days: LEAN {publishedHours} ET, Meridian {ownHours}{(ownHours == "none" ? string.Empty : " ET")}.";
            found[(kind, detail)] = found.TryGetValue((kind, detail), out var earlier)
                ? earlier with { Through = date, Days = earlier.Days + 1 }
                : new(kind, date, date, 1, detail);
        }
    }

    private static string Clock(TimeSpan offset) => offset < TimeSpan.Zero
        ? $"{offset + TimeSpan.FromDays(1):hh\\:mm} (evening before)"
        : $"{(int)offset.TotalHours:00}:{offset.Minutes:00}";
}
