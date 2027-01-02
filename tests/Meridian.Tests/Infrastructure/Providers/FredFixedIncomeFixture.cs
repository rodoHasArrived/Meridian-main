using System.Text.Json;

namespace Meridian.Tests.Infrastructure.Providers;

internal static class FredFixedIncomeFixture
{
    internal static TimeProvider OnDay(string day) => new FixedClock(DateTimeOffset.ParseExact(
        day + "T12:00:00Z", "yyyy-MM-ddTHH:mm:ssK", System.Globalization.CultureInfo.InvariantCulture));

    private sealed class FixedClock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    internal static string Metadata(string day, string id = "SOFR", string units = "Percent", string frequency = "Daily") =>
        JsonSerializer.Serialize(new
        {
            realtime_start = day,
            realtime_end = day,
            seriess = new[] { new { id, units, realtime_start = day, realtime_end = day,
                frequency, seasonal_adjustment = "Not Seasonally Adjusted" } }
        });

    internal static object Row(string date, string value, string start, string end = "9999-12-31") =>
        new { date, value, realtime_start = start, realtime_end = end };

    internal static string Page(string day, string from, string through, params object[] observations) =>
        JsonSerializer.Serialize(new
        {
            realtime_start = day,
            realtime_end = day,
            observation_start = from,
            observation_end = through,
            units = "lin",
            output_type = 1,
            order_by = "observation_date",
            sort_order = "asc",
            count = observations.Length,
            offset = 0,
            limit = 100000,
            observations
        });
}
