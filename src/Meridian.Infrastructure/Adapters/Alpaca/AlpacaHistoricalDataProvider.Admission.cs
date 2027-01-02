using System.Globalization;
using System.Net;
using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>
/// Response admission shared by every Alpaca historical retrieval. Alpaca's Market Data API
/// declares the instrument, the observation fields and the continuation token as required, so a
/// response missing any of them is refused instead of being read as an empty or zero observation.
/// </summary>
public sealed partial class AlpacaHistoricalDataProvider
{
    /// <summary>
    /// Daily bars are served up to 10,000 per page, so 50 pages covers far more than every
    /// session since 2000; a longer chain means the cursor is not making progress.
    /// </summary>
    internal const int MaxDailyBarPages = 50;

    private const string DailyBarsDataset = "daily bars";
    private const string AccountingCloseDataset = "accounting close";
    private const string TradesDataset = "trades";
    private const string QuotesDataset = "quotes";

    private static AlpacaHistoricalAdmissionException Reject(
        AlpacaHistoricalRejection rejection, string dataset, string symbol, string detail)
        => new(rejection, dataset, symbol, detail);

    /// <summary>
    /// A first-page 404 can mean no data for a single instrument's daily bars.
    /// A missing keyed page proves nothing about the requested instruments.
    /// </summary>
    private static async Task<JsonDocument?> ReadAdmittedPageAsync(
        HttpResponseMessage response, string dataset, string symbol, bool firstPage, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            if (!firstPage)
                throw Reject(AlpacaHistoricalRejection.IncompletePagination, dataset, symbol,
                    "a continuation page was not found after earlier pages were served");
            if (dataset is not (TradesDataset or QuotesDataset))
                return null;
        }

        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
        {
            throw Reject(AlpacaHistoricalRejection.PartialResponse, dataset, symbol,
                $"expected a complete 200 response but received {(int)response.StatusCode}");
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            // The body is not echoed: it is untrusted and may be large.
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, symbol, "the body is not valid JSON");
        }
    }

    /// <summary>Reads the required, possibly-null continuation token from an envelope.</summary>
    private static string? ReadContinuationToken(JsonElement root, string dataset, string symbol)
    {
        // A response can contain both the expected empty collection and an error.
        // Never turn that contradiction into evidence of access or an empty market.
        if (root.TryGetProperty("error", out _) || root.TryGetProperty("errors", out _) ||
            root.TryGetProperty("code", out _) || root.TryGetProperty("message", out _) ||
            root.TryGetProperty("status", out var status) &&
                (status.ValueKind != JsonValueKind.String || !status.ValueEquals("OK")))
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, symbol, "the response contains error fields");

        if (!root.TryGetProperty("next_page_token", out var token)
            || token.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, symbol,
                "the required next_page_token field is missing or is not a string or null");
        }

        var value = token.GetString();
        if (value is not null && string.IsNullOrWhiteSpace(value))
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, symbol, "the continuation token is blank");
        return value;
    }

    /// <summary>
    /// Admits a single-symbol bars envelope: <c>symbol</c> must name the requested instrument,
    /// <c>bars</c> must be an array or null and <c>next_page_token</c> must be present.
    /// </summary>
    private static (JsonElement? Bars, string? NextPageToken) AdmitBarsEnvelope(
        JsonElement root, string requestedSymbol, string dataset)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, requestedSymbol, "the body is not a JSON object");

        if (!root.TryGetProperty("symbol", out var symbol) || symbol.ValueKind != JsonValueKind.String)
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, requestedSymbol, "the required symbol field is missing");

        if (!string.Equals(symbol.GetString()?.Trim(), requestedSymbol, StringComparison.OrdinalIgnoreCase))
            throw Reject(AlpacaHistoricalRejection.InstrumentMismatch, dataset, requestedSymbol, "the response names a different instrument");

        if (!root.TryGetProperty("bars", out var bars) || bars.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, requestedSymbol, "the required bars field is missing or is not an array");

        var token = ReadContinuationToken(root, dataset, requestedSymbol);
        return (bars.ValueKind == JsonValueKind.Array ? bars : null, token);
    }

    /// <summary>
    /// Admits a multi-symbol envelope keyed by instrument (trades or quotes). Every key must be a
    /// requested instrument and every value an array.
    /// </summary>
    private (List<(string Symbol, JsonElement Records)> Groups, string? NextPageToken) AdmitKeyedEnvelope(
        JsonElement root, string dataset, IReadOnlyCollection<string> requested, string scope)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, scope, "the body is not a JSON object");

        if (!root.TryGetProperty(dataset, out var groups) || groups.ValueKind != JsonValueKind.Object)
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, scope, $"the required {dataset} field is missing or is not an object");

        var token = ReadContinuationToken(root, dataset, scope);
        var admitted = new List<(string Symbol, JsonElement Records)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups.EnumerateObject())
        {
            var symbol = NormalizeSymbol(group.Name);
            if (!requested.Contains(symbol, StringComparer.Ordinal))
                throw Reject(AlpacaHistoricalRejection.InstrumentMismatch, dataset, scope, "the response contains an instrument that was not requested");
            if (!seen.Add(symbol))
                throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, scope, "an instrument was returned twice on one page");

            if (group.Value.ValueKind != JsonValueKind.Array)
                throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, symbol, "an instrument's observations are not an array");

            admitted.Add((symbol, group.Value));
        }

        return (admitted, token);
    }

    private static decimal RequireDecimal(JsonElement record, string field, string dataset, string symbol)
    {
        if (!record.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDecimal(out var number))
        {
            throw Reject(AlpacaHistoricalRejection.MissingRequiredField, dataset, symbol, $"an observation is missing the numeric field {field}");
        }

        return number;
    }

    private static long RequireNonNegativeInteger(JsonElement record, string field, string dataset, string symbol)
    {
        if (!record.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var number))
        {
            throw Reject(AlpacaHistoricalRejection.MissingRequiredField, dataset, symbol, $"an observation is missing the integer field {field}");
        }

        return number >= 0
            ? number
            : throw Reject(AlpacaHistoricalRejection.InvalidObservation, dataset, symbol, $"an observation has a negative {field}");
    }

    private static string? OptionalString(JsonElement record, string field, string dataset, string symbol)
    {
        if (!record.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw Reject(AlpacaHistoricalRejection.MissingRequiredField, dataset, symbol, $"the field {field} is not a string");
    }

    private static string[]? OptionalStrings(JsonElement record, string field, string dataset, string symbol)
    {
        if (!record.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;

        if (value.ValueKind != JsonValueKind.Array)
            throw Reject(AlpacaHistoricalRejection.MissingRequiredField, dataset, symbol, $"the field {field} is not an array");

        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString()!
                : throw Reject(AlpacaHistoricalRejection.MissingRequiredField, dataset, symbol, $"the field {field} holds a non-string value"))
            .ToArray();
    }

    /// <summary>A daily bar whose required fields are all present and whose prices are positive.</summary>
    private readonly record struct AdmittedBar(DateOnly SessionDate, DateTimeOffset StartUtc,
        decimal Open, decimal High, decimal Low, decimal Close, long Volume, int? TradeCount, decimal? Vwap);

    /// <summary>
    /// Reads one daily bar. A missing field is refused rather than read as zero; a zero volume is
    /// a legitimate observation and is kept. The session must fall inside the requested window.
    /// </summary>
    private static AdmittedBar AdmitDailyBar(
        JsonElement record, string symbol, DateOnly? from, DateOnly? to, string dataset)
    {
        var bar = AdmitBar(record, symbol, dataset, UsEquityTradeDate.CalendarDate);
        if (bar.SessionDate < (from ?? DefaultFirstSession) || (to.HasValue && bar.SessionDate > to.Value))
            throw Reject(AlpacaHistoricalRejection.OutsideRequestedWindow, dataset, symbol, "a bar's session is outside the requested window");
        if (bar.StartUtc != UsEquityTradeDate.CalendarStartUtc(bar.SessionDate))
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, dataset, symbol, "a daily bar does not begin at New York midnight");
        return bar;
    }

    private static AdmittedBar AdmitBar(JsonElement record, string symbol, string dataset, Func<DateTimeOffset, DateOnly> resolveDate)
    {
        if (record.ValueKind != JsonValueKind.Object)
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, symbol, "a bar is not a JSON object");

        if (!AlpacaObservationTime.TryRead(record, out var timestamp, out var remainder) || remainder != 0)
            throw Reject(AlpacaHistoricalRejection.MissingRequiredField, dataset, symbol, "a bar has no representable start instant (t)");
        var open = RequireDecimal(record, "o", dataset, symbol);
        var high = RequireDecimal(record, "h", dataset, symbol);
        var low = RequireDecimal(record, "l", dataset, symbol);
        var close = RequireDecimal(record, "c", dataset, symbol);
        var volume = RequireNonNegativeInteger(record, "v", dataset, symbol);

        if (!IsValidOhlc(open, high, low, close) || high < Math.Max(open, close) || low > Math.Min(open, close))
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, dataset, symbol, "a bar has invalid OHLC prices");

        // Legacy rows may omit these fields. A supplied value must fit the
        // shared historical measurement contract without truncation.
        long? count = record.TryGetProperty("n", out _) ? RequireNonNegativeInteger(record, "n", dataset, symbol) : null;
        decimal? vwap = record.TryGetProperty("vw", out _) ? RequireDecimal(record, "vw", dataset, symbol) : null;
        if (count > int.MaxValue || vwap < 0)
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, dataset, symbol, "a bar measurement is out of range");

        return new AdmittedBar(resolveDate(timestamp), timestamp.ToUniversalTime(), open, high, low, close, volume, (int?)count, vwap);
    }

    // Both v2 tick bounds are inclusive. A print just past the upper bound can
    // share its 100 ns DateTimeOffset tick with the requested endpoint.
    private static (DateTimeOffset Timestamp, byte Remainder) ReadTickTime(JsonElement row, string dataset,
        string symbol, DateTimeOffset start, DateTimeOffset end)
    {
        if (!AlpacaObservationTime.TryRead(row, out var timestamp, out var remainder))
            throw Reject(AlpacaHistoricalRejection.MissingRequiredField, dataset, symbol, "a tick has no valid source time (t)");
        if (timestamp < start || timestamp > end || timestamp == end && remainder != 0)
            throw Reject(AlpacaHistoricalRejection.OutsideRequestedWindow, dataset, symbol, "a tick falls outside the requested window");
        return (timestamp, remainder);
    }

    /// <summary>
    /// Reads one trade channel row. Price, size and timestamp are required. A trade without Alpaca's own
    /// identifier keeps a placeholder that is marked retrieval-local, so it cannot be taken for
    /// a provider transaction identity.
    /// </summary>
    private HistoricalTradeRow AdmitTrade(JsonElement record, string symbol, long sequenceNumber, DateTimeOffset start, DateTimeOffset end)
    {
        if (record.ValueKind != JsonValueKind.Object)
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, TradesDataset, symbol, "a trade is not a JSON object");

        var (timestamp, remainder) = ReadTickTime(record, TradesDataset, symbol, start, end);
        var price = RequireDecimal(record, "p", TradesDataset, symbol);
        var size = RequireNonNegativeInteger(record, "s", TradesDataset, symbol);
        if (price <= 0m)
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, TradesDataset, symbol, "a trade has a non-positive price");

        var (tradeId, idSource) = record.TryGetProperty("i", out var id) ? id.ValueKind switch
        {
            JsonValueKind.Number when id.TryGetUInt64(out _) => (id.GetRawText(), HistoricalTradeIdSource.ProviderNative),
            JsonValueKind.String when id.GetString() is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text) =>
                (text, HistoricalTradeIdSource.ProviderNative),
            JsonValueKind.Null or JsonValueKind.String => (RetrievalLocalTradeId(sequenceNumber), HistoricalTradeIdSource.RetrievalLocal),
            _ => throw Reject(AlpacaHistoricalRejection.MissingRequiredField, TradesDataset, symbol, "invalid trade identifier")
        } : (RetrievalLocalTradeId(sequenceNumber), HistoricalTradeIdSource.RetrievalLocal);

        var exchange = OptionalString(record, "x", TradesDataset, symbol) ?? "";
        var tape = OptionalString(record, "z", TradesDataset, symbol);
        var facility = OptionalString(record, "f", TradesDataset, symbol);
        // The single space is FINRA ADF. It is different from an absent field.
        if (record.TryGetProperty("f", out _) && (facility is not { Length: 1 } || char.IsControl(facility[0])))
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, TradesDataset, symbol, "invalid reporting facility");
        var update = OptionalString(record, "u", TradesDataset, symbol);
        if (record.TryGetProperty("u", out _) && update is not ("canceled" or "incorrect" or "corrected"))
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, TradesDataset, symbol, "unknown trade update");
        var native = idSource == HistoricalTradeIdSource.ProviderNative;
        var conditions = OptionalStrings(record, "c", TradesDataset, symbol);
        try
        {
            if (AlpacaPriceReports.Read(_feed, symbol, timestamp, remainder, exchange, tape,
                    native ? tradeId : null, conditions, price, size, historical: true, facility, update) is { } report)
                return new(report);
        }
        catch (JsonException)
        {
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, TradesDataset, symbol, "invalid official equity price report");
        }
        if (size == 0)
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, TradesDataset, symbol, "a trade has a non-positive size");

        var date = UsEquityTradeDate.IsAlpacaStockFeed(_feed)
            ? UsEquityTradeDate.ResolveAlpaca(timestamp) : UsEquityTradeDate.CalendarDate(timestamp);
        var trade = new HistoricalTrade(
            Symbol: symbol,
            Timestamp: timestamp,
            Exchange: exchange,
            Price: price,
            Size: size,
            TradeId: tradeId,
            Conditions: conditions,
            Tape: tape,
            Source: Name,
            SequenceNumber: sequenceNumber,
            TradeIdSource: idSource)
        {
            Origin = new(_feed, date, native ? tradeId : null, tape) { ReportingFacilityCode = facility },
            ProviderUpdate = update,
            NanosecondRemainder = remainder,
            ArrivalId = native && !string.IsNullOrWhiteSpace(exchange) && !string.IsNullOrWhiteSpace(tape)
                ? null : Guid.NewGuid().ToString("N")
        };
        return new(trade);
    }

    // Prefixed so it can never equal a numeric Alpaca identifier, even if TradeIdSource is ignored.
    private static string RetrievalLocalTradeId(long sequenceNumber)
        => "retrieval-local:" + sequenceNumber.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads one NBBO quote. Every price and size is required; zero is kept because an empty
    /// side of the book is a real observation, distinct from a field Alpaca did not send.
    /// </summary>
    private HistoricalQuote AdmitQuote(JsonElement record, string symbol, long sequenceNumber, DateTimeOffset start, DateTimeOffset end)
    {
        if (record.ValueKind != JsonValueKind.Object)
            throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, QuotesDataset, symbol, "a quote is not a JSON object");

        var (timestamp, remainder) = ReadTickTime(record, QuotesDataset, symbol, start, end);
        var askPrice = RequireDecimal(record, "ap", QuotesDataset, symbol);
        var askSize = RequireNonNegativeInteger(record, "as", QuotesDataset, symbol);
        var bidPrice = RequireDecimal(record, "bp", QuotesDataset, symbol);
        var bidSize = RequireNonNegativeInteger(record, "bs", QuotesDataset, symbol);
        if (askPrice < 0m || bidPrice < 0m)
            throw Reject(AlpacaHistoricalRejection.InvalidObservation, QuotesDataset, symbol, "a quote has a negative price");

        return new HistoricalQuote(
            Symbol: symbol,
            Timestamp: timestamp,
            AskExchange: OptionalString(record, "ax", QuotesDataset, symbol) ?? "",
            AskPrice: askPrice,
            AskSize: askSize,
            BidExchange: OptionalString(record, "bx", QuotesDataset, symbol) ?? "",
            BidPrice: bidPrice,
            BidSize: bidSize,
            Conditions: OptionalStrings(record, "c", QuotesDataset, symbol),
            Tape: OptionalString(record, "z", QuotesDataset, symbol),
            Source: Name,
            SequenceNumber: sequenceNumber)
        {
            Feed = _feed,
            NanosecondRemainder = remainder,
            // The v2 REST schema documents this change independently of the WebSocket contract.
            SizeUnit = UsEquityTradeDate.CalendarDate(timestamp) < new DateOnly(2025, 11, 3)
                ? QuoteSizeUnit.RoundLots : QuoteSizeUnit.Shares
        };
    }

    /// <summary>
    /// Coverage for each requested instrument. Alpaca's page limit spans the whole request, so
    /// when the retrieval stops early an instrument may not have been reached; only a retrieval
    /// that finished every page can show that an instrument had no observations.
    /// </summary>
    private static IReadOnlyList<HistoricalInstrumentCoverage> DescribeCoverage(
        IReadOnlyList<string> requested, IEnumerable<string> observedSymbols, bool truncated)
    {
        var counts = observedSymbols.GroupBy(static symbol => symbol, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);
        var status = truncated ? HistoricalInstrumentCoverageStatus.Truncated : HistoricalInstrumentCoverageStatus.Complete;
        return requested.Distinct(StringComparer.Ordinal)
            .Select(symbol => new HistoricalInstrumentCoverage(symbol, counts.GetValueOrDefault(symbol), status))
            .ToList();
    }
}
