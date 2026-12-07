using Meridian.Infrastructure.Utilities;

namespace Meridian.Infrastructure.Adapters.Tiingo;

/// <summary>
/// Parses the session date of a Tiingo end-of-day record. Tiingo stamps each exchange session
/// at midnight UTC (for example <c>2024-01-03T00:00:00.000Z</c>), so the calendar date written in
/// the string is the session date; it is never shifted through a time zone.
/// </summary>
internal static class TiingoSessionDate
{
    public static bool TryParse(string? value, out DateOnly sessionDate)
    {
        sessionDate = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length < 10)
            return false;

        // Anything after the date must be a time component, not trailing digits or text.
        if (value.Length > 10 && value[10] != 'T')
            return false;

        if (value.Length > 10 && !ProviderDateParsing.TryParseProviderTimestamp(value, out _))
            return false;

        return ProviderDateParsing.TryParseProviderDate(value[..10], "yyyy-MM-dd", out sessionDate);
    }
}
