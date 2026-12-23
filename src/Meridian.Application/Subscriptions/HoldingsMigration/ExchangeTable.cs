using System.Globalization;
using System.Text;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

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
    internal static ExchangeTable Failed(ExchangeSourceFormat format, ExchangeTableIssue issue)
        => new(format, issue, 0, [], [], null, []);
}

/// <summary>
/// The value conventions a profile declares. A workbook stores dates and numbers as typed values,
/// so they are rendered under the profile's own conventions before the profile interprets them.
/// </summary>
public sealed record ExchangeCellConventions(string DateFormat, HoldingsDecimalConvention DecimalConvention)
{
    internal IReadOnlySet<string> WholeNumberColumns { get; init; } = new HashSet<string>();

    internal ExchangeCellConventions WithWholeNumberColumns(IReadOnlyDictionary<string, string> columns, params string[] fields)
        => this with
        {
            WholeNumberColumns = fields.Where(columns.ContainsKey)
                .Select(field => columns[field].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
}

/// <summary>Checks a profile's date format when the profile is saved. Profiles saved earlier stay readable.</summary>
internal static class ExchangeDateFormat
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

/// <summary>
/// Reads one untrusted exchange file into header and rows, shared by the holdings-snapshot and
/// account-activity stagers. Delimited UTF-8 text and spreadsheet workbooks (<c>.xlsx</c>) produce
/// the same table, so the profile, the financial checks and the diagnostics are identical for both.
/// </summary>
public static class ExchangeTableReader
{
    /// <summary>Longest malformed line kept as evidence in a rejected row.</summary>
    public const int MaxRetainedMalformedLength = 1024;

    public static ExchangeTable Read(byte[] content, char delimiter, ExchangeCellConventions conventions, int maxRows, string fileNoun)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(conventions);
        return ExchangeWorkbookReader.IsWorkbook(content)
            ? ExchangeWorkbookReader.Read(content, conventions, maxRows)
            : ReadDelimited(content, delimiter, maxRows, fileNoun);
    }

    private static ExchangeTable ReadDelimited(byte[] content, char delimiter, int maxRows, string fileNoun)
    {
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return ExchangeTable.Failed(ExchangeSourceFormat.DelimitedText, new(null, null, "InvalidEncoding",
                $"{fileNoun} must be UTF-8 text or an .xlsx workbook."));
        }
        if (text.Length > 0 && text[0] == '﻿')
            text = text[1..];

        var lines = text.Split('\n');
        var lineIndex = 0;
        while (lineIndex < lines.Length && string.IsNullOrWhiteSpace(lines[lineIndex]))
            lineIndex++;
        if (lineIndex >= lines.Length)
            return ExchangeTable.Failed(ExchangeSourceFormat.DelimitedText, new(null, null, "EmptyFile", "The file has no header row."));

        IReadOnlyList<string> headers;
        try
        {
            headers = CsvLineSplitter.Split(lines[lineIndex].TrimEnd('\r'), delimiter).Select(h => h.Trim()).ToArray();
        }
        catch (FormatException ex)
        {
            return ExchangeTable.Failed(ExchangeSourceFormat.DelimitedText, new(lineIndex + 1, null, "MalformedHeader", ex.Message));
        }

        var rows = new List<ExchangeTableRow>();
        int? limitRow = null;
        for (var i = lineIndex + 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var rowNumber = i + 1;
            if (rows.Count >= maxRows)
            {
                limitRow = rowNumber;
                break;
            }
            try
            {
                rows.Add(new ExchangeTableRow(rowNumber, CsvLineSplitter.Split(line, delimiter)));
            }
            catch (FormatException ex)
            {
                rows.Add(new ExchangeTableRow(rowNumber,
                    [line.Length > MaxRetainedMalformedLength ? line[..MaxRetainedMalformedLength] : line], ex.Message));
            }
        }
        return new ExchangeTable(ExchangeSourceFormat.DelimitedText, null, lineIndex + 1, headers, rows, limitRow, []);
    }

    /// <summary>
    /// Binds profile fields to header columns. A missing mapped column means the source schema no
    /// longer matches the profile revision; a repeated header is ambiguous. Both block. Unmapped
    /// columns are reported and kept only in the source evidence.
    /// </summary>
    public static Dictionary<string, int> BindColumns(
        ExchangeTable table, IReadOnlyDictionary<string, string> columns, string profileId, int profileRevision,
        List<HoldingsDiagnostic> diagnostics, List<string> unmapped)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(columns);
        var headers = table.Headers;
        var headerRow = table.HeaderRowNumber;
        foreach (var duplicate in headers.GroupBy(h => h, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            diagnostics.Add(new(headerRow, duplicate.Key, "DuplicateColumn", HoldingsDiagnosticSeverity.Blocking,
                $"Column '{duplicate.Key}' appears {duplicate.Count()} times; its meaning is ambiguous."));
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (field, header) in columns)
        {
            var index = -1;
            for (var i = 0; i < headers.Count; i++)
            {
                if (string.Equals(headers[i], header.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                diagnostics.Add(new(headerRow, field, "MissingMappedColumn", HoldingsDiagnosticSeverity.Blocking,
                    $"Profile {profileId} revision {profileRevision} maps '{field}' to column '{header}', which the file does not contain. The source schema no longer matches this profile."));
            else
                indexes[field] = index;
        }
        var mappedHeaders = new HashSet<string>(columns.Values.Select(v => v.Trim()), StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers.Where(h => !mappedHeaders.Contains(h)))
        {
            unmapped.Add(header);
            diagnostics.Add(new(headerRow, header, "UnmappedColumn", HoldingsDiagnosticSeverity.Warning,
                $"Column '{header}' is not mapped and is not imported; it is retained only in the source evidence."));
        }
        return indexes;
    }

    /// <summary>Reader notes become warnings on the stage, so how the file was read stays in its evidence.</summary>
    public static void AddNotes(ExchangeTable table, List<HoldingsDiagnostic> diagnostics)
    {
        foreach (var note in table.Notes)
            diagnostics.Add(new(note.RowNumber, note.Column, note.Code, HoldingsDiagnosticSeverity.Warning, note.Message));
    }

    /// <summary>
    /// The row-level reading outcome before any field is interpreted: a malformed row, a field-count
    /// mismatch or an untrusted workbook cell rejects the row and adds its blocking diagnostics.
    /// </summary>
    public static bool TryRejectUnreadableRow(ExchangeTableRow row, int headerCount, List<HoldingsDiagnostic> diagnostics)
    {
        if (row.MalformedMessage is { } malformed)
        {
            diagnostics.Add(new(row.RowNumber, null, "MalformedRow", HoldingsDiagnosticSeverity.Blocking, malformed));
            return true;
        }
        if (row.Values.Count != headerCount)
        {
            diagnostics.Add(new(row.RowNumber, null, "FieldCountMismatch", HoldingsDiagnosticSeverity.Blocking,
                $"Row has {row.Values.Count} fields; the header has {headerCount}."));
            return true;
        }
        if (row.CellIssues is { Count: > 0 } issues)
        {
            foreach (var issue in issues)
                diagnostics.Add(new(row.RowNumber, issue.Column, issue.Code, HoldingsDiagnosticSeverity.Blocking, issue.Message));
            return true;
        }
        return false;
    }
}
