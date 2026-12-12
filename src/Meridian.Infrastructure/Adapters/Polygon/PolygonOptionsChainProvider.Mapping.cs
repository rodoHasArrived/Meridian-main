using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Polygon;

public sealed partial class PolygonOptionsChainProvider
{
    private OptionChainSnapshot MapChain(
        string underlying, DateOnly expiration, int? strikeRange,
        PolygonPageSet<PolygonContractReference> references,
        IReadOnlyDictionary<string, OptionContractSpec> contracts,
        PolygonPageSet<PolygonOptionSnapshotResult> snapshots, CancellationToken ct)
    {
        var referenceByTicker = references.Items.GroupBy(item => item.Value.Ticker!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal);
        var seen = new Dictionary<string, (string Payload, string Status)>(StringComparer.Ordinal);
        var quotes = new List<OptionQuote>();
        foreach (var item in snapshots.Items)
        {
            ct.ThrowIfCancellationRequested();
            var details = item.Value.Details;
            if (details?.Ticker is not { } ticker || !referenceByTicker.TryGetValue(ticker, out var reference))
                throw Failure(0, "snapshot-contract-unresolved");
            var contract = contracts[ticker];
            PolygonOptionContractResolver.ValidateSnapshot(reference, details, contract);
            var serialized = JsonSerializer.Serialize(item.Value, PolygonOptionsJsonContext.Default.PolygonOptionSnapshotResult);
            if (seen.TryGetValue(ticker, out var prior))
            {
                if (prior.Payload != serialized || prior.Status != item.Status)
                    throw Failure(0, "conflicting-snapshot-duplicate");
                continue;
            }
            seen.Add(ticker, (serialized, item.Status));
            quotes.Add(MapQuote(contract, item));
        }
        if (seen.Count != contracts.Count)
            throw Failure(0, "snapshot-contracts-missing");
        if (quotes.Select(quote => quote.Contract.InstrumentType).Distinct().Count() != 1)
            throw Failure(0, "mixed-instrument-classification");

        // Page retrieval is not atomic. Select the latest explicitly dated underlying observation;
        // competing prices with the same timestamp, or incomparable undated prices, cannot set ATM.
        var underlyingObservations = quotes.Select(quote =>
            (Price: quote.UnderlyingPrice, Time: quote.Observation!.Underlying.TimestampNanoseconds)).ToArray();
        if (underlyingObservations.Any(item => item.Time is null)
            && underlyingObservations.Select(item => item.Price).Distinct().Count() != 1)
            throw Failure(0, "underlying-time-unavailable");
        if (underlyingObservations.GroupBy(item => item.Time)
            .Any(group => group.Select(item => item.Price).Distinct().Count() != 1))
            throw Failure(0, "conflicting-underlying-observation");
        var underlyingSource = quotes.OrderByDescending(quote => quote.Observation!.Underlying.TimestampNanoseconds)
            .ThenBy(quote => quote.Symbol, StringComparer.Ordinal).First();
        var underlyingPrice = underlyingSource.UnderlyingPrice;
        var strikes = quotes.Select(quote => quote.Contract.Strike).Distinct().Order().ToArray();
        if (strikeRange is { } range)
        {
            var atm = Array.IndexOf(strikes, strikes.MinBy(strike => Math.Abs(strike - underlyingPrice)));
            var first = (int)Math.Max(0L, (long)atm - range);
            var last = (int)Math.Min(strikes.Length - 1L, (long)atm + range);
            strikes = strikes[first..(last + 1)];
            var keep = strikes.ToHashSet();
            quotes = quotes.Where(quote => keep.Contains(quote.Contract.Strike)).ToList();
        }
        var delayed = underlyingSource.Observation!.IsDelayed || quotes.Any(quote => quote.Observation!.IsDelayed);
        var feeds = quotes.Select(quote => quote.Observation!.Provenance.FeedLabel)
            .Append(underlyingSource.Observation.Provenance.FeedLabel).Distinct().Order(StringComparer.Ordinal);
        var provenance = ObservationProvenance(string.Join("; ", feeds), delayed);
        return new OptionChainSnapshot(
            Timestamp: quotes.Min(quote => quote.Timestamp),
            UnderlyingSymbol: underlying,
            UnderlyingPrice: underlyingPrice,
            Expiration: expiration,
            Strikes: strikes,
            Calls: quotes.Where(quote => quote.Contract.Right == OptionRight.Call).OrderBy(quote => quote.Contract.Strike).ToArray(),
            Puts: quotes.Where(quote => quote.Contract.Right == OptionRight.Put).OrderBy(quote => quote.Contract.Strike).ToArray(),
            InstrumentType: quotes[0].Contract.InstrumentType,
            Source: ProviderId)
        {
            Observation = new(_timeProvider.GetUtcNow(), provenance, references.PagesRead, snapshots.PagesRead)
            {
                Underlying = underlyingSource.Observation.Underlying,
                UnderlyingSourceSymbol = underlyingSource.Symbol
            }
        };
    }

