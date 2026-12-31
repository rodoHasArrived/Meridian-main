using System.Globalization;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

/// <summary>Logical bounds and TWS arguments for historical acquisitions.</summary>
internal readonly record struct IBHistoricalWindow(
    DateTimeOffset Start, DateTimeOffset End, string EndDateTime, string Duration,
    string BarSize, string Measurement, bool RegularHours)
{
    // ADJUSTED_LAST is anchored at the gateway's present. Never page it with an
    // explicit end or change price basis to reach an older date.
    internal static IBHistoricalWindow Daily(DateOnly start, DateOnly end, DateOnly today,
        string measurement = IBWhatToShow.AdjustedLast, bool regularHours = true)
    {
        if (start > end)
            throw new ArgumentOutOfRangeException(nameof(start));
        if (end > today || start <= today.AddYears(-1))
            throw new NotSupportedException($"IBKR {measurement} supports the trailing year through {today:yyyy-MM-dd} in this adapter.");

        var days = today.DayNumber - start.DayNumber + 1;
        return new(start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            end.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), string.Empty,
            days <= 365 ? FormattableString.Invariant($"{days} D") : IBDurationStrings.Year1,
            IBBarSizes.Day1, measurement, regularHours);
    }

    internal static IEnumerable<IBHistoricalWindow> Intraday(
        DateTimeOffset start, DateTimeOffset end, string size, DateTimeOffset now)
    {
        if (start >= end)
            throw new ArgumentOutOfRangeException(nameof(start));
        if (end > now)
            throw new NotSupportedException("IBKR cannot acquire future observations.");

        // TWS historical step sizes. Use the next admissible envelope and
        // filter overfetch against the logical bounds, including fractional seconds.
        var seconds = size switch
        {
            IBBarSizes.Secs1 => 1800,
            IBBarSizes.Secs5 => 3600,
            IBBarSizes.Secs10 or IBBarSizes.Secs15 => 14400,
            IBBarSizes.Secs30 => 28800,
            IBBarSizes.Min1 => 86400,
            IBBarSizes.Mins2 => 172800,
            IBBarSizes.Mins3 or IBBarSizes.Mins5 or IBBarSizes.Mins10 or IBBarSizes.Mins15
                or IBBarSizes.Mins20 or IBBarSizes.Mins30 or IBBarSizes.Hour1 or IBBarSizes.Hours2
                or IBBarSizes.Hours3 or IBBarSizes.Hours4 or IBBarSizes.Hours8 => 604800,
            _ => throw new NotSupportedException($"Unsupported IBKR intraday size '{size}'.")
        };
        if (seconds < 86400 && start < now.AddMonths(-IBApiLimits.SmallBarMaxAgeMonths))
            throw new NotSupportedException("IBKR small bars are limited to six months.");

        var cursor = end.ToUniversalTime();
        while (cursor > start)
        {
            var wireEnd = DateTimeOffset.FromUnixTimeSeconds(cursor.ToUnixTimeSeconds());
            if (wireEnd < cursor)
                wireEnd = wireEnd.AddSeconds(1);
            var lower = wireEnd - start > TimeSpan.FromSeconds(seconds)
                ? wireEnd.AddSeconds(-seconds) : start.ToUniversalTime();
            var span = wireEnd - lower;
            var duration = seconds < 86400
                ? FormattableString.Invariant($"{seconds} S")
                : span <= TimeSpan.FromDays(1) ? IBDurationStrings.Day1
                : span <= TimeSpan.FromDays(2) ? "2 D" : IBDurationStrings.Week1;
            yield return new(lower, cursor, wireEnd.ToString("yyyyMMdd-HH:mm:ss", CultureInfo.InvariantCulture),
                duration, size, IBWhatToShow.Trades, false);
            cursor = lower;
        }
    }
}
