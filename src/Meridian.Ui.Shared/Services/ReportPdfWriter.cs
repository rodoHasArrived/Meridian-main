using System.Globalization;
using System.Text;

namespace Meridian.Ui.Shared.Services;

/// <summary>Writes deterministic PDF objects and page references for both delivery paths.</summary>
internal static class ReportPdfWriter
{
    private const int PdfCharactersPerLine = 86;

    internal static byte[] RenderPages(string[] pageStreams)
    {
        const int catalogObjectId = 1;
        const int pagesObjectId = 2;
        const int fontObjectId = 3;
        var objects = new List<string>(3 + (pageStreams.Length * 2))
        {
            $"<< /Type /Catalog /Pages {pagesObjectId} 0 R >>",
            string.Empty,
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
        };
        var pageObjectIds = new List<int>(pageStreams.Length);
        foreach (var stream in pageStreams)
        {
            var pageObjectId = objects.Count + 1;
            var contentObjectId = pageObjectId + 1;
            pageObjectIds.Add(pageObjectId);
            objects.Add(
                $"<< /Type /Page /Parent {pagesObjectId} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {fontObjectId} 0 R >> >> /Contents {contentObjectId} 0 R >>");
            objects.Add(
                $"<< /Length {Encoding.ASCII.GetByteCount(stream).ToString(CultureInfo.InvariantCulture)} >>\nstream\n{stream}endstream");
        }

        objects[pagesObjectId - 1] =
            $"<< /Type /Pages /Kids [{string.Join(" ", pageObjectIds.Select(static id => $"{id} 0 R"))}] /Count {pageStreams.Length.ToString(CultureInfo.InvariantCulture)} >>";
        using var output = new MemoryStream();
        WriteAscii(output, "%PDF-1.4\n%Meridian\n");
        var offsets = new List<long> { 0 };
        for (var index = 0; index < objects.Count; index++)
        {
            offsets.Add(output.Position);
            WriteAscii(output, $"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }
        var xref = output.Position;
        WriteAscii(output, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1))
        {
            WriteAscii(output, $"{offset.ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");
        }
        WriteAscii(output,
            $"trailer\n<< /Size {objects.Count + 1} /Root {catalogObjectId} 0 R >>\nstartxref\n{xref.ToString(CultureInfo.InvariantCulture)}\n%%EOF\n");
        return output.ToArray();
    }

    internal static IEnumerable<string> WrapPdfLine(string value)
    {
        var normalized = string.Concat(value.Select(static character =>
            char.IsControl(character) ? ' ' : character)).Trim();
        if (normalized.Length == 0)
        {
            yield return string.Empty;
            yield break;
        }

        var continuation = false;
        while (normalized.Length > 0)
        {
            var prefix = continuation ? "  " : string.Empty;
            var capacity = PdfCharactersPerLine - prefix.Length;
            if (normalized.Length <= capacity)
            {
                yield return prefix + normalized;
                yield break;
            }

            var split = normalized.LastIndexOf(' ', capacity - 1, capacity);
            if (split <= 0)
            {
                split = capacity;
                if (char.IsHighSurrogate(normalized[split - 1])
                    && split < normalized.Length
                    && char.IsLowSurrogate(normalized[split]))
                {
                    split--;
                }
            }

            yield return prefix + normalized[..split].TrimEnd();
            normalized = normalized[split..].TrimStart();
            continuation = true;
        }
    }

    internal static string EscapePdf(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);

    private static void WriteAscii(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        stream.Write(bytes, 0, bytes.Length);
    }
}
