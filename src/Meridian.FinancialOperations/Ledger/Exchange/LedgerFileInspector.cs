using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FileExchange;

namespace Meridian.FinancialOperations.Ledger.Exchange;

/// <summary>
/// Reads the header and first rows of a ledger file so its columns can be matched to a profile. It
/// proposes a column separator; it never proposes what a column means. <see cref="LedgerColumnSuggester"/>
/// does that separately, for an operator to confirm.
/// </summary>
public static class LedgerFileInspector
{
    public const int SampleRowCount = 5;
    private const int MaxSampleCellLength = 200;
    private static readonly char[] Delimiters = [',', ';', '\t', '|'];

    public static LedgerFileLayoutDto Inspect(InspectLedgerFileRequestDto request, int maxBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Delimiter is { } stated && (stated.Length != 1 || !Delimiters.Contains(stated[0])))
            throw new ArgumentException("The delimiter must be comma, semicolon, tab or pipe.");
        var content = LedgerFileContentDecoder.Decode(request.ContentBase64, maxBytes);
        var conventions = new ExchangeCellConventions("yyyy-MM-dd", CommaDecimal: false);
        var (delimiter, file) = (request.Delimiter is { } chosen ? [chosen[0]] : ExchangeWorkbookReader.IsWorkbook(content) ? [','] : Delimiters)
            .Select(candidate => (Delimiter: candidate, File: LedgerFileReader.Read(content, candidate, conventions, SampleRowCount, ct)))
            // The first candidate wins a tie, so a single-column file reads as comma-separated.
            .MaxBy(candidate => candidate.File.Records.Count == 0 ? 0 : candidate.File.Records[0].Cells.Count);
        var format = file.IsWorkbook ? nameof(ExchangeSourceFormat.Workbook) : nameof(ExchangeSourceFormat.DelimitedText);
        var separator = file.IsWorkbook ? null : delimiter.ToString();
        if (file.Failure is { } failure)
            return new(format, separator, [], [], [], failure.Message);
        return new(format, separator,
            file.Records[0].Cells.Select(cell => cell.Trim()).ToArray(),
            file.Records.Skip(1).Select(row => (IReadOnlyList<string>)row.Cells
                .Select(cell => cell.Length > MaxSampleCellLength ? cell[..MaxSampleCellLength] + "…" : cell).ToArray()).ToArray(),
            file.Notes);
    }
}

/// <summary>Decodes an uploaded ledger file, refusing an oversized one before it is decoded.</summary>
internal static class LedgerFileContentDecoder
{
    public static byte[] Decode(string? contentBase64, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(contentBase64))
            throw new ArgumentException("Attach the ledger file.");
        if (contentBase64.Length > (maxBytes / 3 + 1) * 4)
            throw new ArgumentException($"The file exceeds {maxBytes} bytes.");
        try
        {
            return Convert.FromBase64String(contentBase64);
        }
        catch (FormatException)
        {
            throw new ArgumentException("The file content is not valid base64.");
        }
    }
}
