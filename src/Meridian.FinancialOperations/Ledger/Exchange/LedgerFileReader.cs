using System.Text;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FileExchange;

namespace Meridian.FinancialOperations.Ledger.Exchange;

/// <summary>
/// The rows of one ledger file, however it was stored. <see cref="Records"/> starts with the header.
/// <see cref="CellIssues"/> lists, by row number, workbook cells whose content cannot be trusted as a
/// value (a formula, an error, an inexact number). <see cref="Failure"/> means nothing was read.
/// </summary>
internal sealed record LedgerFileContent(
    bool IsWorkbook,
    IReadOnlyList<JournalFileSourceRow> Records,
    IReadOnlyDictionary<int, IReadOnlyList<ExchangeTableIssue>> CellIssues,
    IReadOnlyList<string> Notes,
    JournalFileImportIssueDto? Failure = null);

/// <summary>
/// Reads an untrusted general-ledger file, delimited UTF-8 text or an Excel workbook, into the same
/// rows, so one profile and one set of accounting checks apply to both. Recognised from the bytes,
/// never the file name. Nothing is evaluated and no value is rounded.
/// </summary>
internal static class LedgerFileReader
{
    private static readonly IReadOnlyDictionary<int, IReadOnlyList<ExchangeTableIssue>> NoIssues = new Dictionary<int, IReadOnlyList<ExchangeTableIssue>>();

    /// <param name="content">The file bytes.</param>
    /// <param name="delimiter">Column separator of a text file; a workbook has none.</param>
    /// <param name="conventions">How a workbook's typed dates and numbers are written for the profile to read.</param>
    /// <param name="stopAfterDataRows">Stops early, for looking at a file's layout only.</param>
    /// <param name="ct">Cancellation.</param>
    public static LedgerFileContent Read(ReadOnlySpan<byte> content, char delimiter, ExchangeCellConventions conventions,
        int? stopAfterDataRows, CancellationToken ct)
    {
        if (ExchangeWorkbookReader.IsWorkbook(content))
            return ReadWorkbook(content.ToArray(), conventions, stopAfterDataRows);
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return Failed(false, "file-encoding", "The file is neither UTF-8 text nor an Excel workbook (.xlsx).");
        }
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..];
        if (text.Contains('\0'))
            return Failed(false, "file-binary", "The file contains NUL characters and is not delimited text.");
        try
        {
            var records = ReadRecords(text, delimiter, stopAfterDataRows + 1, ct);
            return records.Count == 0 ? Failed(false, "file-empty", "The file has no header row.") : new(false, records, NoIssues, []);
        }
        catch (FormatException ex)
        {
            return Failed(false, "file-malformed", ex.Message);
        }
    }

    private static LedgerFileContent ReadWorkbook(byte[] content, ExchangeCellConventions conventions, int? stopAfterDataRows)
    {
        var table = ExchangeWorkbookReader.Read(content, conventions, stopAfterDataRows ?? JournalFileStaging.MaxDataRows);
        if (table.FileIssue is { } issue)
            return Failed(true, IssueCode(issue.Code), issue.Message);
        if (stopAfterDataRows is null && table.RowLimitExceededAtRow is not null)
            return Failed(true, "file-too-many-rows", $"The worksheet has more than {JournalFileStaging.MaxDataRows} data rows; split it by period.");
        if (table.Headers.Count > JournalFileStaging.MaxColumns)
            return Failed(true, "file-too-many-columns", $"The worksheet has more than {JournalFileStaging.MaxColumns} columns.");
        return new(true,
            table.Rows.Select(row => new JournalFileSourceRow(row.RowNumber, row.Values)).Prepend(new(table.HeaderRowNumber, table.Headers)).ToArray(),
            table.Rows.Where(row => row.CellIssues is { Count: > 0 }).ToDictionary(row => row.RowNumber, row => row.CellIssues!),
            table.Notes.Select(note => note.Message).ToArray());
    }

    /// <summary>The workbook reader's code in this import's own style: <c>FormulaCell</c> becomes <c>workbook-formula-cell</c>.</summary>
    public static string IssueCode(string code)
        => "workbook" + string.Concat(code.Select(c => char.IsAsciiLetterUpper(c) ? "-" + char.ToLowerInvariant(c) : c.ToString()));

    private static LedgerFileContent Failed(bool workbook, string code, string message)
        => new(workbook, [], NoIssues, [], new(code, message));

    /// <summary>RFC 4180 reader with quoted delimiters, quotes and line breaks, bounded in rows, columns and cell length.</summary>
    private static List<JournalFileSourceRow> ReadRecords(string text, char delimiter, int? stopAfter, CancellationToken ct)
    {
        var records = new List<JournalFileSourceRow>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        var physicalLine = 1;
        var recordStart = 1;
        var fieldStarted = false;
        var afterQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (stopAfter is { } wanted && records.Count >= wanted)
                return records;
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                        afterQuote = true;
                    }
                }
                else
                {
                    if (c == '\n')
                        physicalLine++;
                    cell.Append(c);
                }
            }
            else if (afterQuote && c != delimiter && c is not ('\r' or '\n'))
            {
                throw new FormatException($"Line {physicalLine} has text after a closing quote; the cell cannot be read unambiguously.");
            }
            else if (c == '"' && !fieldStarted)
            {
                inQuotes = true;
                fieldStarted = true;
            }
            else if (c == delimiter)
            {
                EndCell();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                EndRecord();
                physicalLine++;
                recordStart = physicalLine;
            }
            else
            {
                cell.Append(c);
                fieldStarted = true;
            }
            if (cell.Length > JournalFileStaging.MaxCellCharacters * 4)
                throw new FormatException($"A cell starting on line {recordStart} is unreasonably long; check for an unterminated quote.");
        }
        if (inQuotes)
            throw new FormatException($"A quoted cell starting on line {recordStart} is never closed.");
        if (cell.Length > 0 || cells.Count > 0)
            EndRecord();
        return records;

        void EndCell()
        {
            cells.Add(cell.ToString());
            cell.Clear();
            fieldStarted = false;
            afterQuote = false;
            if (cells.Count > JournalFileStaging.MaxColumns)
                throw new FormatException($"Line {recordStart} has more than {JournalFileStaging.MaxColumns} columns.");
        }

        void EndRecord()
        {
            EndCell();
            ct.ThrowIfCancellationRequested();
            records.Add(new(recordStart, cells.ToArray()));
            cells.Clear();
            if (records.Count > JournalFileStaging.MaxDataRows + 1)
                throw new FormatException($"The file has more than {JournalFileStaging.MaxDataRows} data rows; split it by period.");
        }
    }
}