    private OptionQuote MapQuote(OptionContractSpec contract, PolygonObserved<PolygonOptionSnapshotResult> item)
    {
        var result = item.Value;
        if (result.Details?.Ticker is not { } ticker
            || result.Ticker is { } topLevelTicker && !string.Equals(topLevelTicker, ticker, StringComparison.Ordinal))
            throw Failure(0, "snapshot-native-identity-mismatch");
        if (result.UnderlyingAsset is not { } underlying
            || !string.Equals(underlying.Ticker, contract.UnderlyingSymbol, StringComparison.OrdinalIgnoreCase))
            throw Failure(0, "underlying-identity-mismatch");
        if (underlying.Price is not > 0m)
            throw Failure(0, "underlying-price-unavailable");
        if (result.LastQuote is not { Bid: { } bid, Ask: { } ask, BidSize: { } bidSize, AskSize: { } askSize } quote)
            throw Failure(0, "quote-unavailable");
        if (bid < 0m || ask < 0m || bidSize < 0 || askSize < 0)
            throw Failure(0, "invalid-quote");
        if (result.LastTrade?.Price is < 0m || result.Day?.Close is < 0m || result.Day?.PreviousClose is < 0m
            || result.OpenInterest is < 0 || result.ImpliedVolatility is < 0m
            || result.Greeks?.Delta is < -1m or > 1m || result.Greeks?.Gamma is < 0m || result.Greeks?.Vega is < 0m)
            throw Failure(0, "invalid-market-observation");
        long? volume = null;
        if (result.Day?.Volume is { } reportedVolume)
        {
            if (reportedVolume < 0m || reportedVolume > long.MaxValue || decimal.Truncate(reportedVolume) != reportedVolume)
                throw Failure(0, "invalid-volume");
            volume = (long)reportedVolume;
        }

        var quoteEvidence = Component(quote.LastUpdated, quote.Timeframe, item.ReceivedAt);
        if (quoteEvidence.SourceTimestamp is not { } timestamp)
            throw Failure(0, "quote-time-unavailable");
        var underlyingEvidence = Component(underlying.LastUpdated, underlying.Timeframe, item.ReceivedAt);
        var tradeEvidence = result.LastTrade is { } trade
            ? Component(trade.SipTimestamp, trade.Timeframe, item.ReceivedAt) : null;
        var dayEvidence = result.Day is { } day
            ? Component(day.LastUpdated, null, item.ReceivedAt) : null;
        var delayed = quoteEvidence.IsDelayed || underlyingEvidence.IsDelayed || tradeEvidence?.IsDelayed == true
            || item.Status == "DELAYED";
        var feed = $"Quote: {FeedLabel(quoteEvidence.Timeframe)}; Underlying: {FeedLabel(underlyingEvidence.Timeframe)}";
        if (item.Status == "DELAYED")
            feed += "; Response: DELAYED";
        return new OptionQuote(
            Timestamp: timestamp, Symbol: ticker, Contract: contract,
            BidPrice: bid, BidSize: bidSize, AskPrice: ask, AskSize: askSize,
            UnderlyingPrice: underlying.Price.Value,
            LastPrice: result.LastTrade?.Price,
            ImpliedVolatility: result.ImpliedVolatility,
            Delta: result.Greeks?.Delta, Gamma: result.Greeks?.Gamma,
            Theta: result.Greeks?.Theta, Vega: result.Greeks?.Vega,
            OpenInterest: result.OpenInterest, Volume: volume, Source: ProviderId)
        {
            Observation = new(item.ReceivedAt, ObservationProvenance(feed, delayed), quoteEvidence,
                underlyingEvidence, tradeEvidence, dayEvidence)
            {
                ResponseStatus = item.Status,
                DailyClose = result.Day?.Close,
                PreviousClose = result.Day?.PreviousClose,
                RequestId = item.RequestId is { Length: > 0 and <= 128 } id &&
                    id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
                    (string.IsNullOrEmpty(_apiKey) || !id.Contains(_apiKey, StringComparison.Ordinal)) ? id : null
            }
        };
    }

    private ProviderProvenanceSource ObservationProvenance(string feed, bool delayed)
    {
        var connection = ProviderRuntimeProvenance.Find(this);
        return new(ProviderId, connection?.Id, connection?.Environment ?? ProviderProvenanceLabels.Unknown,
            feed, "Entitlement not reported", "Source-timestamped options observations; collection is not atomic",
            ProviderPriority, Requests: 1, ResponsesWithData: 1,
            StaleResponses: delayed ? 1 : 0, StaleResponsesAccepted: delayed ? 1 : 0);
    }

    private static OptionObservationComponent Component(long? nanoseconds, string? timeframe, DateTimeOffset receipt)
    {
        if (timeframe is { Length: > 64 } || timeframe?.Any(char.IsControl) == true)
            throw Failure(0, "invalid-feed-timeframe");
        // Missing component timeframes remain unknown; response posture is retained separately.
        var feed = timeframe;
        if (nanoseconds is null)
            return new(null, null, feed);
        if (nanoseconds <= 0)
            throw Failure(0, "invalid-observation-time");
        var timestamp = DateTimeOffset.UnixEpoch.AddTicks(nanoseconds.Value / 100);
        if (timestamp > receipt.AddMinutes(5))
            throw Failure(0, "future-observation-time");
        return new(timestamp, nanoseconds, feed);
    }

    private static string FeedLabel(string? value) => value?.ToUpperInvariant() switch
    {
        "REAL-TIME" => "REAL-TIME",
        "DELAYED" => "DELAYED",
        _ => "Unknown"
    };
}
