using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Meridian.FinancialOperations.FileExchange;

/// <summary>
/// Reads the first visible worksheet of an untrusted Office Open XML workbook (<c>.xlsx</c>) as
/// text cells, without a spreadsheet engine:
/// <list type="bullet">
/// <item>Numbers are taken from the stored literal, so <c>1000.10</c> stays an exact decimal. A
/// stored value that no typed number of up to 15 digits produces (a calculation's residue) or is
/// at or beyond 10^15, where spreadsheet tools have already dropped digits, is refused, never
/// rounded.</item>
/// <item>Date-formatted cells become dates in the profile's date format. A time of day is refused.</item>
/// <item>Formula cells are refused, cached results included: nothing is evaluated or trusted.
/// Error cells are refused. Macros and external links are never read.</item>
/// <item>Archive entries, decompressed part sizes, shared strings and rows are bounded; DTDs and
/// external entities are prohibited.</item>
/// </list>
/// </summary>
public static partial class ExchangeWorkbookReader
{
    public const int MaxEntries = 512;
    public const long MaxPartBytes = 64L * 1024 * 1024;
    public const long MaxTotalBytes = 160L * 1024 * 1024;

    /// <summary>
    /// The worksheet is streamed, not buffered, so its decompressed size bounds parsing time rather
    /// than memory (memory is bounded by <see cref="MaxMaterializedCells"/>). It is set well above what
    /// the largest supported export (200,000 rows) produces, so every export can be reimported.
    /// </summary>
    public const long MaxWorksheetBytes = 512L * 1024 * 1024;
    public const int MaxSharedStrings = 2_000_000;
    public const int MaxColumns = 1_024;
    public const int MaxCellLength = 32_767;

    /// <summary>
    /// Data cells materialized across all rows. Sparse rows are widened to the header, so this bounds
    /// memory independently of the compressed or decompressed size. A 16 MiB CSV cannot hold more
    /// fields than this either.
    /// </summary>
    public const long MaxMaterializedCells = 10_000_000;

    /// <summary>
    /// Characters retained across all data rows (about 128 MB as UTF-16). Individually legal cells can
    /// still add up, so retained text is budgeted as well as the cell count. A 16 MiB CSV, the CSV
    /// upload limit, holds at most 16,777,216 characters.
    /// </summary>
    public const long MaxRetainedCharacters = 64_000_000;

