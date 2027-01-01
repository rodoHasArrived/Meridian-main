using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaOptionsChainProvider
{
    private async Task<AlpacaObserved<AlpacaLatestTradeResponse>> ReadUnderlyingAsync(string underlying, CancellationToken ct)
    {
        var result = await ReadPageAsync(
            $"{DataBaseUrl}/v2/stocks/{Uri.EscapeDataString(underlying)}/trades/latest?feed={_underlyingFeed}",
            AlpacaOptionsJsonContext.Default.AlpacaLatestTradeResponse, 0, ct).ConfigureAwait(false);
        if (result.Value.AdditionalFields?.Any(field => AlpacaLatestTradeProbe.IsFailureField(field.Key, field.Value)) == true)
            throw Failure(0, "underlying-response-unavailable");
        if (!string.Equals(result.Value.Symbol, underlying, StringComparison.OrdinalIgnoreCase))
            throw Failure(0, "underlying-observation-identity-mismatch");
        if (result.Value.Feed is { ValueKind: not JsonValueKind.Undefined } returnedFeed &&
            (returnedFeed.ValueKind != JsonValueKind.String || !returnedFeed.ValueEquals(_underlyingFeed)))
            throw Failure(0, "underlying-feed-mismatch");
        if (result.Value.Trade?.Price is not > 0m)
            throw Failure(0, "underlying-price-unavailable");
        // The latest-trade route can return a sale from another venue even on an
        // explicit IEX request. Check the native venue before selecting strikes.
        if (_underlyingFeed == "iex" && result.Value.Trade.AdditionalFields is { } fields &&
            fields.TryGetValue("x", out var exchange) &&
            (exchange.ValueKind != JsonValueKind.String || !exchange.ValueEquals("V")))
            throw Failure(0, "underlying-exchange-mismatch");
        RequireStockExecution(result.Value.Trade);
        return result;
    }

    // The latest stock trade route can repeat the auction size in a later official
    // price report. Even a positive size and a recent timestamp cannot make it a sale.
    // Option trades have their own scalar condition codes and never enter this check.
    private static void RequireStockExecution(AlpacaStockTrade trade)
    {
        // Required fields of the single-symbol stock_trade response. Only "u" is
        // optional among the fields checked here. An omitted condition array can
        // hide a price report. An explicitly empty one has no flags.
        if (trade.AdditionalFields is not { } fields || !fields.TryGetValue("c", out var conditions) ||
            conditions.ValueKind != JsonValueKind.Array)
            throw Failure(0, "invalid-underlying-conditions");
        foreach (var condition in conditions.EnumerateArray())
        {
            if (condition.ValueKind != JsonValueKind.String || condition.GetString() is not { Length: 1 } code ||
                char.IsControl(code[0]))
                throw Failure(0, "invalid-underlying-conditions");
            if (AlpacaPriceReports.IsReportCondition(code))
                throw Failure(0, "underlying-price-report");
        }

        if (trade.Size is not (> 0 and <= uint.MaxValue))
            throw Failure(0, "underlying-size-unavailable");
        var tape = NativeCode(fields, "z");
        if (!fields.TryGetValue("i", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetUInt64(out _) ||
            NativeCode(fields, "x") is not { Length: 1 } venue || !char.IsAsciiLetterOrDigit(venue[0]) ||
            tape is not ("A" or "B" or "C" or "N" or "O"))
            throw Failure(0, "invalid-underlying-trade-identity");
        if (fields.TryGetValue("u", out var update) &&
            (update.ValueKind != JsonValueKind.String || !update.ValueEquals("corrected")))
            throw Failure(0, "underlying-trade-unavailable");
        if (!AlpacaLatestTradeProbe.CanSetLatestPrice(conditions, tape))
            throw Failure(0, "underlying-price-ineligible");
    }

    private static Dictionary<string, AlpacaObserved<AlpacaOptionSnapshot>> ValidateSnapshotPopulation(
        IReadOnlyDictionary<string, AlpacaResolvedContract> contracts, AlpacaPageSet<AlpacaSnapshotRow> snapshots, CancellationToken ct)
    {
        var rows = new Dictionary<string, AlpacaObserved<AlpacaOptionSnapshot>>(StringComparer.Ordinal);
        var payloads = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in snapshots.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (!contracts.ContainsKey(row.Value.Symbol))
                throw Failure(snapshots.PagesRead, "snapshot-contract-unresolved");
            var serialized = JsonSerializer.Serialize(row.Value.Snapshot, AlpacaOptionsJsonContext.Default.AlpacaOptionSnapshot);
            if (payloads.TryGetValue(row.Value.Symbol, out var previous))
            {
                if (previous != serialized)
                    throw Failure(snapshots.PagesRead, "conflicting-snapshot-duplicate");
                continue;
            }
            payloads[row.Value.Symbol] = serialized;
            rows[row.Value.Symbol] = new(row.Value.Snapshot, row.ReceivedAt);
        }
        if (rows.Count != contracts.Count)
            throw Failure(snapshots.PagesRead, "snapshot-contracts-missing");
        return rows;
    }

    private OptionChainSnapshot MapChain(string underlying, DateOnly expiry, int? strikeRange,
        IReadOnlyDictionary<string, AlpacaResolvedContract> contracts, int referencePages,
        AlpacaPageSet<AlpacaSnapshotRow> snapshots, AlpacaObserved<AlpacaLatestTradeResponse> underlyingTrade, CancellationToken ct)
    {
        var rows = ValidateSnapshotPopulation(contracts, snapshots, ct);
        var quotes = new List<OptionQuote>();
        foreach (var (symbol, value) in rows)
        {
            ct.ThrowIfCancellationRequested();
            quotes.Add(MapQuote(contracts[symbol], value, underlyingTrade));
        }
        var price = underlyingTrade.Value.Trade!.Price!.Value;
        IReadOnlyList<decimal> strikes = quotes.Select(quote => quote.Contract.Strike).Distinct().Order().ToArray();
        if (strikeRange is { } range)
        {
            strikes = SelectStrikesAroundTheMoney(strikes, price, range);
            var keep = strikes.ToHashSet();
            quotes = quotes.Where(quote => keep.Contains(quote.Contract.Strike)).ToList();
        }
        ct.ThrowIfCancellationRequested();
        return new OptionChainSnapshot(quotes.Min(quote => quote.Timestamp), underlying, price, expiry, strikes,
            quotes.Where(quote => quote.Contract.Right == OptionRight.Call).OrderBy(quote => quote.Contract.Strike).ToArray(),
            quotes.Where(quote => quote.Contract.Right == OptionRight.Put).OrderBy(quote => quote.Contract.Strike).ToArray(),
            InstrumentType: InstrumentType.EquityOption, Source: ProviderId)
        {
            Observation = new(_timeProvider.GetUtcNow(), ObservationProvenance(), referencePages, snapshots.PagesRead)
            {
                Underlying = quotes[0].Observation!.Underlying,
                UnderlyingSourceSymbol = underlying,
                RequestedStrikeRange = strikeRange
            }
        };
    }

    private OptionQuote MapQuote(AlpacaResolvedContract resolved, AlpacaObserved<AlpacaOptionSnapshot> item,
        AlpacaObserved<AlpacaLatestTradeResponse> underlying)
    {
        var value = item.Value;
        if (value.LatestQuote is not { BidPrice: { } bid, AskPrice: { } ask, BidSize: { } bidSize, AskSize: { } askSize } quote)
            throw Failure(0, "quote-unavailable");
        if (bid < 0 || ask < 0 || bidSize < 0 || askSize < 0)
            throw Failure(0, "invalid-quote");
        if (value.LatestTrade?.Price is < 0 || value.LatestTrade?.Size is < 0 || value.ImpliedVolatility is < 0
            || value.Greeks?.Delta is < -1 or > 1 || value.Greeks?.Gamma is < 0 || value.Greeks?.Vega is < 0)
            throw Failure(0, "invalid-market-observation");
        var quoteEvidence = Component(quote.Timestamp, _optionsFeed, _optionsFeed == "indicative" ? "INDICATIVE" : "REAL-TIME", item.ReceivedAt) with
        {
            BidExchangeCode = NativeCode(quote.AdditionalFields, "bx"),
            AskExchangeCode = NativeCode(quote.AdditionalFields, "ax"),
            ConditionCode = NativeCode(quote.AdditionalFields, "c")
        };
        if (quoteEvidence.SourceTimestamp is not { } quoteTime)
            throw Failure(0, "quote-time-unavailable");
        var underlyingEvidence = Component(underlying.Value.Trade!.Timestamp, _underlyingFeed,
            _underlyingFeed == "delayed_sip" ? "DELAYED" : "REAL-TIME", underlying.ReceivedAt) with
        {
            ExchangeCode = NativeCode(underlying.Value.Trade.AdditionalFields, "x")
        };
        if (underlyingEvidence.SourceTimestamp is null)
            throw Failure(0, "underlying-time-unavailable");
        var tradeEvidence = value.LatestTrade is { } trade
            ? Component(trade.Timestamp, _optionsFeed, _optionsFeed == "indicative" ? "DELAYED" : "REAL-TIME", item.ReceivedAt) with
            {
                ExchangeCode = NativeCode(trade.AdditionalFields, "x"),
                ConditionCode = NativeCode(trade.AdditionalFields, "c"),
                TradeSizeContracts = trade.Size
            } : null;
        var reference = resolved.Reference.Value;
        return new OptionQuote(quoteTime, reference.Symbol!, resolved.Contract, bid, bidSize, ask, askSize,
            underlying.Value.Trade.Price!.Value, LastPrice: value.LatestTrade?.Price,
            ImpliedVolatility: value.ImpliedVolatility, Delta: value.Greeks?.Delta, Gamma: value.Greeks?.Gamma,
            Theta: value.Greeks?.Theta, Vega: value.Greeks?.Vega, OpenInterest: reference.OpenInterest,
            // The documented option snapshot has no session volume. Last trade size is not volume.
            Volume: null, Source: ProviderId)
        {
            Rho = value.Greeks?.Rho,
            Observation = new(item.ReceivedAt, ObservationProvenance(), quoteEvidence, underlyingEvidence, tradeEvidence)
            {
                ResponseStatus = "OK",
                ContractReceiptTimestamp = resolved.Reference.ReceivedAt,
                ContractNativeId = reference.Id,
                UnderlyingNativeId = reference.UnderlyingAssetId,
                OpenInterestSourceDate = reference.OpenInterestDate is { } date
                    ? DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
                Deliverables = reference.Deliverables!.Select(deliverable => new OptionDeliverableObservation(
                    deliverable.Type!, deliverable.Symbol!, deliverable.AssetId!, deliverable.Amount!.Value,
                    deliverable.AllocationPercentage!.Value, deliverable.SettlementType!, deliverable.SettlementMethod!,
                    deliverable.DelayedSettlement!.Value)).ToArray()
            }
        };
    }

    private static string? NativeCode(Dictionary<string, JsonElement>? fields, string key)
    {
        if (fields is null || !fields.TryGetValue(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 50 } code &&
            (key == "c" && code == " " || !string.IsNullOrWhiteSpace(code) && !code.Any(char.IsControl) && !code.Contains('|')))
            return code;
        throw Failure(0, "invalid-observation-code");
    }

    private ProviderProvenanceSource ObservationProvenance()
    {
        var connection = ProviderRuntimeProvenance.Find(this);
        var indicative = _optionsFeed == "indicative";
        var delayed = indicative || _underlyingFeed == "delayed_sip";
        // Chain snapshots can be shared. Only tenant-aware receipt assembly may reveal a tenant connection.
        return new(ProviderId, connection?.TenantId is null ? connection?.Id : null,
            connection?.Environment ?? AlpacaTradingApi.DescribeEnvironment(_tradingApiBaseUrl),
            $"Options: {(_optionsFeed == "opra" ? "OPRA" : "Indicative derived quotes; derived trades delayed 15 minutes")}; Underlying: {_underlyingFeed}",
            $"Explicit {_optionsFeed} request accepted; subscription/OPRA agreement not independently reported",
            "Source-timestamped options observations; collection is not atomic", ProviderPriority,
            Requests: 1, ResponsesWithData: 1, StaleResponses: delayed ? 1 : 0, StaleResponsesAccepted: delayed ? 1 : 0);
    }

    private static OptionObservationComponent Component(string? source, string feed, string timeframe, DateTimeOffset receipt)
    {
        if (source is null)
            return new(null, null, timeframe) { Feed = feed, ReceiptTimestamp = receipt };
        try
        {
            if (source.Length is < 20 or > 35 || source[10] != 'T')
                throw Failure(0, "invalid-observation-time");
            var zoneAt = source.EndsWith('Z') ? source.Length - 1 : source.Length - 6;
            if (zoneAt < 19)
                throw Failure(0, "invalid-observation-time");
            var zone = source[zoneAt..] == "Z" ? "+00:00" : source[zoneAt..];
            if (!DateTimeOffset.TryParseExact(source[..19] + zone, "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var seconds))
                throw Failure(0, "invalid-observation-time");
            var fraction = source[19..zoneAt];
            if (fraction.Length != 0 && (fraction.Length is < 2 or > 10 || fraction[0] != '.' || fraction[1..].Any(value => !char.IsAsciiDigit(value))))
                throw Failure(0, "invalid-observation-time");
            var nanos = fraction.Length == 0 ? 0L : long.Parse(fraction[1..].PadRight(9, '0'), CultureInfo.InvariantCulture);
            var timestamp = seconds.AddTicks(nanos / 100);
            var exact = checked(seconds.ToUnixTimeSeconds() * 1_000_000_000L + nanos);
            if (exact <= 0 || timestamp > receipt.AddMinutes(5))
                throw Failure(0, "invalid-or-future-observation-time");
            return new(timestamp, exact, timeframe) { SourceTimestampText = source, Feed = feed, ReceiptTimestamp = receipt };
        }
        catch (Exception ex) when (ex is OverflowException or FormatException or ArgumentOutOfRangeException)
        {
            throw Failure(0, "invalid-observation-time");
        }
    }
}
