using System.IO.Compression;
using System.Security;
using System.Text;

namespace Meridian.Tests.FinancialOperations.Exchange;

/// <summary>
/// Builds the raw parts of a small .xlsx as a general ledger would export it: text as inline strings,
/// amounts as number cells, dates as serials with a date style, and formulas with a cached result.
/// Written by hand rather than with Meridian's own writer, so the reader is not tested against itself.
/// </summary>
internal static class LedgerWorkbookFixture
{
    public static string Text(string value) => $"t=\"inlineStr\"><is><t>{SecurityElement.Escape(value)}</t></is>";

    public static string Number(string literal) => $"><v>{literal}</v>";

    /// <summary>A serial in the 1900 date system. 2026-03-31 is 46112: 2026-01-01 is 46023, and 31 March is 89 days later.</summary>
    public static string Date(string serial) => $"s=\"1\"><v>{serial}</v>";

    /// <summary>A number shown with six digits: a stored 123 is displayed as 000123.</summary>
    public static string ZeroPadded(string literal) => $"s=\"2\"><v>{literal}</v>";

    /// <summary>A number shown with a thousands separator.</summary>
    public static string Grouped(string literal) => $"s=\"3\"><v>{literal}</v>";

    public static string Formula(string formula, string cached) => $"><f>{SecurityElement.Escape(formula)}</f><v>{cached}</v>";

    public const string Blank = "></c>";

    public static byte[] Workbook(params string[][] rows)
    {
        var sheet = new StringBuilder("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (var row = 0; row < rows.Length; row++)
        {
            sheet.Append($"<row r=\"{row + 1}\">");
            for (var column = 0; column < rows[row].Length; column++)
            {
                if (rows[row][column] != Blank)
                    sheet.Append($"<c r=\"{(char)('A' + column)}{row + 1}\" {rows[row][column]}</c>");
            }
            sheet.Append("</row>");
        }
        sheet.Append("</sheetData></worksheet>");

        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "xl/workbook.xml",
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Journal export\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Write(archive, "xl/_rels/workbook.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Write(archive, "xl/styles.xml",
                "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"000000\"/></numFmts><cellXfs count=\"4\"><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/><xf numFmtId=\"164\"/><xf numFmtId=\"3\"/></cellXfs></styleSheet>");
            Write(archive, "xl/worksheets/sheet1.xml", sheet.ToString());
        }
        return output.ToArray();
    }

    private static void Write(ZipArchive archive, string name, string content)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(Encoding.UTF8.GetBytes(content));
    }
}
