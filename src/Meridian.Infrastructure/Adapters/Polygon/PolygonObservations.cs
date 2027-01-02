using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;

namespace Meridian.Infrastructure.Adapters.Polygon;

internal static class PolygonObservations
{
    // Stock trades and price reports share a channel and the same provider
    // sequence space. Keep all native evidence, including zero reported size.
    public static EquityPriceReport? PriceReport(string symbol, DateTimeOffset timestamp, string? venue,
        TradeOrigin origin, long sequence, string[]? conditions, decimal price, long size, decimal? exact, bool historical)
    {
        if (conditions is null || EquityPriceReport.ClassifyPolygon(conditions) is not { } kind)
            return null;
        if (conditions.Count(static c => c is "15" or "16" or "38") != 1 ||
            origin.Tape is not ("1" or "2" or "3") || origin.Exchange?.Id is not > 0 ||
            string.IsNullOrWhiteSpace(venue) || string.IsNullOrWhiteSpace(origin.TradeId) ||
            origin.TradeId.Length > 128 || origin.TradeId.Any(char.IsControl) || sequence <= 0 ||
            origin.ReportingFacilityId < 0 || price <= 0 || size < 0 || exact < 0)
            throw new JsonException("Invalid Massive stock price report.");
        return new(timestamp, symbol, kind, origin.Feed, venue, origin.Tape, origin.TradeId,
            price, size, conditions, (byte)((origin.SipNanoseconds ?? 0) % 100), historical)
        {
            Origin = origin,
            SequenceNumber = sequence,
            ExactReportedSize = exact
        };
    }

    // CTA / UTP report up to six fractional digits. Decimal.TryParse alone silently
    // rounds over-precise inputs. Reject malformed evidence even alongside a valid integer.
    public static decimal? Exact(JsonElement message, string name)
    {
        if (!message.TryGetProperty(name, out var element))
            return null;
        var text = element.ValueKind == JsonValueKind.Number ? element.GetRawText() : element.GetString();
        if (string.IsNullOrEmpty(text) || text.Length > 26 || text[0] == '.' || text[^1] == '.' ||
            (text.IndexOf('.') is var point && point >= 0 && text.Length - point > 7) ||
            !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ||
            value > long.MaxValue)
            throw new JsonException("Invalid decimal share quantity.");
        return value;
    }

    public static int? Code(JsonElement row, string key) => row.TryGetProperty(key, out var value) ? value.GetInt32() : null;

    public static DateTimeOffset? Time(JsonElement row, string key) => row.TryGetProperty(key, out var value)
        ? DateTimeOffset.FromUnixTimeMilliseconds(value.GetInt64()) : null;

    public static int[]? Codes(JsonElement row, string key) => row.TryGetProperty(key, out var value)
        ? value.EnumerateArray().Select(code => code.GetInt32()).ToArray() : null;
}

/// <summary>Reference rows are retained on the event with the source page digest. No lookup on replay.</summary>
internal sealed class PolygonExchangeDirectory
{
    private readonly Dictionary<int, ExchangeReference> _rows = new();
    public static PolygonExchangeDirectory Offline { get; } = ReadOffline();

    private static PolygonExchangeDirectory ReadOffline()
    {
        using var stream = typeof(PolygonExchangeDirectory).Assembly.GetManifestResourceStream("Meridian.Polygon.StockExchanges")!;
        using var doc = JsonDocument.Parse(stream);
        var rows = doc.RootElement.GetProperty("results");
        var directory = new PolygonExchangeDirectory();
        directory.Add(rows.EnumerateArray(), "offline:" + Sha256Digest.ComputeUtf8(rows.GetRawText()));
        return directory;
    }

    internal void Add(IEnumerable<JsonElement> rows, string revision)
    {
        foreach (var row in rows)
        {
            var id = row.GetProperty("id").GetInt32();
            var type = row.GetProperty("type").GetString();
            var name = row.GetProperty("name").GetString();
            var mic = row.TryGetProperty("mic", out var code) ? code.GetString() : null;
            var operating = row.TryGetProperty("operating_mic", out var parent) ? parent.GetString() : null;
            if (id <= 0 || row.GetProperty("asset_class").GetString() != "stocks" ||
                row.GetProperty("locale").GetString() != "us" || type is not ("exchange" or "TRF" or "SIP") ||
                string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl) ||
                mic is { Length: not 4 } || operating is { Length: not 4 } ||
                (id == 4 && type != "TRF") || (id == 1 && (mic != "XASE" || type != "exchange")))
                throw new JsonException("Invalid US stocks exchange reference.");

            var reference = new ExchangeReference(id, "stocks", name, mic, operating, type, revision);
            if (_rows.TryGetValue(id, out var previous) && previous != reference)
            {
                // Multiple FINRA facilities share x=4. Never pick a MIC by page order.
                if (previous.Type != "TRF" || type != "TRF")
                    throw new JsonException("Ambiguous exchange ID.");
                reference = new(id, "stocks", id == 4 ? "FINRA" : null, null, null, type, revision);
            }
            _rows[id] = reference;
        }
    }

    public ExchangeReference? Resolve(int? id, string feed)
    {
        if (!id.HasValue)
            return null;
        if (feed == PolygonFeeds.Stocks)
        {
            if (_rows.TryGetValue(id.Value, out var row))
                return row;
            if (Offline._rows.TryGetValue(id.Value, out row))
                return row;
        }
        return new(id.Value, feed, null, null, null, null, null);
    }

    public static string? Label(ExchangeReference? reference) => reference switch
    {
        null => null,
        { IsReportingFacility: true, Id: 4 } => "FINRA_TRF",
        { IsReportingFacility: true } => $"TRF_{reference.Id}",
        { Type: "exchange", Mic: { } mic } => mic,
        _ => $"EX_{reference.Id}"
    };
}

public sealed partial class PolygonHistoricalDataProvider
{
    internal async Task<PolygonExchangeDirectory> LoadExchangesAsync(CancellationToken ct)
    {
        var directory = new PolygonExchangeDirectory();
        await GetAllPagesAsync<JsonElement>($"{BaseUrl}/v3/reference/exchanges?asset_class=stocks&locale=us",
            "US", "exchanges", ct, inspect: (page, digest) =>
            {
                if (page.Status != "OK" || page.Results is not { Count: > 0 } ||
                    page.Count is { } count && count != page.Results.Count)
                    throw new PolygonRejectedException("incomplete-exchange-directory", "US");
                directory.Add(page.Results, digest);
            }).ConfigureAwait(false);
        return directory;
    }
}