    /// <summary>Largest exact integer a spreadsheet keeps (15 significant digits).</summary>
    private const decimal SpreadsheetPrecisionLimit = 1_000_000_000_000_000m;
    private static readonly string[] IsoDateTimeFormats = ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    private static readonly XmlReaderSettings XmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CloseInput = true,
        MaxCharactersFromEntities = 0
    };

    /// <summary>A ZIP local file header: every <c>.xlsx</c> starts with one; delimited text never does.</summary>
    public static bool IsWorkbook(ReadOnlySpan<byte> content)
        => content.Length >= 4 && content[0] == 0x50 && content[1] == 0x4B && content[2] == 0x03 && content[3] == 0x04;

    public static ExchangeTable Read(byte[] content, ExchangeCellConventions conventions, int maxRows)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(conventions);
        try
        {
            return ReadCore(content, conventions, maxRows);
        }
        catch (WorkbookRejectedException ex)
        {
            return ExchangeTable.Failed(ExchangeSourceFormat.Workbook, new(null, null, ex.Code, ex.Message));
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or IOException or NotSupportedException or FormatException or OverflowException)
        {
            return ExchangeTable.Failed(ExchangeSourceFormat.Workbook, new(null, null, "UnreadableWorkbook",
                "The file starts like an .xlsx workbook but its archive or worksheet XML could not be read. Save it again as an Excel workbook (.xlsx) or as UTF-8 CSV."));
        }
    }

    private static ExchangeTable ReadCore(byte[] content, ExchangeCellConventions conventions, int maxRows)
    {
        using var archive = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxEntries)
            throw new WorkbookRejectedException("WorkbookLimitExceeded", $"The workbook archive holds more than {MaxEntries} parts.");
        var parts = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (!parts.TryAdd(entry.FullName.TrimStart('/'), entry))
                throw new WorkbookRejectedException("UnreadableWorkbook", $"The workbook archive holds part '{entry.FullName}' more than once.");
        }
        var budget = new PartBudget();
        if (!parts.TryGetValue("xl/workbook.xml", out var workbookEntry))
            throw new WorkbookRejectedException("UnsupportedWorkbook",
                "The archive is not an Excel workbook (.xlsx): it has no xl/workbook.xml part. Only .xlsx workbooks and UTF-8 CSV are read.");

        var notes = new List<ExchangeTableIssue>();
        if (parts.Keys.Any(name => name.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase)))
            notes.Add(new(null, null, "WorkbookMacrosIgnored", "The workbook contains macros. They were not read or run."));
        if (parts.Keys.Any(name => name.StartsWith("xl/externalLinks/", StringComparison.OrdinalIgnoreCase)))
            notes.Add(new(null, null, "WorkbookExternalLinksIgnored", "The workbook links to other workbooks. The links were not followed."));

        var (sheets, date1904) = ReadWorkbook(Load(workbookEntry, budget));
        var relationships = parts.TryGetValue("xl/_rels/workbook.xml.rels", out var relsEntry)
            ? ReadRelationships(Load(relsEntry, budget)) : new Dictionary<string, (string Target, string Type)>(StringComparer.Ordinal);
        // Chart sheets and dialog sheets are also <sheet> entries; only a worksheet holds cells.
        var sheet = sheets.FirstOrDefault(s => s.Visible && relationships.TryGetValue(s.RelationshipId, out var rel) && IsWorksheet(rel.Type))
            ?? throw new WorkbookRejectedException("NoWorksheet", "The workbook has no visible worksheet.");
        var target = relationships[sheet.RelationshipId].Target;
        var sheetPath = target.StartsWith('/') ? target[1..] : "xl/" + target;
        if (sheetPath.Contains("..", StringComparison.Ordinal) || !parts.TryGetValue(sheetPath, out var sheetEntry))
            throw new WorkbookRejectedException("UnreadableWorkbook", $"Worksheet '{sheet.Name}' has no part in the workbook archive.");
        notes.Add(new(null, null, "WorkbookSource", sheets.Length == 1
            ? $"Read worksheet '{sheet.Name}' of an .xlsx workbook."
            : $"Read worksheet '{sheet.Name}' of an .xlsx workbook; the {sheets.Length - 1} other sheet(s) ({string.Join(", ", sheets.Where(s => s != sheet).Select(s => s.Name))}) were not read."));

        var sharedStrings = parts.TryGetValue("xl/sharedStrings.xml", out var sstEntry)
            ? ReadSharedStrings(Load(sstEntry, budget)) : [];
        var (dateStyles, reformattedStyles) = parts.TryGetValue("xl/styles.xml", out var stylesEntry)
            ? ReadStyles(Load(stylesEntry, budget)) : ([], []);

        var context = new CellContext(sharedStrings, dateStyles, reformattedStyles, date1904, conventions);
        using var sheetStream = new BoundedReadStream(sheetEntry.Open(), MaxWorksheetBytes);
        return ReadSheet(sheetStream, context, maxRows, notes);
    }

    private static bool IsWorksheet(string relationshipType)
        => relationshipType.EndsWith("worksheet", StringComparison.OrdinalIgnoreCase);

    private static ExchangeTable ReadSheet(Stream xml, CellContext context, int maxRows, List<ExchangeTableIssue> notes)
    {
        ExchangeTableRow? header = null;
        var headerCount = 0;
        var rows = new List<ExchangeTableRow>();
        int? limitRow = null;
        var lastRow = 0;
        long materialized = 0;
        long retained = 0;
        var wholeNumberColumns = new HashSet<int>();
        var identifierColumns = new HashSet<int>();
        var textBuffer = new char[1024];
        using var reader = XmlReader.Create(xml, XmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "row")
                continue;
            var rowNumber = int.TryParse(reader.GetAttribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out var r) ? r : lastRow + 1;
            if (rowNumber <= lastRow)
                throw new WorkbookRejectedException("UnreadableWorkbook", $"Worksheet row {rowNumber} is out of order.");
            lastRow = rowNumber;
            var cells = ReadRowCells(reader, rowNumber, context, wholeNumberColumns, identifierColumns, textBuffer);
            if (cells.Count == 0 || cells.Values.All(c => c.Text.Length == 0 && c.Issue is null))
                continue;

            if (header is null)
            {
                var headerIssue = cells.Values.FirstOrDefault(c => c.Issue is not null)?.Issue;
                if (headerIssue is not null)
                    return ExchangeTable.Failed(ExchangeSourceFormat.Workbook, new(rowNumber, null, "MalformedHeader",
                        $"The header row holds a cell that is not plain text: {headerIssue.Message}"));
                // Formatting-only cells past the table are not columns.
                headerCount = cells.Where(c => c.Value.Text.Trim().Length > 0).Select(c => c.Key + 1).DefaultIfEmpty(0).Max();
                header = new ExchangeTableRow(rowNumber, Enumerable.Range(0, headerCount)
                    .Select(i => cells.TryGetValue(i, out var c) ? c.Text.Trim() : string.Empty).ToArray());
                for (var i = 0; i < header.Values.Count; i++)
                {
                    if (context.Conventions.WholeNumberColumns.Contains(header.Values[i]))
                        wholeNumberColumns.Add(i);
                    if (context.Conventions.IdentifierColumns.Contains(header.Values[i]))
                        identifierColumns.Add(i);
                }
                continue;
            }
            if (rows.Count >= maxRows)
            {
                limitRow = rowNumber;
                break;
            }
            var width = Math.Max(headerCount, cells.Where(c => c.Value.Text.Length > 0 || c.Value.Issue is not null).Select(c => c.Key + 1).DefaultIfEmpty(0).Max());
            materialized += width;
            retained += cells.Values.Sum(c => (long)c.Text.Length);
            if (retained > MaxRetainedCharacters)
                throw new WorkbookRejectedException("WorkbookLimitExceeded",
                    $"The worksheet holds more than {MaxRetainedCharacters} characters of cell text. Split the file.");
            if (materialized > MaxMaterializedCells)
                throw new WorkbookRejectedException("WorkbookLimitExceeded",
                    $"The worksheet holds more than {MaxMaterializedCells} cells across its rows and columns. Split the file.");
            var values = new string[width];
            var issues = new List<ExchangeTableIssue>();
            for (var i = 0; i < width; i++)
            {
                if (!cells.TryGetValue(i, out var cell))
                {
                    values[i] = string.Empty;
                    continue;
                }
                values[i] = cell.Text;
                if (cell.Issue is { } issue)
                    issues.Add(issue with { Column = i < headerCount ? header.Values[i] : issue.Column });
            }
            rows.Add(new ExchangeTableRow(rowNumber, values, null, issues.Count == 0 ? null : issues));
        }
        if (header is null)
            return ExchangeTable.Failed(ExchangeSourceFormat.Workbook, new(null, null, "EmptyFile", "The worksheet has no header row."));
        return new ExchangeTable(ExchangeSourceFormat.Workbook, null, header.RowNumber, header.Values, rows, limitRow, notes);
    }

    private static Dictionary<int, CellValue> ReadRowCells(
        XmlReader reader, int rowNumber, CellContext context, IReadOnlySet<int> wholeNumberColumns,
        IReadOnlySet<int> identifierColumns, char[] textBuffer)
    {
        var cells = new Dictionary<int, CellValue>();
        if (reader.IsEmptyElement)
            return cells;
        var depth = reader.Depth;
        var nextColumn = 0;
        while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "c")
                continue;
            var reference = reader.GetAttribute("r");
            var column = reference is null ? nextColumn : ColumnIndex(reference);
            if (column < 0 || column >= MaxColumns)
                throw new WorkbookRejectedException("WorkbookLimitExceeded", $"Worksheet row {rowNumber} uses a column beyond the {MaxColumns}-column limit.");
            if (cells.ContainsKey(column))
                throw new WorkbookRejectedException("UnreadableWorkbook", $"Worksheet row {rowNumber} holds cell {reference} more than once.");
            nextColumn = column + 1;
            var cellRef = reference ?? ColumnName(column) + rowNumber.ToString(CultureInfo.InvariantCulture);
            var type = reader.GetAttribute("t");
            var style = int.TryParse(reader.GetAttribute("s"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 0;
            string? value = null;
            string? formula = null;
            string? inline = null;
            if (!reader.IsEmptyElement)
            {
                var cellDepth = reader.Depth;
                reader.Read();
                while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == cellDepth))
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.Depth == cellDepth + 1)
                    {
                        switch (reader.LocalName)
                        {
                            case "v":
                                value = ReadBoundedContent(reader, cellRef, textBuffer);
                                continue;
                            case "f":
                                // An array or data-table formula covers a range; its other cells hold
                                // only cached results, so the whole range is remembered and refused.
                                if (reader.GetAttribute("t") is "array" or "dataTable" && reader.GetAttribute("ref") is { } formulaRange
                                    && TryParseRange(formulaRange, out var range))
                                {
                                    // The formula is stored in its range's top-left cell, so the range
                                    // starts here: rows above and cells to the left are already read.
                                    if (range.FirstRow != rowNumber || range.FirstColumn != column)
                                        throw new WorkbookRejectedException("UnreadableWorkbook",
                                            $"Cell {cellRef} holds an array formula whose range {formulaRange} does not start at that cell.");
                                    if (++context.FormulaRangeCount > MaxFormulaRanges)
                                        throw new WorkbookRejectedException("WorkbookLimitExceeded",
                                            $"The worksheet holds more than {MaxFormulaRanges} array formulas. Paste the values and restage.");
                                    // Per-column high-water mark: O(columns) per formula, O(1) per cell.
                                    for (var c = range.FirstColumn; c <= Math.Min(range.LastColumn, MaxColumns - 1); c++)
                                        context.FormulaCoveredUntilRow[c] = Math.Max(context.FormulaCoveredUntilRow[c], range.LastRow);
                                }
                                formula = ReadBoundedContent(reader, cellRef, textBuffer);
                                continue;
                            case "is":
                                inline = ReadRichText(reader, textBuffer);
                                break;
                        }
                    }
                    reader.Read();
                }
            }
            var converted = Convert(cellRef, type, style, value, formula, inline, context, wholeNumberColumns.Contains(column));
            if (converted.Issue is null && converted.Text.Length > 0 && identifierColumns.Contains(column)
                && (type == "d" || type is (null or "n") && (context.ReformattedStyles.Contains(style) || context.DateStyles.Contains(style))))
                converted = converted with
                {
                    Issue = Issue(cellRef, "ReformattedIdentifier",
                        $"Cell {cellRef} holds an identifier as a number shown differently ({converted.Text}), for example with leading zeros, separators or as a date. Store the identifier as text, so it cannot be mistaken for another one.")
                };
            // A decoded _x0000_ yields NUL. CSV import refuses NUL, and so does the workbook path:
            // it cannot appear in an identity that must round-trip through canonical CSV.
            if (converted.Issue is null && converted.Text.Contains('\0', StringComparison.Ordinal))
                converted = new(converted.Text.Replace('\0', '\uFFFD'), Issue(cellRef, "UnreadableCell",
                    $"Cell {cellRef} holds a NUL character, which is not accepted in exchange fields."));
            if (converted.Issue is null && formula is null
                && rowNumber <= context.FormulaCoveredUntilRow[column])
                converted = converted with
                {
                    Issue = Issue(cellRef, "FormulaCell",
                        $"Cell {cellRef} lies in the range of an array formula, so its value is a cached formula result. Formula results are not trusted; paste the values and restage.")
                };
            cells[column] = converted;
        }
        return cells;
    }

    private static CellValue Convert(
        string cellRef, string? type, int style, string? value, string? formula, string? inline, CellContext context, bool wholeNumberColumn)
    {
        if (formula is not null)
            return new(formula.Length == 0 ? "=" : "=" + formula, Issue(cellRef, "FormulaCell",
                $"Cell {cellRef} holds a formula. Formulas and their cached results are not evaluated or trusted; paste the values and restage."));
        switch (type)
        {
            case "s":
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= context.SharedStrings.Count)
                    return new(string.Empty, Issue(cellRef, "UnreadableCell", $"Cell {cellRef} refers to text the workbook does not contain."));
                return new(context.SharedStrings[index], null);
            case "inlineStr":
                return new(inline ?? string.Empty, null);
            case "str":
                return new(DecodeEscapes(value ?? string.Empty), null);
            case "b":
                return new(value == "1" ? "TRUE" : "FALSE", null);
            case "e":
                return new(value ?? string.Empty, Issue(cellRef, "CellError", $"Cell {cellRef} holds the spreadsheet error {value}."));
            case "d":
                // DateTimeOffset keeps the source's own calendar date and clock, whatever its offset,
                // so neither the check nor the date depends on the server's time zone.
                if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return FormatDate(cellRef, date, context);
                if (!DateTimeOffset.TryParseExact(value, IsoDateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp))
                    return new(value ?? string.Empty, Issue(cellRef, "UnreadableCell", $"Cell {cellRef} holds a date that could not be read."));
                return stamp.TimeOfDay != TimeSpan.Zero
                    ? new(value!, Issue(cellRef, "DateTimeCell", $"Cell {cellRef} holds a date with a time of day; the field takes a date only."))
                    : FormatDate(cellRef, DateOnly.FromDateTime(stamp.DateTime), context);
            case null or "n":
                break;
            default:
                return new(value ?? string.Empty, Issue(cellRef, "UnreadableCell", $"Cell {cellRef} has an unsupported cell type '{type}'."));
        }
        if (string.IsNullOrEmpty(value))
            return new(string.Empty, null);
        value = TypedLiteral(value);
        if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return new(value, Issue(cellRef, "UnreadableCell", $"Cell {cellRef} holds a number that cannot be represented exactly."));
        if (!PreservesLiteral(value, number))
            return new(value, Issue(cellRef, "InexactNumber",
                $"Cell {cellRef} stores {value}, which cannot be held as an exact decimal. Store it as text; Meridian does not round financial values."));
        if (context.DateStyles.Contains(style))
            return SerialDate(cellRef, value, number, context);
        if (SignificantDigits(value) > 15)
            return new(value, Issue(cellRef, "InexactNumber",
                $"Cell {cellRef} stores {value}, a binary floating-point value rather than the decimal that was typed. Round it in the source or store it as text; Meridian does not round financial values."));
        if (Math.Abs(number) >= SpreadsheetPrecisionLimit)
            return new(value, Issue(cellRef, "NumberBeyondSpreadsheetPrecision",
                $"Cell {cellRef} stores {value}. Spreadsheets keep only 15 significant digits, so a value this large (an identifier or amount) may already have lost digits; store it as text."));
        // Only columns bound to integer fields drop fractional zeros. Other cells keep their
        // existing decimal spelling, including numeric cells used as source identities.
        var wholeNumber = decimal.Truncate(number);
        var text = (wholeNumberColumn && number == wholeNumber ? wholeNumber : number).ToString(CultureInfo.InvariantCulture);
        return new(context.Conventions.CommaDecimal ? text.Replace('.', ',') : text, null);
    }

    private static CellValue SerialDate(string cellRef, string raw, decimal serial, CellContext context)
    {
        if (serial != decimal.Truncate(serial))
            return new(raw, Issue(cellRef, "DateTimeCell", $"Cell {cellRef} holds a date with a time of day; the field takes a date only."));
        DateOnly date;
        if (context.Date1904)
        {
            if (serial < 0 || serial > 2_957_003)
                return new(raw, Issue(cellRef, "InvalidSerialDate", $"Cell {cellRef} holds a date outside the supported range."));
            date = new DateOnly(1904, 1, 1).AddDays((int)serial);
        }
        else
        {
            if (serial < 1 || serial > 2_958_465)
                return new(raw, Issue(cellRef, "InvalidSerialDate", $"Cell {cellRef} holds a date outside the supported range."));
            if (serial == 60)
                return new(raw, Issue(cellRef, "InvalidSerialDate", $"Cell {cellRef} holds 1900-02-29, a date that does not exist."));
            // The 1900 date system counts a non-existent 1900-02-29 as day 60.
            date = serial < 60 ? new DateOnly(1899, 12, 31).AddDays((int)serial) : new DateOnly(1899, 12, 30).AddDays((int)serial);
        }
        return FormatDate(cellRef, date, context);
    }

    private static CellValue FormatDate(string cellRef, DateOnly date, CellContext context)
    {
        string text;
        try
        {
            text = date.ToString(context.Conventions.DateFormat, CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            return new(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Issue(cellRef, "InvalidDate",
                $"Cell {cellRef} holds a date, but the profile date format '{context.Conventions.DateFormat}' cannot express a date."));
        }
        // The profile reparses this text. A lossy format (a two-digit year) could turn the cell's
        // 2070-01-01 into 1970-01-01, so a date that does not survive the round trip is refused.
        if (!DateOnly.TryParseExact(text, context.Conventions.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var reparsed)
            || reparsed != date)
            return new(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Issue(cellRef, "InvalidDate",
                $"Cell {cellRef} holds {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, which the profile date format '{context.Conventions.DateFormat}' would read back as a different date. Use a format with a four-digit year."));
        return new(text, null);
    }

    /// <summary>
    /// The number a person typed. Spreadsheet tools write the binary value to 17 digits, so a typed
    /// <c>8.2</c> is stored as <c>8.1999999999999993</c>. Every decimal of up to 15 digits survives that
    /// trip, so the 15-digit form is the typed value exactly when it is the same binary number. When it
    /// is not (<c>0.1 + 0.2</c> gives <c>0.30000000000000004</c>), the literal is returned and refused.
    /// </summary>
    public static string TypedLiteral(string literal)
    {
        if (SignificantDigits(literal) <= 15
            || !double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var stored) || !double.IsFinite(stored))
            return literal;
        var typed = stored.ToString("G15", CultureInfo.InvariantCulture);
        return double.Parse(typed, NumberStyles.Float, CultureInfo.InvariantCulture) == stored ? typed : literal;
    }

    /// <summary>
    /// True when the parsed decimal has exactly the literal's significant digits, so parsing neither
    /// rounded nor underflowed (for example <c>1E-29</c> parses to zero).
    /// </summary>
    public static bool PreservesLiteral(string literal, decimal value)
        => string.Equals(Digits(literal), Digits(value.ToString(CultureInfo.InvariantCulture)), StringComparison.Ordinal);

    private static string Digits(string literal)
        => literal.Split('E', 'e')[0].TrimStart('-', '+').Replace(".", string.Empty, StringComparison.Ordinal).Trim('0');

    /// <summary>Digits of the stored literal's mantissa, ignoring sign, point, exponent and leading or trailing zeros.</summary>
    public static int SignificantDigits(string literal)
    {
        var mantissa = literal.Split('E', 'e')[0].TrimStart('-', '+').Replace(".", string.Empty, StringComparison.Ordinal);
        return mantissa.Trim('0').Length;
    }

    /// <summary>Concatenates the text runs of a rich-text element, skipping phonetic guides; ends on its end element.</summary>
    private static string ReadRichText(XmlReader reader, char[] textBuffer)
    {
        if (reader.IsEmptyElement)
            return string.Empty;
        var builder = new StringBuilder();
        var depth = reader.Depth;
        var phoneticDepth = -1;
        reader.Read();
        while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "rPh" && !reader.IsEmptyElement)
                phoneticDepth = reader.Depth;
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == phoneticDepth)
                phoneticDepth = -1;
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "t" && phoneticDepth < 0)
            {
                AppendBoundedContent(reader, builder, "A workbook text value", textBuffer);
                continue;
            }
            reader.Read();
        }
        return DecodeEscapes(builder.ToString());
    }

    /// <summary>
    /// SpreadsheetML stores characters that XML cannot carry (and some it can, such as a carriage
    /// return) as <c>_xHHHH_</c>; a literal <c>_xHHHH_</c> is protected as <c>_x005F_xHHHH_</c>.
    /// One left-to-right pass decodes both, so the cell's real value is staged, not its spelling.
    /// </summary>
    public static string DecodeEscapes(string text)
        => text.Contains("_x", StringComparison.Ordinal)
            ? SpreadsheetEscape().Replace(text, m => ((char)int.Parse(m.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString())
            : text;

    [GeneratedRegex("_x([0-9A-Fa-f]{4})_", RegexOptions.CultureInvariant)]
    private static partial Regex SpreadsheetEscape();

    private static List<string> ReadSharedStrings(byte[] xml)
    {
        var strings = new List<string>();
        var textBuffer = new char[1024];
        using var reader = XmlReader.Create(new MemoryStream(xml, writable: false), XmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "si")
                continue;
            if (strings.Count >= MaxSharedStrings)
                throw new WorkbookRejectedException("WorkbookLimitExceeded", $"The workbook holds more than {MaxSharedStrings} distinct text values.");
            strings.Add(ReadRichText(reader, textBuffer));
        }
        return strings;
    }

    private static (WorkbookSheet[] Sheets, bool Date1904) ReadWorkbook(byte[] xml)
    {
        var sheets = new List<WorkbookSheet>();
        var date1904 = false;
        using var reader = XmlReader.Create(new MemoryStream(xml, writable: false), XmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
                continue;
            if (reader.LocalName == "workbookPr")
                date1904 = reader.GetAttribute("date1904") is "1" or "true";
            else if (reader.LocalName == "sheet")
            {
                string? relationshipId = null;
                while (reader.MoveToNextAttribute())
                {
                    if (reader.LocalName == "id" && reader.NamespaceURI.Length > 0)
                        relationshipId = reader.Value;
                }
                reader.MoveToElement();
                var state = reader.GetAttribute("state");
                sheets.Add(new WorkbookSheet(reader.GetAttribute("name") ?? "(unnamed)", relationshipId ?? string.Empty,
                    state is not ("hidden" or "veryHidden")));
            }
        }
        return (sheets.ToArray(), date1904);
    }

    private static Dictionary<string, (string Target, string Type)> ReadRelationships(byte[] xml)
    {
        var map = new Dictionary<string, (string Target, string Type)>(StringComparer.Ordinal);
        using var reader = XmlReader.Create(new MemoryStream(xml, writable: false), XmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Relationship"
                && reader.GetAttribute("TargetMode") is not "External"
                && reader.GetAttribute("Id") is { } id && reader.GetAttribute("Target") is { } target)
                map[id] = (target, reader.GetAttribute("Type") ?? string.Empty);
        }
        return map;
    }

    /// <summary>
    /// Cell style indexes whose number format displays a date or time, and those that show other digits
    /// or text than the stored number.
    /// </summary>
    private static (HashSet<int> Dates, HashSet<int> Reformatted) ReadStyles(byte[] xml)
    {
        var customFormats = new Dictionary<int, string>();
        var cellFormatIds = new List<int>();
        using (var reader = XmlReader.Create(new MemoryStream(xml, writable: false), XmlSettings))
        {
            var inCellXfs = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "cellXfs")
                    inCellXfs = false;
                if (reader.NodeType != XmlNodeType.Element)
                    continue;
                switch (reader.LocalName)
                {
                    case "numFmt" when int.TryParse(reader.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id):
                        customFormats[id] = reader.GetAttribute("formatCode") ?? string.Empty;
                        break;
                    case "cellXfs":
                        inCellXfs = !reader.IsEmptyElement;
                        break;
                    case "xf" when inCellXfs:
                        cellFormatIds.Add(int.TryParse(reader.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out var fmt) ? fmt : 0);
                        break;
                }
            }
        }
        var dateStyles = new HashSet<int>();
        var reformatted = new HashSet<int>();
        for (var i = 0; i < cellFormatIds.Count; i++)
        {
            var id = cellFormatIds[i];
            if (customFormats.TryGetValue(id, out var code) ? IsDateFormatCode(code) : IsBuiltInDateFormat(id))
                dateStyles.Add(i);
            else if (customFormats.TryGetValue(id, out code) ? code is not ("General" or "0" or "#" or "@") : id is not (0 or 1 or 49))
                reformatted.Add(i);
        }
        return (dateStyles, reformatted);
    }

    private static bool IsBuiltInDateFormat(int id) => id is (>= 14 and <= 22) or (>= 27 and <= 36) or (>= 45 and <= 47) or (>= 50 and <= 58);

    /// <summary>A number format displays a date or time when, outside quoted text and bracketed sections, it uses y, m, d, h or s.</summary>
    public static bool IsDateFormatCode(string code)
    {
        var inQuote = false;
        var inBracket = false;
        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (inQuote)
            {
                inQuote = c != '"';
                continue;
            }
            if (inBracket)
            {
                inBracket = c != ']';
                continue;
            }
            switch (c)
            {
                case '"':
                    inQuote = true;
                    break;
                case '[':
                    inBracket = true;
                    break;
                case '\\' or '_' or '*':
                    i++;
                    break;
                default:
                    // m is a month (mmm, mmmm) or, beside h or s, a minute: either way a date-time format.
                    if (char.ToLowerInvariant(c) is 'y' or 'm' or 'd' or 'h' or 's')
                        return true;
                    break;
            }
        }
        return false;
    }

    public static int ColumnIndex(string reference)
    {
        var index = 0;
        var letters = 0;
        foreach (var c in reference)
        {
            if (c is >= 'A' and <= 'Z')
                index = index * 26 + (c - 'A' + 1);
            else if (c is >= 'a' and <= 'z')
                index = index * 26 + (c - 'a' + 1);
            else
                break;
            if (++letters > 3)
                return -1;
        }
        return letters == 0 ? -1 : index - 1;
    }

    public static string ColumnName(int index)
    {
        var name = string.Empty;
        for (var i = index + 1; i > 0; i = (i - 1) / 26)
            name = (char)('A' + (i - 1) % 26) + name;
        return name;
    }

    private static string ReadBoundedContent(XmlReader reader, string cellRef, char[] textBuffer)
    {
        var builder = new StringBuilder();
        AppendBoundedContent(reader, builder, $"Cell {cellRef}", textBuffer);
        return builder.ToString();
    }

    /// <summary>
    /// Appends an element's text in bounded chunks, refusing as soon as the cell-length limit is
    /// crossed, so a huge (highly compressible) text node is never materialized. Like
    /// <see cref="XmlReader.ReadElementContentAsString()"/>, it ends past the element.
    /// </summary>
    private static void AppendBoundedContent(XmlReader reader, StringBuilder builder, string what, char[] textBuffer)
    {
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return;
        }
        reader.ReadStartElement();
        while (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
        {
            int read;
            while ((read = reader.ReadValueChunk(textBuffer, 0, textBuffer.Length)) > 0)
            {
                if (read > MaxCellLength - builder.Length)
                    throw new WorkbookRejectedException("WorkbookLimitExceeded", $"{what} is longer than {MaxCellLength} characters.");
                builder.Append(textBuffer, 0, read);
            }
            reader.Read();
        }
        reader.ReadEndElement();
    }

    private static ExchangeTableIssue Issue(string cellRef, string code, string message) => new(null, cellRef, code, message);

    /// <summary>Decompresses one part, counting real bytes rather than trusting the archive's declared sizes.</summary>
    private static byte[] Load(ZipArchiveEntry entry, PartBudget budget)
    {
        using var source = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        int read;
        while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
        {
            budget.Total += read;
            if (buffer.Length + read > MaxPartBytes || budget.Total > MaxTotalBytes)
                throw new WorkbookRejectedException("WorkbookLimitExceeded",
                    $"The workbook decompresses beyond the import limit ({MaxPartBytes / (1024 * 1024)} MiB per part). Split the file.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Counts decompressed bytes as they are read and refuses to read past the limit.</summary>
    private sealed class BoundedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            _read += read;
            if (_read > limit)
                throw new WorkbookRejectedException("WorkbookLimitExceeded",
                    $"The worksheet decompresses beyond the import limit ({limit / (1024 * 1024)} MiB). Split the file.");
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class PartBudget
    {
        public long Total;
    }

    private sealed record WorkbookSheet(string Name, string RelationshipId, bool Visible);

    private sealed record CellValue(string Text, ExchangeTableIssue? Issue);

    private sealed record CellContext(IReadOnlyList<string> SharedStrings, IReadOnlySet<int> DateStyles, IReadOnlySet<int> ReformattedStyles, bool Date1904, ExchangeCellConventions Conventions)
    {
        /// <summary>For each column, the last row covered by an array formula that started at or above the current row.</summary>
        public int[] FormulaCoveredUntilRow { get; } = new int[MaxColumns];

        public int FormulaRangeCount { get; set; }
    }

    private readonly record struct CellRange(int FirstColumn, int FirstRow, int LastColumn, int LastRow);

    /// <summary>Most array or data-table formulas one worksheet may hold; each is checked against every later cell.</summary>
    public const int MaxFormulaRanges = 10_000;

    /// <summary>Parses an A1 reference or range (<c>L2</c>, <c>L2:M5</c>).</summary>
    private static bool TryParseRange(string reference, out CellRange range)
    {
        range = default;
        var parts = reference.Split(':');
        if (parts.Length is < 1 or > 2 || !TryParseCell(parts[0], out var firstColumn, out var firstRow))
            return false;
        var (lastColumn, lastRow) = (firstColumn, firstRow);
        if (parts.Length == 2 && !TryParseCell(parts[1], out lastColumn, out lastRow))
            return false;
        range = new CellRange(Math.Min(firstColumn, lastColumn), Math.Min(firstRow, lastRow), Math.Max(firstColumn, lastColumn), Math.Max(firstRow, lastRow));
        return true;

        static bool TryParseCell(string cell, out int column, out int row)
        {
            cell = cell.Replace("$", string.Empty, StringComparison.Ordinal);
            column = ColumnIndex(cell);
            var parsedRow = int.TryParse(cell.AsSpan(cell.TakeWhile(char.IsAsciiLetter).Count()), NumberStyles.None, CultureInfo.InvariantCulture, out row);
            return column >= 0 && parsedRow;
        }
    }

    private sealed class WorkbookRejectedException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
