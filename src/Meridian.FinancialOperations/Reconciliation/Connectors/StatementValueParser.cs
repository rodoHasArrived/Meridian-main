using System.Globalization;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// Culture- and format-aware value parsing shared by the statement connectors. Profiles
/// supply date-format and culture hints; parsing falls back progressively so common
/// real-world statements (US/EU decimals, parenthesized negatives, timestamped dates)
/// import without operator intervention. Structured connectors require invariant ungrouped
/// decimals regardless of profile culture; localized parsing is reserved for configurable CSV.
/// </summary>
internal static class StatementValueParser
{
    private const NumberStyles DecimalStyles =
        NumberStyles.Number | NumberStyles.AllowCurrencySymbol | NumberStyles.AllowParentheses;

    private static readonly char[] DateTimeSeparators = [';', 'T', ' '];

    public static bool TryParseDecimal(
        string? value, StatementMappingProfileDocument profile, out decimal result, bool requireInvariantNumbers = false)
    {
        result = 0m;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (requireInvariantNumbers || profile.ProfileId == StatementBuiltInProfiles.ClassifiedCsvV1ProfileId
            || string.Equals(profile.ProfileId, StatementMappingProfileRegistry.CanonicalCsvV1ProfileId, StringComparison.OrdinalIgnoreCase))
        {
            return decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out result);
        }

        var culture = ResolveCulture(profile);
        if (TryParseGrouped(trimmed, culture, out result) || TryParseGrouped(trimmed, CultureInfo.InvariantCulture, out result))
        {
            return true;
        }

        result = 0m;
        return false;
    }

    /// <summary>
    /// Parses with <paramref name="culture"/> and refuses misplaced group separators. .NET ignores
    /// group sizes, so it reads the decimal comma in "1234,56" as a separator and returns 123456.
    /// </summary>
    private static bool TryParseGrouped(string value, CultureInfo culture, out decimal result)
        => decimal.TryParse(value, DecimalStyles, culture, out result) && HasValidGrouping(value, culture.NumberFormat);

    private static bool HasValidGrouping(string value, NumberFormatInfo format)
    {
        // A symbol such as "kr." can contain the separator character.
        var text = format.CurrencySymbol.Length == 0 ? value : value.Replace(format.CurrencySymbol, string.Empty, StringComparison.Ordinal);
        var decimals = new[] { format.NumberDecimalSeparator, format.CurrencyDecimalSeparator };
        var decimalIndex = decimals.Select(separator => text.IndexOf(separator, StringComparison.Ordinal)).Where(static index => index >= 0)
            .DefaultIfEmpty(text.Length).Min();
        var separators = new[] { format.NumberGroupSeparator, format.CurrencyGroupSeparator }
            .Where(separator => separator.Length > 0 && !decimals.Contains(separator, StringComparer.Ordinal))
            // .NET accepts any of these spaces for a culture that groups with one of them.
            .SelectMany(static separator => separator is " " or "\u00A0" or "\u202F" ? new[] { " ", "\u00A0", "\u202F" } : [separator])
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (separators.Any(separator => !string.IsNullOrWhiteSpace(separator)
            && text.IndexOf(separator, decimalIndex, StringComparison.Ordinal) >= 0))
        {
            return false;
        }

        // Surrounding spaces, signs and parentheses are not part of the grouping.
        var integer = text[..decimalIndex].Trim(' ', '\u00A0', '\u202F', '(', ')', '+', '-', '\u2212');
        var groups = integer.Split(separators, StringSplitOptions.None);
        var sizes = format.NumberGroupSizes;
        for (var fromRight = 0; fromRight < groups.Length && groups.Length > 1; fromRight++)
        {
            var size = sizes.Length == 0 ? 0 : sizes[Math.Min(fromRight, sizes.Length - 1)];
            var digits = groups[^(fromRight + 1)].Count(char.IsAsciiDigit);
            var isLeading = fromRight == groups.Length - 1;
            if (size == 0 ? !isLeading : isLeading ? digits < 1 || digits > size : digits != size)
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryParseDate(string? value, StatementMappingProfileDocument profile, out DateOnly result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        foreach (var format in profile.DateFormats ?? [])
        {
            if (DateOnly.TryParseExact(trimmed, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out result))
            {
                return true;
            }
        }

        var culture = ResolveCulture(profile);
        if (DateOnly.TryParse(trimmed, culture, DateTimeStyles.None, out result)
            || DateOnly.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out result))
        {
            return true;
        }

        // Timestamped exports (e.g. "2026-06-01T14:30:00Z" or "20260601;093000") reduce to
        // their date component rather than failing the row.
        var separatorIndex = trimmed.IndexOfAny(DateTimeSeparators);
        var datePortion = separatorIndex >= 0 ? trimmed[..separatorIndex] : trimmed;
        if (datePortion.Length != trimmed.Length)
        {
            foreach (var format in profile.DateFormats ?? [])
            {
                if (DateOnly.TryParseExact(datePortion, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out result))
                {
                    return true;
                }
            }
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
        {
            result = DateOnly.FromDateTime(timestamp.UtcDateTime);
            return true;
        }

        return false;
    }

    private static CultureInfo ResolveCulture(StatementMappingProfileDocument profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Culture))
        {
            return CultureInfo.InvariantCulture;
        }

        try
        {
            return CultureInfo.GetCultureInfo(profile.Culture);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }
}
