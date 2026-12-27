using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>Deterministic PDF and workbook rendering for hosts without a primary document renderer.</summary>
internal static class CertifiedDocumentFallback
{
    private const int PdfLinesPerPage = 48;

    internal static byte[] RenderPdf(ReportingOutputManifest manifest)
    {
        var textLines = new List<string>
        {
            "Meridian governed report",
            $"Run: {manifest.RunId}",
            $"Template: {manifest.ResolvedTemplate!.Name} v{manifest.ResolvedTemplate.Version.ToString(CultureInfo.InvariantCulture)}",
            $"As of: {manifest.AsOfDate:yyyy-MM-dd}",
            $"Source checkpoint: {manifest.AuthoritativeSource!.CheckpointId}",
            $"Snapshot: {manifest.CertifiedSnapshot!.SnapshotId}",
            $"Certified ledger rows: {manifest.CertifiedDatasetRows.Length.ToString(CultureInfo.InvariantCulture)}",
            $"Certified row hash: {DeterministicReportingCertifiedArtifactProducer.ComputeCertifiedRowsHash(manifest.CertifiedDatasetRows)}"
        };
        var canRenderAccountSummary = manifest.CertifiedDatasetRows.Length > 0
            && manifest.CertifiedDatasetRows.All(static row =>
                row.ContainsKey("account")
                && row.ContainsKey("debit")
                && row.ContainsKey("credit")
                && row.ContainsKey("netAmount"));
        var accountSummaries = canRenderAccountSummary
            ? manifest.CertifiedDatasetRows
                .Select((row, index) => new
                {
                    Account = row["account"],
                    Debit = ReadRequiredDecimal(row, "debit", index),
                    Credit = ReadRequiredDecimal(row, "credit", index),
                    Net = ReadRequiredDecimal(row, "netAmount", index)
                })
                .GroupBy(static row => row.Account, StringComparer.Ordinal)
                .OrderBy(static group => group.Key, StringComparer.Ordinal)
                .Select(group => new
                {
                    Account = group.Key,
                    Debit = group.Sum(static row => row.Debit),
                    Credit = group.Sum(static row => row.Credit),
                    Net = group.Sum(static row => row.Net)
                })
                .ToArray()
            : [];
        if (accountSummaries.Length > 0)
        {
            textLines.Add("Account totals (debit / credit / net)");
            textLines.AddRange(accountSummaries.Select(summary =>
                $"{summary.Account}: {summary.Debit.ToString("G29", CultureInfo.InvariantCulture)} / {summary.Credit.ToString("G29", CultureInfo.InvariantCulture)} / {summary.Net.ToString("G29", CultureInfo.InvariantCulture)}"));
        }
        else
        {
            foreach (var row in manifest.CertifiedDatasetRows)
            {
                textLines.Add(string.Join(
                    "; ",
                    row.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                        .Select(static pair => $"{pair.Key}={pair.Value}")));
            }
        }

        // A substituted primary document is not a warning-only outcome: it would certify different
        // text than the source. Fail before byte production so the coordinator retains a Failed
        // execution with the recovery guidance below instead of a superficially successful PDF.
        EnsurePdfTextCanBeRenderedWithoutLoss(textLines);
        var wrappedLines = textLines.SelectMany(ReportPdfWriter.WrapPdfLine).ToArray();
        var pageStreams = wrappedLines
            .Chunk(PdfLinesPerPage)
            .Select(RenderPdfPage)
            .ToArray();
        if (pageStreams.Length == 0)
        {
            pageStreams = [RenderPdfPage([])];
        }

        return ReportPdfWriter.RenderPages(pageStreams);
    }

