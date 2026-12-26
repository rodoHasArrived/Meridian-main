using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using Meridian.Storage.Export;

namespace Meridian.Ui.Shared.Services;

internal sealed record ReportPackDocument(
    IReadOnlyList<KeyValuePair<string, string>> Rows,
    ReportBrandingThemeDto? Branding,
    Func<IReadOnlyList<XlsxWorksheet>> CreateWorksheets);

/// <summary>Renders compatibility documents only. This catalog cannot declare or release a certified artifact.</summary>
internal sealed record ReportPackFormatWriter(ReportingDocumentFormat Format, Func<ReportPackDocument, byte[]> Render)
{
    private static readonly ReportPackFormatWriter Json = new(ReportingDocumentFormat.Json,
        static document => JsonSerializer.SerializeToUtf8Bytes(document.Rows.ToDictionary(static row => row.Key, static row => row.Value)));
    private static readonly ReportPackFormatWriter Csv = new(ReportingDocumentFormat.Csv,
        static document => BuildDeliveryArtifactCsv(document.Rows));
    private static readonly ReportPackFormatWriter Xlsx = new(ReportingDocumentFormat.Workbook,
        static document => XlsxWorkbookWriter.CreateWorkbook(document.CreateWorksheets()));
    private static readonly ReportPackFormatWriter Html = new(ReportingDocumentFormat.Html,
        static document => BuildDeliveryArtifactHtml(document.Rows, document.Branding));
    private static readonly ReportPackFormatWriter Pdf = new(ReportingDocumentFormat.Pdf,
        static document => BuildDeliveryArtifactPdf(document.Rows, document.Branding));

    internal static ReportPackFormatWriter Resolve(GovernanceReportArtifactFormatDto format) => format switch
    {
        GovernanceReportArtifactFormatDto.Json => Json,
        GovernanceReportArtifactFormatDto.Csv => Csv,
        GovernanceReportArtifactFormatDto.Xlsx => Xlsx,
        GovernanceReportArtifactFormatDto.Html => Html,
        GovernanceReportArtifactFormatDto.Pdf => Pdf,
        _ => throw new ArgumentException($"Unsupported report-pack artifact format '{format}'.", nameof(format))
    };

