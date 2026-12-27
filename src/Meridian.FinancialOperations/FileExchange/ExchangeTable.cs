using System.Globalization;

namespace Meridian.FinancialOperations.FileExchange;

/// <summary>How an exchange file's bytes were read. Detected from the content, never the file name.</summary>
public enum ExchangeSourceFormat { DelimitedText, Workbook, Ofx }

/// <summary>A reader finding, attributed to a source row and column where one applies.</summary>
public sealed record ExchangeTableIssue(int? RowNumber, string? Column, string Code, string Message);

/// <summary>
/// One source data row as text cells. <see cref="MalformedMessage"/> is set when the row could not be
/// split into cells; <see cref="CellIssues"/> lists cells whose stored content cannot be trusted as a
/// value (a formula, an error, a binary floating-point artefact). Either rejects the row.
/// </summary>
public sealed record ExchangeTableRow(
    int RowNumber,
    IReadOnlyList<string> Values,
    string? MalformedMessage = null,
    IReadOnlyList<ExchangeTableIssue>? CellIssues = null);

/// <summary>
/// The tabular content of one exchange file: a header and data rows, each with its original row
/// number. <see cref="FileIssue"/> means nothing in the file could be interpreted. <see cref="Notes"/>
/// are non-blocking facts about how the file was read.
/// </summary>
public sealed record ExchangeTable(
    ExchangeSourceFormat Format,
    ExchangeTableIssue? FileIssue,
    int HeaderRowNumber,
    IReadOnlyList<string> Headers,
    IReadOnlyList<ExchangeTableRow> Rows,
    int? RowLimitExceededAtRow,
    IReadOnlyList<ExchangeTableIssue> Notes)
{
    public static ExchangeTable Failed(ExchangeSourceFormat format, ExchangeTableIssue issue)
        => new(format, issue, 0, [], [], null, []);
}

/// <summary>
/// The value conventions a profile declares. A workbook stores dates and numbers as typed values,
/// so they are rendered under the profile's own conventions before the profile interprets them.
/// </summary>
public sealed record ExchangeCellConventions(string DateFormat, bool CommaDecimal)
{
    public IReadOnlySet<string> WholeNumberColumns { get; init; } = new HashSet<string>();

    /// <summary>
    /// Columns that hold identifiers. A number cell there is refused when its number format shows something
    /// other than the stored digits: <c>000123</c> displayed from a stored 123 is a different identifier.
    /// </summary>
    public IReadOnlySet<string> IdentifierColumns { get; init; } = new HashSet<string>();

    public ExchangeCellConventions WithWholeNumberColumns(IReadOnlyDictionary<string, string> columns, params string[] fields)
        => this with
        {
            WholeNumberColumns = fields.Where(columns.ContainsKey)
                .Select(field => columns[field].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
}

/// <summary>Checks a profile's date format when the profile is saved. Profiles saved earlier stay readable.</summary>
public static class ExchangeDateFormat
{
    /// <summary>
    /// Why the format cannot be used, or null. A format without a day, month or year still parses: the missing
    /// part is filled in with the first of the month or the current year, which would invent dates.
    /// </summary>
    public static string? Problem(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
            return "A date format is required.";
        var probe = new DateOnly(1987, 11, 23);
        try
        {
            return DateOnly.TryParseExact(probe.ToString(format, CultureInfo.InvariantCulture), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var read)
                && read == probe ? null : "The date format must state a day, a month and a year.";
        }
        catch (FormatException)
        {
            return "The date format is not a valid .NET exact date format.";
        }
    }
}
