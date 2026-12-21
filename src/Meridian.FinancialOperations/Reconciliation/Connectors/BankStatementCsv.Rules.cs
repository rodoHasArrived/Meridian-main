using System.Globalization;
using Meridian.Contracts.FundStructure;
using Field = Meridian.FinancialOperations.Reconciliation.StatementCanonicalField;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

internal static partial class BankStatementCsv
{
    private static readonly HashSet<Field> Supported =
    [
        Field.Account, Field.TradeDate, Field.SettlementDate, Field.CashAmount, Field.Debit, Field.Credit,
        Field.Currency, Field.ActivityType, Field.Description, Field.ExternalReference, Field.ExternalTransactionId,
        Field.Counterparty, Field.RunningBalance, Field.LineSequence, Field.StatementDate, Field.StatementRevision
    ];

    internal static void Validate(StatementMappingProfileDocument profile, List<string> errors)
    {
        var csv = profile.Csv!;
        var options = csv.Bank!;
        if (profile.Format != StatementMappingProfileDocument.CsvFormat || !csv.HasHeader ||
            csv.Delimiter == csv.Quote || csv.Delimiter is "\r" or "\n" or "\0" || csv.Quote is "\r" or "\n" or "\0")
            errors.Add("Bank mappings require a CSV header and distinct delimiter and quote characters.");
        if (options.Version <= 0 || options.Encoding is not ("utf-8" or "utf-16le" or "utf-16be" or "iso-8859-1") ||
            options.SignConvention is not ("CreditPositive" or "DebitPositive"))
            errors.Add("Set a positive mapping version, supported encoding and explicit sign convention.");
        if (profile.DateFormats is not { Count: > 0 and <= 12 } ||
            profile.DateFormats.Any(f => string.IsNullOrWhiteSpace(f) || f.Length > 64 ||
                !f.Contains("yyyy", StringComparison.Ordinal) || !f.Contains('M') || !f.Contains('d')))
            errors.Add("Set explicit calendar formats including day, month and four-digit year.");

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = new HashSet<Field>();
        foreach (var item in profile.Fields)
        {
            if (!Enum.TryParse<Field>(item.CanonicalField, true, out var field) || !Supported.Contains(field) ||
                !string.Equals(field.ToString(), item.CanonicalField, StringComparison.OrdinalIgnoreCase))
                errors.Add("Bank mappings require supported bank fields.");
            else
                fields.Add(field);
            foreach (var column in (item.Aliases ?? []).Prepend(item.SourceColumn))
                if (string.IsNullOrWhiteSpace(column) || column.Any(char.IsControl) || !columns.Add(column.Trim()))
                    errors.Add("Bank source columns and their aliases must be nonblank and unambiguous.");
        }
        if (!fields.Contains(Field.TradeDate) || !fields.Contains(Field.Currency))
            errors.Add("Bank mappings require a booking date (TradeDate) and Currency.");
        if (fields.Contains(Field.CashAmount) ? fields.Contains(Field.Debit) || fields.Contains(Field.Credit)
            : !fields.Contains(Field.Debit) || !fields.Contains(Field.Credit) || options.SignConvention != "CreditPositive")
            errors.Add("Map CashAmount or a Debit and Credit pair. Split columns use positive magnitudes.");
    }

    // Explicit grouping avoids interpreting a decimal comma as a thousands separator.
    // PostgreSQL stores numeric(24,6). Reject unavailable precision before it can be rounded.
    private static bool TryMoney(string value, CultureInfo culture, out decimal result)
    {
        result = 0;
        var number = culture.NumberFormat;
        var raw = value.StartsWith('-') || value.StartsWith('+') ? value[1..] : value;
        var parts = raw.Split(number.NumberDecimalSeparator, StringSplitOptions.None);
        if (parts.Length > 2 || parts.Length == 2 && (parts[1].Length is < 1 or > 6 || !parts[1].All(char.IsAsciiDigit)))
            return false;
        var groups = parts[0].Split(number.NumberGroupSeparator, StringSplitOptions.None);
        if (groups.Any(g => g.Length == 0 || !g.All(char.IsAsciiDigit)) ||
            groups.Length > 1 && (groups[0].Length > 3 || groups.Skip(1).Any(g => g.Length != 3)))
            return false;
        return decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint |
            NumberStyles.AllowThousands, culture, out result) && BankStatementLineDto.CanRetainAmount(result);
    }

    private static bool TryDate(string text, CultureInfo culture, IReadOnlyList<string> formats, out DateOnly result)
    {
        result = default;
        var matched = false;
        foreach (var format in formats)
        {
            try
            {
                if (!DateOnly.TryParseExact(text, format, culture, DateTimeStyles.None, out var date))
                    continue;
                if (matched && result != date)
                    return false;
                result = date;
                matched = true;
            }
            catch (FormatException) { return false; }
        }
        return matched && result != default;
    }

    private static bool TryIndex(string text, int fallback, out int result)
    {
        result = fallback;
        return text.Length == 0 || int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result > 0;
    }
}
