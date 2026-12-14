using System.Globalization;
using System.Net;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Infrastructure.Adapters.Ecb;

/// <summary>
/// Reads the European Central Bank's euro foreign exchange reference rates from the ECB Data Portal
/// (dataflow <c>EXR</c>, daily spot series <c>D.{currency}.EUR.SP00.A</c>). Every fixing is the
/// number of units of the quote currency for one euro, set once per TARGET business day. The service
/// needs no credential.
/// </summary>
/// <remarks>
/// Only rows the ECB marks as a normal value are fixings. A row with no value, or with any other
/// observation status, is counted as excluded and never becomes a rate. A day with no row has no
/// fixing; nothing is carried into it.
/// </remarks>
public sealed class EcbReferenceFxSource : IReferenceFxFixingSource
{
    public const string SourceName = "ecb";
    public const string HttpClientName = "ecb-reference-fx";
    public const string BaseAddress = "https://data-api.ecb.europa.eu/service/data/";

    /// <summary>Longest window one request may cover.</summary>
    public const int MaxWindowDays = 366;

    private const int MaxCurrencies = 40;

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;

    public EcbReferenceFxSource(HttpClient httpClient, TimeProvider? clock = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _clock = clock ?? TimeProvider.System;
    }

    public string Name => SourceName;

    public string DisplayName => "European Central Bank euro reference rates";

    public string BaseCurrency => "EUR";

    public async Task<ReferenceFxFixingBatch> GetFixingsAsync(
        IReadOnlyCollection<string> quoteCurrencies, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(quoteCurrencies);
        if (from == default || to < from)
            throw new ArgumentException("A reference rate request needs a start date on or before its end date.");
        if (to.DayNumber - from.DayNumber > MaxWindowDays)
            throw new ArgumentException($"Request at most {MaxWindowDays} days of reference rates at a time.");
        var currencies = quoteCurrencies
            .Select(static code => code?.Trim().ToUpperInvariant() ?? string.Empty)
            .Where(code => !string.Equals(code, BaseCurrency, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        // The codes are placed in the request path, so only plain three-letter codes are accepted.
        if (currencies.Length is 0 or > MaxCurrencies || currencies.Any(static code => code.Length != 3 || !code.All(static c => c is >= 'A' and <= 'Z')))
            throw new ArgumentException($"Name between one and {MaxCurrencies} three-letter currency codes other than {BaseCurrency}.");

        var url = string.Create(CultureInfo.InvariantCulture,
            $"EXR/D.{string.Join('+', currencies)}.EUR.SP00.A?startPeriod={from:yyyy-MM-dd}&endPeriod={to:yyyy-MM-dd}&format=csvdata");
        using var response = await _http.GetAsync(new Uri(new Uri(BaseAddress), url), ct).ConfigureAwait(false);
        var retrievedAt = _clock.GetUtcNow();
        // The portal answers 404 when no series matches the key at all (a currency it does not fix).
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new(SourceName, BaseCurrency, from, to, [], 0, retrievedAt, Sha256Digest.ComputeUtf8(string.Empty));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"The ECB Data Portal returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var digest = Sha256Digest.ComputeUtf8(content);
        // A window with no fixing (for example a weekend) is an empty body, not an error.
        if (string.IsNullOrWhiteSpace(content))
            return new(SourceName, BaseCurrency, from, to, [], 0, retrievedAt, digest);

        var lines = SplitRecords(content);
        var header = lines[0];
        int Column(string name)
        {
            var index = header.FindIndex(cell => string.Equals(cell, name, StringComparison.Ordinal));
            return index >= 0 ? index : throw new InvalidDataException($"The ECB response has no {name} column.");
        }

        var key = Column("KEY");
        var currency = Column("CURRENCY");
        var denominator = Column("CURRENCY_DENOM");
        var period = Column("TIME_PERIOD");
        var value = Column("OBS_VALUE");
        var status = Column("OBS_STATUS");
        var title = header.FindIndex(static cell => string.Equals(cell, "TITLE_COMPL", StringComparison.Ordinal));

        var fixings = new List<ReferenceFxFixingDto>();
        var seen = new HashSet<(string Currency, DateOnly Date)>();
        var excluded = 0;
        foreach (var row in lines.Skip(1))
        {
            if (row.Count != header.Count)
                throw new InvalidDataException("An ECB response row does not match its header. Nothing was accepted from this response.");
            if (!string.Equals(row[denominator], BaseCurrency, StringComparison.Ordinal))
                throw new InvalidDataException("The ECB returned a rate that is not quoted against the euro. Nothing was accepted from this response.");
            var quote = row[currency];
            if (Array.IndexOf(currencies, quote) < 0)
                throw new InvalidDataException($"The ECB returned '{quote}', which was not requested. Nothing was accepted from this response.");
            if (!DateOnly.TryParseExact(row[period], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new InvalidDataException("An ECB reference rate has no readable date. Nothing was accepted from this response.");
            if (date < from || date > to)
                continue;
            var original = row[value];
            if (original.Length == 0 || string.Equals(original, "NaN", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(row[status], "A", StringComparison.Ordinal))
            {
                excluded++;
                continue;
            }
            if (!decimal.TryParse(original, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate) || rate <= 0m)
                throw new InvalidDataException($"The ECB {quote} rate for {date:yyyy-MM-dd} is not a positive number. Nothing was accepted from this response.");
            if (!seen.Add((quote, date)))
                throw new InvalidDataException($"The ECB returned {quote} twice for {date:yyyy-MM-dd}. Nothing was accepted from this response.");
            fixings.Add(new ReferenceFxFixingDto(SourceName, BaseCurrency, quote, date, rate, original, row[key],
                title >= 0 && row[title].Length != 0 ? row[title] : null));
        }

        return new(SourceName, BaseCurrency, from, to,
            fixings.OrderBy(static fixing => fixing.FixingDate).ThenBy(static fixing => fixing.QuoteCurrency, StringComparer.Ordinal).ToArray(),
            excluded, retrievedAt, digest);
    }

    /// <summary>Splits comma-separated text into records, honouring quoted cells that contain commas, quotes or line breaks.</summary>
    private static List<List<string>> SplitRecords(string content)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < content.Length; index++)
        {
            var c = content[index];
            if (quoted)
            {
                if (c != '"')
                    cell.Append(c);
                else if (index + 1 < content.Length && content[index + 1] == '"')
                {
                    cell.Append('"');
                    index++;
                }
                else
                    quoted = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    quoted = true;
                    break;
                case ',':
                    record.Add(cell.ToString());
                    cell.Clear();
                    break;
                case '\r':
                    break;
                case '\n':
                    record.Add(cell.ToString());
                    cell.Clear();
                    if (record.Count > 1 || record[0].Length != 0)
                        records.Add(record);
                    record = [];
                    break;
                default:
                    cell.Append(c);
                    break;
            }
        }

        if (quoted)
            throw new InvalidDataException("The ECB response ends inside a quoted value. Nothing was accepted from this response.");
        if (cell.Length != 0 || record.Count != 0)
        {
            record.Add(cell.ToString());
            records.Add(record);
        }

        if (records.Count == 0)
            throw new InvalidDataException("The ECB response has no header row.");
        return records;
    }
}
