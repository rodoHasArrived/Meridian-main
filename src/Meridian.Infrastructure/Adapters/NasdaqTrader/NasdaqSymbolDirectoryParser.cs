using System.Globalization;
using System.Text.RegularExpressions;

namespace Meridian.Infrastructure.Adapters.NasdaqTrader;

/// <summary>The two public Nasdaq Trader symbol-directory files.</summary>
public enum NasdaqSymbolDirectoryFile
{
    /// <summary><c>nasdaqlisted.txt</c>: Nasdaq-listed securities.</summary>
    NasdaqListed,

    /// <summary><c>otherlisted.txt</c>: NYSE, NYSE American, NYSE Arca, Cboe, IEX and other listings.</summary>
    OtherListed
}

/// <summary>
/// One row of a Nasdaq Trader symbol directory. Every source symbol form is kept so the
/// Security Master can record them as aliases of one security.
/// </summary>
/// <param name="Symbol">The symbol Meridian should use as the listing ticker.</param>
/// <param name="SecurityName">The directory's security name.</param>
/// <param name="ListingExchangeCode">The directory's listing-exchange code (<c>Q</c>, <c>N</c>, <c>A</c>, <c>P</c>, ...).</param>
/// <param name="ListingMic">ISO 10383 MIC for the listing exchange when the code is known; otherwise null.</param>
/// <param name="NasdaqSymbol">Nasdaq Integrated symbol (both files).</param>
/// <param name="ActSymbol">FINRA ACT symbol (<c>otherlisted.txt</c> only).</param>
/// <param name="CqsSymbol">CQS symbol (<c>otherlisted.txt</c> only).</param>
/// <param name="IsEtf">The directory's ETF flag.</param>
/// <param name="IsTestIssue">The directory's test-issue flag.</param>
/// <param name="RoundLotSize">Round-lot size when present.</param>
/// <param name="FinancialStatus">Nasdaq financial-status code (<c>nasdaqlisted.txt</c> only).</param>
/// <param name="RawLine">The source line, for evidence.</param>
public sealed record NasdaqSymbolDirectoryRecord(
    string Symbol,
    string SecurityName,
    string ListingExchangeCode,
    string? ListingMic,
    string? NasdaqSymbol,
    string? ActSymbol,
    string? CqsSymbol,
    bool IsEtf,
    bool IsTestIssue,
    int? RoundLotSize,
    string? FinancialStatus,
    string RawLine);

/// <summary>A parsed symbol-directory file.</summary>
/// <param name="File">Which directory file was parsed.</param>
/// <param name="FileCreatedAtUtc">The trailer's <c>File Creation Time</c> converted from US Eastern time, when present.</param>
/// <param name="Records">The security rows.</param>
/// <param name="MalformedLineCount">Rows that could not be read and were skipped.</param>
public sealed record NasdaqSymbolDirectory(
    NasdaqSymbolDirectoryFile File,
    DateTimeOffset? FileCreatedAtUtc,
    IReadOnlyList<NasdaqSymbolDirectoryRecord> Records,
    int MalformedLineCount);

