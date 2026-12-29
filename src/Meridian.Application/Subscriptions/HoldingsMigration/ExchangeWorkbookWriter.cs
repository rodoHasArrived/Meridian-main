using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Meridian.FinancialOperations.FileExchange;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// How a contract's canonical columns appear in a workbook: which are typed numbers, which are
/// typed dates, and what each column means.
/// </summary>
public sealed record ExchangeWorkbookLayout(
    string SheetName,
    IReadOnlySet<string> NumericColumns,
    IReadOnlySet<string> DateColumns,
    IReadOnlyDictionary<string, string> ColumnDescriptions);

/// <summary>
/// Writes a canonical exchange export as an editable <c>.xlsx</c> workbook that carries exactly the
/// cells of the canonical CSV:
/// <list type="bullet">
/// <item>Sheet 1 holds the data. Numbers are numeric cells whose stored literal is the canonical
/// decimal (<c>1000.10</c>), dates are date cells, identifiers are text cells, so leading zeros and
/// long identifiers survive a spreadsheet round trip that a CSV would not.</item>
/// <item>Sheet 2 describes each column; sheet 3 states the schema, the canonical content hash and
/// every omitted field. Import reads only the first sheet.</item>
/// <item>Text that a spreadsheet could read as a formula keeps the canonical export's neutralizing
/// apostrophe; no cell is ever written as a formula.</item>
/// </list>
/// Output is byte-for-byte deterministic for the same export.
/// </summary>
public static partial class ExchangeWorkbookWriter
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const int DateStyle = 1;
    private const int HeaderStyle = 2;
    private static readonly DateOnly SerialEpoch = new(1899, 12, 30);
    private static readonly DateOnly FirstUnambiguousSerialDate = new(1900, 3, 1);
    private static readonly DateTimeOffset FixedEntryTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static byte[] FromCanonicalCsv(HoldingsExportResult export, ExchangeWorkbookLayout layout)
    {
        ArgumentNullException.ThrowIfNull(export);
        ArgumentNullException.ThrowIfNull(layout);
        var lines = Records(export.Csv);
        if (lines.Length == 0)
            throw new InvalidOperationException("The canonical export has no header row.");
        IReadOnlyList<string> header;
        IReadOnlyList<string>[] rows;
        try
        {
            header = CsvLineSplitter.Split(lines[0]);
            rows = lines.Skip(1).Select(line => CsvLineSplitter.Split(line)).ToArray();
        }
        catch (FormatException ex)
        {
            // Data the canonical CSV carries but cannot be re-read (for example a NUL) is refused as
            // a workbook rather than failing the request.
            throw new InvalidOperationException($"This data cannot be exported as a workbook: {ex.Message} Export it as CSV instead.", ex);
        }
        if (rows.Any(row => row.Count != header.Count))
            throw new InvalidOperationException("The canonical export is not rectangular.");
        // XML cannot carry some control characters. Replacing one would silently change a financial
        // identity, so such data is refused for workbooks; the CSV export carries it unchanged.
        for (var r = 0; r < rows.Length; r++)
        {
            for (var c = 0; c < header.Count; c++)
            {
                if (!IsXmlRepresentable(rows[r][c]))
                    throw new InvalidOperationException(
                        $"Row {r + 2}, column '{header[c]}' holds a control character a workbook cannot carry. Export this data as CSV instead.");
            }
        }

        var columns = header.Select(name => (string[])[name, layout.ColumnDescriptions.TryGetValue(name, out var description) ? description : string.Empty]).ToArray();
        var about = new List<string[]>
        {
            new[] { "schema", $"{export.SchemaId}/{export.SchemaVersion}" },
            new[] { "canonical_content_sha256", export.ContentHash },
            new[] { "rows", export.Rows.ToString(CultureInfo.InvariantCulture) }
        };
        about.AddRange(export.OmittedFields.Select(field => new[] { "omitted_field", field }));
        about.Add(["import", $"Only the first sheet ('{layout.SheetName}') is read on import. Formula cells are refused, so edit values, not formulas."]);

        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Part(archive, "[Content_Types].xml", ContentTypes);
            Part(archive, "_rels/.rels", w =>
            {
                w.WriteStartElement("Relationships", PackageRelNs);
                Relationship(w, "rId1", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument", "xl/workbook.xml");
                w.WriteEndElement();
            });
            Part(archive, "xl/workbook.xml", w =>
            {
                w.WriteStartElement("workbook", MainNs);
                w.WriteAttributeString("xmlns", "r", null, RelNs);
                w.WriteStartElement("sheets", MainNs);
                string[] names = [SheetName(layout.SheetName), "columns", "about"];
                for (var i = 0; i < names.Length; i++)
                {
                    w.WriteStartElement("sheet", MainNs);
                    w.WriteAttributeString("name", names[i]);
                    w.WriteAttributeString("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture));
                    w.WriteAttributeString("id", RelNs, $"rId{i + 1}");
                    w.WriteEndElement();
                }
                w.WriteEndElement();
                w.WriteEndElement();
            });
            Part(archive, "xl/_rels/workbook.xml.rels", w =>
            {
                w.WriteStartElement("Relationships", PackageRelNs);
                for (var i = 1; i <= 3; i++)
                    Relationship(w, $"rId{i}", RelNs + "/worksheet", $"worksheets/sheet{i}.xml");
                Relationship(w, "rId4", RelNs + "/styles", "styles.xml");
                w.WriteEndElement();
            });
            Part(archive, "xl/styles.xml", Styles);
            Part(archive, "xl/worksheets/sheet1.xml", w => Sheet(w, header, rows, header.Select(name => CellKind(name, layout)).ToArray()));
            Part(archive, "xl/worksheets/sheet2.xml", w => Sheet(w, ["column", "meaning"], columns, null));
            Part(archive, "xl/worksheets/sheet3.xml", w => Sheet(w, ["field", "value"], about, null));
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// Splits CSV text into records on newlines outside quotes, so a quoted field that contains a
    /// newline stays one cell.
    /// </summary>
    private static string[] Records(string csv)
    {
        var records = new List<string>();
        var start = 0;
        var quoted = false;
        for (var i = 0; i < csv.Length; i++)
        {
            if (csv[i] == '"')
                quoted = !quoted;
            else if (csv[i] == '\n' && !quoted)
            {
                if (i > start)
                    records.Add(csv[start..i]);
                start = i + 1;
            }
        }
        if (start < csv.Length)
            records.Add(csv[start..]);
        return records.ToArray();
    }

    private enum Kind { Text, Number, Date }

    private static Kind CellKind(string column, ExchangeWorkbookLayout layout)
        => layout.NumericColumns.Contains(column) ? Kind.Number : layout.DateColumns.Contains(column) ? Kind.Date : Kind.Text;

    private static void Sheet(XmlWriter w, IReadOnlyList<string> header, IReadOnlyList<IReadOnlyList<string>> rows, Kind[]? kinds)
    {
        w.WriteStartElement("worksheet", MainNs);
        w.WriteStartElement("sheetViews", MainNs);
        w.WriteStartElement("sheetView", MainNs);
        w.WriteAttributeString("workbookViewId", "0");
        w.WriteStartElement("pane", MainNs);
        w.WriteAttributeString("ySplit", "1");
        w.WriteAttributeString("topLeftCell", "A2");
        w.WriteAttributeString("activePane", "bottomLeft");
        w.WriteAttributeString("state", "frozen");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("sheetData", MainNs);
        Row(w, 1, header, null, HeaderStyle);
        for (var i = 0; i < rows.Count; i++)
            Row(w, i + 2, rows[i], kinds, 0);
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void Row(XmlWriter w, int rowNumber, IReadOnlyList<string> values, Kind[]? kinds, int style)
    {
        var r = rowNumber.ToString(CultureInfo.InvariantCulture);
        w.WriteStartElement("row", MainNs);
        w.WriteAttributeString("r", r);
        for (var c = 0; c < values.Count; c++)
        {
            var value = values[c];
            if (value.Length == 0)
                continue;
            w.WriteStartElement("c", MainNs);
            w.WriteAttributeString("r", ExchangeWorkbookReader.ColumnName(c) + r);
            var kind = kinds?[c] ?? Kind.Text;
            if (kind == Kind.Number && IsSpreadsheetExact(value))
            {
                // The stored literal is the canonical decimal itself, so its scale and digits survive.
                w.WriteElementString("v", MainNs, value);
            }
            else if (kind == Kind.Date && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                     && date >= FirstUnambiguousSerialDate)
            {
                w.WriteAttributeString("s", DateStyle.ToString(CultureInfo.InvariantCulture));
                w.WriteElementString("v", MainNs, (date.DayNumber - SerialEpoch.DayNumber).ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                if (style != 0)
                    w.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("t", "inlineStr");
                w.WriteStartElement("is", MainNs);
                w.WriteStartElement("t", MainNs);
                w.WriteAttributeString("xml", "space", null, "preserve");
                w.WriteString(XmlSafe(EscapeLiteralEscapes(value)));
                w.WriteEndElement();
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    /// <summary>
    /// A value is written as a number cell only when a spreadsheet holds it exactly (at most 15
    /// significant digits, below 10^15) and the import reader accepts it unchanged. Anything else is a
    /// text cell, so exporting never makes valid financial data unimportable or open to rounding.
    /// </summary>
    private static bool IsSpreadsheetExact(string value)
        => decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
           && ExchangeWorkbookReader.SignificantDigits(value) <= 15
           && Math.Abs(number) < 1_000_000_000_000_000m;

    private static void ContentTypes(XmlWriter w)
    {
        const string ns = "http://schemas.openxmlformats.org/package/2006/content-types";
        w.WriteStartElement("Types", ns);
        Default(w, ns, "rels", "application/vnd.openxmlformats-package.relationships+xml");
        Default(w, ns, "xml", "application/xml");
        Override(w, ns, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
        for (var i = 1; i <= 3; i++)
            Override(w, ns, $"/xl/worksheets/sheet{i}.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
        Override(w, ns, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
        w.WriteEndElement();

        static void Default(XmlWriter w, string ns, string extension, string type)
        {
            w.WriteStartElement("Default", ns);
            w.WriteAttributeString("Extension", extension);
            w.WriteAttributeString("ContentType", type);
            w.WriteEndElement();
        }

        static void Override(XmlWriter w, string ns, string part, string type)
        {
            w.WriteStartElement("Override", ns);
            w.WriteAttributeString("PartName", part);
            w.WriteAttributeString("ContentType", type);
            w.WriteEndElement();
        }
    }

    /// <summary>Style 0 is plain, style 1 a <c>yyyy-mm-dd</c> date, style 2 a bold header.</summary>
    private static void Styles(XmlWriter w)
    {
        w.WriteStartElement("styleSheet", MainNs);
        w.WriteStartElement("numFmts", MainNs);
        w.WriteAttributeString("count", "1");
        Element(w, "numFmt", ("numFmtId", "164"), ("formatCode", "yyyy-mm-dd"));
        w.WriteEndElement();
        w.WriteStartElement("fonts", MainNs);
        w.WriteAttributeString("count", "2");
        for (var bold = 0; bold < 2; bold++)
        {
            w.WriteStartElement("font", MainNs);
            if (bold == 1)
                Element(w, "b");
            Element(w, "sz", ("val", "11"));
            Element(w, "name", ("val", "Calibri"));
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("fills", MainNs);
        w.WriteAttributeString("count", "2");
        foreach (var pattern in new[] { "none", "gray125" })
        {
            w.WriteStartElement("fill", MainNs);
            Element(w, "patternFill", ("patternType", pattern));
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("borders", MainNs);
        w.WriteAttributeString("count", "1");
        w.WriteStartElement("border", MainNs);
        foreach (var side in new[] { "left", "right", "top", "bottom", "diagonal" })
            Element(w, side);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("cellStyleXfs", MainNs);
        w.WriteAttributeString("count", "1");
        Element(w, "xf", ("numFmtId", "0"), ("fontId", "0"), ("fillId", "0"), ("borderId", "0"));
        w.WriteEndElement();
        w.WriteStartElement("cellXfs", MainNs);
        w.WriteAttributeString("count", "3");
        Element(w, "xf", ("numFmtId", "0"), ("fontId", "0"), ("fillId", "0"), ("borderId", "0"), ("xfId", "0"));
        Element(w, "xf", ("numFmtId", "164"), ("fontId", "0"), ("fillId", "0"), ("borderId", "0"), ("xfId", "0"), ("applyNumberFormat", "1"));
        Element(w, "xf", ("numFmtId", "0"), ("fontId", "1"), ("fillId", "0"), ("borderId", "0"), ("xfId", "0"), ("applyFont", "1"));
        w.WriteEndElement();
        w.WriteStartElement("cellStyles", MainNs);
        w.WriteAttributeString("count", "1");
        Element(w, "cellStyle", ("name", "Normal"), ("xfId", "0"), ("builtinId", "0"));
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void Element(XmlWriter w, string name, params (string Name, string Value)[] attributes)
    {
        w.WriteStartElement(name, MainNs);
        foreach (var (attribute, value) in attributes)
            w.WriteAttributeString(attribute, value);
        w.WriteEndElement();
    }

    private static void Relationship(XmlWriter w, string id, string type, string target)
    {
        w.WriteStartElement("Relationship", PackageRelNs);
        w.WriteAttributeString("Id", id);
        w.WriteAttributeString("Type", type);
        w.WriteAttributeString("Target", target);
        w.WriteEndElement();
    }

    private static void Part(ZipArchive archive, string name, Action<XmlWriter> write)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = FixedEntryTime;
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false,
            NewLineHandling = NewLineHandling.Entitize
        });
        writer.WriteStartDocument(standalone: true);
        write(writer);
        writer.WriteEndDocument();
    }

    /// <summary>Sheet names are at most 31 characters and exclude <c>[]:*?/\</c>.</summary>
    private static string SheetName(string name)
    {
        var safe = new string(name.Where(c => c is not ('[' or ']' or ':' or '*' or '?' or '/' or '\\')).ToArray()).Trim();
        return safe.Length == 0 ? "data" : safe.Length > 31 ? safe[..31] : safe;
    }

    /// <summary>
    /// Text that already looks like a SpreadsheetML escape (<c>_x0041_</c>) is protected with
    /// <c>_x005F_</c>, so the reader (and any spreadsheet tool) decodes it back to the same text.
    /// </summary>
    private static string EscapeLiteralEscapes(string value)
        => value.Contains("_x", StringComparison.Ordinal) ? LiteralEscape().Replace(value, "_x005F_") : value;

    [GeneratedRegex("_(?=x[0-9A-Fa-f]{4}_)", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralEscape();

    public static bool IsXmlRepresentable(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                i++;
            else if (!XmlConvert.IsXmlChar(value[i]))
                return false;
        }
        return true;
    }

    /// <summary>
    /// For descriptive sheets only (column meanings, omitted-field notes): characters XML cannot carry
    /// become U+FFFD. Data cells are checked by <see cref="IsXmlRepresentable"/> and never altered.
    /// </summary>
    private static string XmlSafe(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                builder.Append(value, i, 2);
                i++;
            }
            else
            {
                builder.Append(XmlConvert.IsXmlChar(value[i]) ? value[i] : '\uFFFD');
            }
        }
        return builder.ToString();
    }
}
