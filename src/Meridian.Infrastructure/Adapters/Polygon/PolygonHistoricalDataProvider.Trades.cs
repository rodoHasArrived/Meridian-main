using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Polygon;

public sealed partial class PolygonHistoricalDataProvider
{
    public Task<HistoricalTradesResult> GetHistoricalTradesAsync(string symbol, DateTimeOffset start,
        DateTimeOffset end, int? limit = null, CancellationToken ct = default) =>
        GetHistoricalTradesAsync([symbol], start, end, limit, ct);

    /// <summary>
    /// Tick retrieval uses the same authenticated, origin-restricted paginator as aggregates.
    /// Preserve nanoseconds separately from DateTimeOffset's 100 ns representation. A limit
    /// applies to the merged result, so read up to one extra print per requested instrument.
    /// </summary>
    public async Task<HistoricalTradesResult> GetHistoricalTradesAsync(IEnumerable<string> symbols,
        DateTimeOffset start, DateTimeOffset end, int? limit = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(symbols);
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("Polygon API key is required.");
        if (start < DateTimeOffset.UnixEpoch || end < start || end > _clock.GetUtcNow())
            throw new ArgumentOutOfRangeException(nameof(end));
        if (limit is <= 0 or > 500_000)
            throw new ArgumentOutOfRangeException(nameof(limit));

        var requested = symbols.Select(symbol =>
        {
            ValidateSymbol(symbol);
            return NormalizeSymbol(symbol);
        }).Distinct(StringComparer.Ordinal).ToArray();
        if (requested.Length == 0)
            throw new ArgumentException("At least one symbol is required.", nameof(symbols));
        var lo = checked((start.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100L);
        var hi = checked((end.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100L);
        var budget = new PageBudget();
        var trades = new List<HistoricalTradeRow>();
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        var incomplete = new HashSet<string>(StringComparer.Ordinal);
        foreach (var symbol in requested)
        {
            ct.ThrowIfCancellationRequested();
            var count = 0;
            var seen = new HashSet<(DateOnly, long)>();
            var url = FormattableString.Invariant(
                $"{BaseUrl}/v3/trades/{Uri.EscapeDataString(symbol)}?timestamp.gte={lo}&timestamp.lte={hi}&sort=timestamp&order=asc&limit={Math.Min(50000, (limit ?? 50000) + 1)}");
            await GetAllPagesAsync<JsonElement>(url, symbol, "trades", ct, budget, (page, digest) =>
            {
                if (page.Status is not ("OK" or "DELAYED") || page.Results is null ||
                    page.Count is { } n && n != page.Results.Count ||
                    page.ResultsCount is { } total && total != page.Results.Count ||
                    page.Ticker is { } ticker && ticker != symbol)
                    throw new PolygonRejectedException("incomplete-trades", symbol);

                foreach (var row in page.Results)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var trade = ReadTrade(row, symbol, lo, hi, digest);
                        if (!seen.Add((trade.Origin!.TradingDate, trade.SequenceNumber!.Value)))
                            throw new PolygonRejectedException("repeated-trade-sequence", symbol);
                        trades.Add(trade);
                        count++;
                    }
                    catch (Exception ex) when (ex is KeyNotFoundException or FormatException or JsonException or
                        ArgumentException or InvalidOperationException or OverflowException)
                    {
                        throw new PolygonRejectedException("invalid-historical-trade", symbol);
                    }
                }
                if (page.Status == "DELAYED" || page.NextUrl is not null && count > limit)
                    incomplete.Add(symbol);
            }, stopAfter: limit + 1).ConfigureAwait(false);
            totals[symbol] = count;
        }

        var selected = trades.OrderBy(t => t.Origin!.SipNanoseconds).ThenBy(t => t.Symbol, StringComparer.Ordinal)
            .ThenBy(t => t.SequenceNumber).Take(limit ?? int.MaxValue).ToArray();
        var counts = selected.CountBy(t => t.Symbol, StringComparer.Ordinal).ToDictionary();
        var coverage = requested.Select(symbol => new HistoricalInstrumentCoverage(symbol, counts.GetValueOrDefault(symbol),
            incomplete.Contains(symbol) || counts.GetValueOrDefault(symbol) != totals[symbol]
                ? HistoricalInstrumentCoverageStatus.Truncated : HistoricalInstrumentCoverageStatus.Complete)).ToArray();
        var result = HistoricalTradeRow.Split(selected, null, coverage);
        RecordHistoricalAccess("trades", refusal: null, budget.LastResponseAt, budget.Delayed);
        return result;
    }

    private static HistoricalTradeRow ReadTrade(JsonElement row, string symbol, long lo, long hi, string digest)
    {
        static DateTimeOffset? Time(long? ns) => ns is null ? null :
            ns > 0 ? DateTimeOffset.UnixEpoch.AddTicks(ns.Value / 100) : throw new JsonException();
        var sip = row.GetProperty("sip_timestamp").GetInt64();
        var timestamp = Time(sip)!.Value;
        long? participant = row.TryGetProperty("participant_timestamp", out var pt) ? pt.GetInt64() : null;
        long? report = row.TryGetProperty("trf_timestamp", out var trft) ? trft.GetInt64() : null;
        var id = row.GetProperty("id").GetString();
        var sequence = row.GetProperty("sequence_number").GetInt64();
        var code = row.GetProperty("exchange").GetInt32();
        var facility = PolygonObservations.Code(row, "trf_id");
        var tape = PolygonObservations.Code(row, "tape")?.ToString(CultureInfo.InvariantCulture);
        if (sip < lo || sip > hi || string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl) ||
            code <= 0 || sequence <= 0 || facility < 0 || PolygonObservations.Code(row, "correction") is not (null or 0))
            throw new JsonException("Invalid or unresolvable trade.");
        var exchange = PolygonExchangeDirectory.Offline.Resolve(code, PolygonFeeds.Stocks);
        var venue = facility.HasValue ? "FINRA_TRF" : PolygonExchangeDirectory.Label(exchange)!;
        var conditions = PolygonObservations.Codes(row, "conditions")?.Select(c => c.ToString(CultureInfo.InvariantCulture)).ToArray();
        var origin = new TradeOrigin("stocks:rest", UsEquityTradeDate.Resolve(timestamp), id, tape, exchange, facility,
            Time(participant), Time(report), sip, participant, report)
        { RetrievalDigest = digest };
        var price = row.GetProperty("price").GetDecimal();
        var size = row.GetProperty("size").GetInt64();
        var exact = PolygonObservations.Exact(row, "decimal_size");
        if (PolygonObservations.PriceReport(symbol, timestamp, venue, origin, sequence,
            conditions, price, size, exact, historical: true) is { } priceReport)
            return new(priceReport);
        return new(new HistoricalTrade(symbol, timestamp, venue, price, size, id, conditions, tape, "polygon", sequence,
            HistoricalTradeIdSource.ProviderNative, exact)
        {
            Origin = origin
        });
    }
}