    private static byte[] BuildDeliveryArtifactCsv(IReadOnlyList<KeyValuePair<string, string>> rows)
    {
        var builder = new StringBuilder();
        AppendCsvRow(builder, ["field", "value"]);
        foreach (var row in rows)
        {
            AppendCsvRow(builder, [row.Key, row.Value]);
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static void AppendCsvRow(StringBuilder builder, IEnumerable<string?> values)
    {
        var first = true;
        foreach (var value in values)
        {
            if (!first)
            {
                builder.Append(',');
            }

            builder.Append(EscapeCsvValue(value));
            first = false;
        }

        builder.AppendLine();
    }

    private static string EscapeCsvValue(string? value)
        => Meridian.Storage.Export.SpreadsheetFormulaGuard.EscapeCsvCell(value);

    private static byte[] BuildDeliveryArtifactHtml(
        IReadOnlyList<KeyValuePair<string, string>> rows,
        ReportBrandingThemeDto? brandingTheme)
    {
        var primaryColor = NormalizeHtmlColor(brandingTheme?.PrimaryColor, "#1F4E79");
        var accentColor = NormalizeHtmlColor(brandingTheme?.AccentColor, "#2F9E8F");
        var textColor = NormalizeHtmlColor(brandingTheme?.TextColor, "#111827");
        var backgroundColor = NormalizeHtmlColor(brandingTheme?.BackgroundColor, "#FFFFFF");
        var firmName = string.IsNullOrWhiteSpace(brandingTheme?.FirmName)
            ? "Meridian"
            : brandingTheme.FirmName.Trim();
        var builder = new StringBuilder();
        builder.AppendLine("<!doctype html>");
        builder.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\"><title>Report Pack Delivery Artifact</title>");
        builder.Append("<style>:root{color:")
            .Append(textColor)
            .Append(";background:")
            .Append(backgroundColor)
            .Append("}body{font-family:Arial,sans-serif;margin:0;background:")
            .Append(backgroundColor)
            .Append(";color:")
            .Append(textColor)
            .Append("}.brand-header{border-top:8px solid ")
            .Append(primaryColor)
            .Append(";padding:24px 32px 18px}.brand-kicker{color:")
            .Append(accentColor)
            .Append(";font-size:12px;text-transform:uppercase;letter-spacing:.12em}.brand-footer{border-top:2px solid ")
            .Append(accentColor)
            .Append(";margin:24px 32px 0;padding:12px 0 24px;font-size:12px}table{border-collapse:collapse;margin:0 32px 24px;width:calc(100% - 64px)}th{background:")
            .Append(primaryColor)
            .Append(";color:")
            .Append(backgroundColor)
            .Append("}td,th{border:1px solid #d0d5dd;padding:8px;text-align:left;vertical-align:top}</style></head><body>");
        builder.Append("<header class=\"brand-header\"><div class=\"brand-kicker\">")
            .Append(EscapeHtml(firmName))
            .Append("</div><h1>Report Pack Delivery Artifact</h1>");
        if (!string.IsNullOrWhiteSpace(brandingTheme?.LogoUri))
        {
            builder.Append("<p>Logo: ")
                .Append(EscapeHtml(brandingTheme.LogoUri.Trim()))
                .Append("</p>");
        }

        builder.AppendLine("</header>");
        builder.AppendLine("<table><thead><tr><th>Field</th><th>Value</th></tr></thead><tbody>");
        foreach (var row in rows)
        {
            builder.Append("<tr><td>")
                .Append(EscapeHtml(row.Key))
                .Append("</td><td>")
                .Append(EscapeHtml(row.Value))
                .AppendLine("</td></tr>");
        }

        builder.AppendLine("</tbody></table>");
        if (!string.IsNullOrWhiteSpace(brandingTheme?.FooterText) || !string.IsNullOrWhiteSpace(brandingTheme?.Disclaimer))
        {
            builder.Append("<footer class=\"brand-footer\">");
            if (!string.IsNullOrWhiteSpace(brandingTheme.FooterText))
            {
                builder.Append("<div>")
                    .Append(EscapeHtml(brandingTheme.FooterText.Trim()))
                    .Append("</div>");
            }

            if (!string.IsNullOrWhiteSpace(brandingTheme.Disclaimer))
            {
                builder.Append("<div>")
                    .Append(EscapeHtml(brandingTheme.Disclaimer.Trim()))
                    .Append("</div>");
            }

            builder.AppendLine("</footer>");
        }

        builder.AppendLine("</body></html>");
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static string NormalizeHtmlColor(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var normalized = value.Trim();
        return normalized.Length == 7
               && normalized[0] == '#'
               && normalized.Skip(1).All(Uri.IsHexDigit)
            ? normalized
            : fallback;
    }

    private static string EscapeHtml(string value) =>
        value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private const int RowsPerPage = 40;

    private static byte[] BuildDeliveryArtifactPdf(
        IReadOnlyList<KeyValuePair<string, string>> rows,
        ReportBrandingThemeDto? brandingTheme)
    {
        if (rows.Count <= RowsPerPage)
            return RenderSinglePage(rows, brandingTheme);

        var pages = rows
            .SelectMany(static row => ReportPdfWriter.WrapPdfLine($"{row.Key}: {row.Value}"))
            .Chunk(RowsPerPage)
            .Select(lines => BuildPageStream(lines, brandingTheme))
            .ToArray();
        return ReportPdfWriter.RenderPages(pages);
    }

    // Before pagination the compatibility writer kept the first page only. The reader
    // can return this rendering solely when the retained size and digest match it.
    internal static byte[] RenderLegacyPdf(ReportPackDocument document, string newLine) =>
        RenderSinglePage(document.Rows.Take(RowsPerPage), document.Branding, newLine);

    private static byte[] RenderSinglePage(
        IEnumerable<KeyValuePair<string, string>> rows,
        ReportBrandingThemeDto? brandingTheme, string? newLine = null)
    {
        var stream = BuildPageStream(rows.Select(static row => $"{row.Key}: {row.Value}"), brandingTheme);
        if (newLine is not null && newLine != Environment.NewLine)
            stream = stream.ReplaceLineEndings(newLine);
        return BuildSinglePagePdf(stream, newLine ?? Environment.NewLine);
    }

    private static string BuildPageStream(IEnumerable<string> lines, ReportBrandingThemeDto? brandingTheme)
    {
        var content = new StringBuilder();
        var (red, green, blue) = NormalizePdfColor(brandingTheme?.PrimaryColor);
        content.AppendLine($"{red} {green} {blue} rg");
        content.AppendLine("72 742 468 34 re f");
        content.AppendLine("BT");
        content.AppendLine("/F1 12 Tf");
        content.AppendLine("1 1 1 rg");
        content.AppendLine("1 0 0 1 84 764 Tm");
        content.AppendLine($"({ReportPdfWriter.EscapePdf(string.IsNullOrWhiteSpace(brandingTheme?.FirmName) ? "Meridian" : brandingTheme.FirmName.Trim())}) Tj");
        content.AppendLine("0 0 0 rg");
        content.AppendLine("/F1 10 Tf");
        var y = 724;
        foreach (var line in lines)
        {
            content.AppendLine($"1 0 0 1 72 {y} Tm");
            content.AppendLine($"({ReportPdfWriter.EscapePdf(line)}) Tj");
            y -= 14;
        }

        if (!string.IsNullOrWhiteSpace(brandingTheme?.FooterText))
        {
            content.AppendLine("1 0 0 1 72 42 Tm");
            content.AppendLine($"({ReportPdfWriter.EscapePdf(brandingTheme.FooterText.Trim())}) Tj");
        }

        if (!string.IsNullOrWhiteSpace(brandingTheme?.Disclaimer))
        {
            content.AppendLine("1 0 0 1 72 28 Tm");
            content.AppendLine($"({ReportPdfWriter.EscapePdf(brandingTheme.Disclaimer.Trim())}) Tj");
        }

        content.AppendLine("ET");
        return content.ToString();
    }

    private static (string Red, string Green, string Blue) NormalizePdfColor(string? value)
    {
        var normalized = NormalizeHtmlColor(value, "#1F4E79");
        var red = Convert.ToInt32(normalized.Substring(1, 2), 16) / 255m;
        var green = Convert.ToInt32(normalized.Substring(3, 2), 16) / 255m;
        var blue = Convert.ToInt32(normalized.Substring(5, 2), 16) / 255m;
        return (
            red.ToString("0.###", CultureInfo.InvariantCulture),
            green.ToString("0.###", CultureInfo.InvariantCulture),
            blue.ToString("0.###", CultureInfo.InvariantCulture));
    }

    private static byte[] BuildSinglePagePdf(string contentStream, string newLine)
    {
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(contentStream)} >>\nstream\n{contentStream}\nendstream"
        };

        using var builder = new StringWriter(CultureInfo.InvariantCulture) { NewLine = newLine };
        var offsets = new List<int>(objects.Length + 1) { 0 };
        builder.WriteLine("%PDF-1.4");
        for (var index = 0; index < objects.Length; index++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(builder.ToString()));
            builder.WriteLine($"{index + 1} 0 obj");
            builder.WriteLine(objects[index]);
            builder.WriteLine("endobj");
        }

        var xrefOffset = Encoding.ASCII.GetByteCount(builder.ToString());
        builder.WriteLine("xref");
        builder.WriteLine($"0 {objects.Length + 1}");
        builder.WriteLine("0000000000 65535 f ");
        foreach (var offset in offsets.Skip(1))
        {
            builder.WriteLine($"{offset:0000000000} 00000 n ");
        }

        builder.WriteLine("trailer");
        builder.WriteLine($"<< /Size {objects.Length + 1} /Root 1 0 R >>");
        builder.WriteLine("startxref");
        builder.WriteLine(xrefOffset.ToString(CultureInfo.InvariantCulture));
        builder.WriteLine("%%EOF");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }
}