    private static void EnsurePdfTextCanBeRenderedWithoutLoss(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            foreach (var rune in line.EnumerateRunes())
            {
                if (rune.Value is >= 0x20 and <= 0x7E)
                {
                    continue;
                }

                throw new ReportingGovernanceException(
                    $"PDF artifact rendering is blocked because certified report text contains Unicode scalar U+{rune.Value:X4}, which is outside the producer's deterministic ASCII Helvetica font mapping. No lossy PDF bytes were emitted or retained. Choose XLSX, CSV, or Evidence Vault output to preserve the source text, or configure an embedded Unicode PDF font before retrying.");
            }
        }
    }

    private static string RenderPdfPage(IEnumerable<string> lines)
    {
        var content = new StringBuilder("BT /F1 10 Tf 48 744 Td 14 TL\n");
        foreach (var line in lines)
        {
            content.Append('(').Append(ReportPdfWriter.EscapePdf(line)).Append(") Tj T*\n");
        }

        return content.Append("ET\n").ToString();
    }

    internal static byte[] RenderXlsx(ReportingOutputManifest manifest)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            AddZipEntry(archive, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            AddZipEntry(archive, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            AddZipEntry(archive, "xl/workbook.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Report\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            AddZipEntry(archive, "xl/_rels/workbook.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            var sheet = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            var columns = DeterministicReportingCertifiedArtifactProducer.ResolveCertifiedColumns(manifest.CertifiedDatasetRows);
            if (columns.Length == 0)
            {
                var metadata = new[]
                {
                    ("Run", manifest.RunId),
                    ("Template", $"{manifest.ResolvedTemplate!.Name} v{manifest.ResolvedTemplate.Version.ToString(CultureInfo.InvariantCulture)}"),
                    ("As of", manifest.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    ("Source checkpoint", manifest.AuthoritativeSource!.CheckpointId),
                    ("Snapshot", manifest.CertifiedSnapshot!.SnapshotId)
                };
                for (var index = 0; index < metadata.Length; index++)
                {
                    AppendXlsxRow(sheet, index + 1, [metadata[index].Item1, metadata[index].Item2]);
                }
            }
            else
            {
                AppendXlsxRow(sheet, 1, columns);
                var rowNumber = 2;
                foreach (var row in manifest.CertifiedDatasetRows)
                {
                    AppendXlsxRow(
                        sheet,
                        rowNumber++,
                        columns.Select(column => row.TryGetValue(column, out var value) ? value : string.Empty).ToArray());
                }
            }
            sheet.Append("</sheetData></worksheet>");
            AddZipEntry(archive, "xl/worksheets/sheet1.xml", sheet.ToString());
        }
        return output.ToArray();
    }

    private static void AddZipEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        var bytes = Utf8(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void AppendXlsxRow(
        StringBuilder sheet,
        int rowNumber,
        IReadOnlyList<string> values)
    {
        sheet.Append("<row r=\"").Append(rowNumber).Append("\">");
        for (var index = 0; index < values.Count; index++)
        {
            var cell = $"{ToExcelColumnName(index + 1)}{rowNumber.ToString(CultureInfo.InvariantCulture)}";
            sheet.Append("<c r=\"").Append(cell)
                .Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">")
                .Append(EscapeXml(values[index]))
                .Append("</t></is></c>");
        }
        sheet.Append("</row>");
    }

    private static string ToExcelColumnName(int ordinal)
    {
        var builder = new StringBuilder();
        var value = ordinal;
        while (value > 0)
        {
            value--;
            builder.Insert(0, (char)('A' + value % 26));
            value /= 26;
        }
        return builder.ToString();
    }

    private static decimal ReadRequiredDecimal(
        IReadOnlyDictionary<string, string> row,
        string key,
        int zeroBasedRowIndex)
    {
        if (row.TryGetValue(key, out var value)
            && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new ReportingGovernanceException(
            $"Certified ledger row {(zeroBasedRowIndex + 1).ToString(CultureInfo.InvariantCulture)} has an invalid '{key}' value. " +
            "PDF account totals were not produced because invalid certified numeric data cannot be coerced to zero. " +
            "Correct and recertify the authoritative dataset, then retry artifact production.");
    }

    private static string EscapeXml(string value)
    {
        var sanitized = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (IsXml10Character(rune.Value))
            {
                sanitized.Append(rune.ToString());
            }
        }

        return System.Security.SecurityElement.Escape(sanitized.ToString()) ?? string.Empty;
    }

    private static bool IsXml10Character(int scalar) =>
        scalar is 0x9 or 0xA or 0xD
        || scalar is >= 0x20 and <= 0xD7FF
        || scalar is >= 0xE000 and <= 0xFFFD
        || scalar is >= 0x10000 and <= 0x10FFFF;

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
}