/// <summary>
/// Parses the pipe-delimited Nasdaq Trader symbol-directory files documented at
/// https://www.nasdaqtrader.com/trader.aspx?id=symboldirdefs. These files are reference
/// data: they identify listed securities and their source symbology, not quotes or trades.
/// </summary>
public static partial class NasdaqSymbolDirectoryParser
{
    /// <summary>Parses a full directory file.</summary>
    /// <exception cref="InvalidDataException">The header is missing or lacks a required column.</exception>
    public static NasdaqSymbolDirectory Parse(string content, NasdaqSymbolDirectoryFile file)
    {
        ArgumentNullException.ThrowIfNull(content);

        using var reader = new StringReader(content);
        var headerLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine))
            throw new InvalidDataException($"The Nasdaq {file} symbol directory is empty.");

        var columns = new Columns(headerLine.Split('|').Select(static h => h.Trim()).ToArray(), file);
        var records = new List<NasdaqSymbolDirectoryRecord>();
        DateTimeOffset? createdAt = null;
        var malformed = 0;

        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (line.StartsWith("File Creation Time", StringComparison.OrdinalIgnoreCase))
            {
                createdAt = ParseFileCreationTime(line);
                continue;
            }

            var fields = line.Split('|');
            var record = columns.Read(fields, line);
            if (record is null)
                malformed++;
            else
                records.Add(record);
        }

        return new NasdaqSymbolDirectory(file, createdAt, records, malformed);
    }

    /// <summary>
    /// Maps a directory listing-exchange code to an ISO 10383 MIC. Codes Nasdaq has not
    /// documented, or that Meridian has not mapped, return null and keep the raw code.
    /// </summary>
    public static string? MapListingExchangeToMic(string? code) => code?.Trim().ToUpperInvariant() switch
    {
        "Q" => "XNAS",
        "N" => "XNYS",
        "A" => "XASE",
        "P" => "ARCX",
        "Z" => "BATS",
        "V" => "IEXG",
        _ => null
    };

    /// <summary>Parses the trailer's <c>File Creation Time: MMddyyyyHH:mm</c>, stated in US Eastern time.</summary>
    internal static DateTimeOffset? ParseFileCreationTime(string line)
    {
        var match = FileCreationTime().Match(line);
        if (!match.Success ||
            !DateTime.TryParseExact(match.Groups["value"].Value, "MMddyyyyHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var eastern))
        {
            return null;
        }

        var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(eastern, DateTimeKind.Unspecified), UsEastern.Value);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    private static readonly Lazy<TimeZoneInfo> UsEastern = new(static () =>
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
                return zone;
        }

        throw new TimeZoneNotFoundException("Neither America/New_York nor Eastern Standard Time is available.");
    });

    [GeneratedRegex(@"File Creation Time:\s*(?<value>\d{10}:\d{2})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FileCreationTime();

    private sealed class Columns
    {
        private readonly NasdaqSymbolDirectoryFile _file;
        private readonly Dictionary<string, int> _index;
        private readonly int _symbol;
        private readonly int _name;

        public Columns(string[] headers, NasdaqSymbolDirectoryFile file)
        {
            _file = file;
            _index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < headers.Length; i++)
                _index.TryAdd(headers[i], i);

            _symbol = Require(file == NasdaqSymbolDirectoryFile.NasdaqListed ? "Symbol" : "ACT Symbol");
            _name = Require("Security Name");
            if (file == NasdaqSymbolDirectoryFile.OtherListed)
                Require("Exchange");
        }

        public NasdaqSymbolDirectoryRecord? Read(string[] fields, string line)
        {
            var primary = Field(fields, _symbol);
            var name = Field(fields, _name);
            if (primary is null || name is null)
                return null;

            var isEtf = IsYes(Field(fields, "ETF"));
            var isTest = IsYes(Field(fields, "Test Issue"));
            var roundLot = int.TryParse(Field(fields, "Round Lot Size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lot) ? lot : (int?)null;

            if (_file == NasdaqSymbolDirectoryFile.NasdaqListed)
            {
                return new NasdaqSymbolDirectoryRecord(
                    Symbol: primary,
                    SecurityName: name,
                    ListingExchangeCode: "Q",
                    ListingMic: "XNAS",
                    NasdaqSymbol: primary,
                    ActSymbol: null,
                    CqsSymbol: null,
                    IsEtf: isEtf,
                    IsTestIssue: isTest,
                    RoundLotSize: roundLot,
                    FinancialStatus: Field(fields, "Financial Status"),
                    RawLine: line);
            }

            var exchange = Field(fields, "Exchange");
            if (exchange is null)
                return null;

            var nasdaqSymbol = Field(fields, "NASDAQ Symbol");
            return new NasdaqSymbolDirectoryRecord(
                Symbol: nasdaqSymbol ?? primary,
                SecurityName: name,
                ListingExchangeCode: exchange.ToUpperInvariant(),
                ListingMic: MapListingExchangeToMic(exchange),
                NasdaqSymbol: nasdaqSymbol,
                ActSymbol: primary,
                CqsSymbol: Field(fields, "CQS Symbol"),
                IsEtf: isEtf,
                IsTestIssue: isTest,
                RoundLotSize: roundLot,
                FinancialStatus: null,
                RawLine: line);
        }

        private int Require(string header)
            => _index.TryGetValue(header, out var position)
                ? position
                : throw new InvalidDataException($"The Nasdaq {_file} symbol directory has no '{header}' column.");

        private string? Field(string[] fields, string header)
            => _index.TryGetValue(header, out var position) ? Field(fields, position) : null;

        private static string? Field(string[] fields, int position)
        {
            if (position >= fields.Length)
                return null;
            var value = fields[position].Trim();
            return value.Length == 0 ? null : value;
        }

        private static bool IsYes(string? value) => string.Equals(value, "Y", StringComparison.OrdinalIgnoreCase);
    }
}
