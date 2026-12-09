using System.Globalization;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;

namespace Meridian.Infrastructure.Adapters.Polygon;

public sealed partial class PolygonOptionsChainProvider
{
    private static OptionContractSpec MapContract(PolygonContractReference reference, string symbol, DateOnly? requestedExpiration)
    {
        if (!string.Equals(reference.UnderlyingTicker, symbol, StringComparison.OrdinalIgnoreCase))
            throw Failure(ProviderSearchFailure.MalformedPayload, "Contract reference has a different underlying.");
        var (expiration, right, style, strike) = ReadTerms(reference);
        if (requestedExpiration.HasValue && expiration != requestedExpiration)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Contract reference has a different expiration.");
        ValidateNativeTicker(reference.Ticker, expiration, right, strike);

        // The reference API explicitly says a missing type conveys no classification.
        // Security Master's adjusted/settlement terms cannot be represented by this legacy
        // OptionContractSpec or its projection (which writes is_adjusted=false). Do not
        // manufacture that support from a multiplier, symbol shape, or a provider default.
        if (!string.Equals(reference.Type, "standard", StringComparison.OrdinalIgnoreCase)
            || reference.AdditionalUnderlyings is { Count: > 0 } || reference.SharesPerContract != 100m)
            throw Failure(ProviderSearchFailure.Unavailable, "Standard option deliverables are not verified or supported.");
        var instrumentType = ReadInstrumentType(reference, right, style);

        return new OptionContractSpec(symbol, strike, expiration, right, style,
            Multiplier: checked((ushort)reference.SharesPerContract.Value),
            Exchange: reference.PrimaryExchange ?? string.Empty,
            Currency: "USD", // This adapter's explicitly bounded US-listed vanilla option profile.
            OccSymbol: reference.Ticker, InstrumentType: instrumentType);
    }

    private static InstrumentType ReadInstrumentType(PolygonContractReference reference, OptionRight right, OptionStyle style)
    {
        InstrumentType? explicitType = reference.UnderlyingType?.ToLowerInvariant() switch
        {
            null => null,
            "equity" => InstrumentType.EquityOption,
            "index" => InstrumentType.IndexOption,
            _ => throw Failure(ProviderSearchFailure.Unavailable, "Option underlying classification is not supported.")
        };
        InstrumentType? cfiType = null;
        if (reference.Cfi is { } cfi)
        {
            // OCC ENCORE DDS Guide v5.7 (August 2026), pp. 3-4: option CFI positions
            // declare right, exercise, underlying class, settlement and standard settlement.
            // This is sourced classification, not a default for absent underlying_type.
            if (cfi.Length != 6 || cfi[0] != 'O'
                || cfi[1] != (right == OptionRight.Call ? 'C' : 'P')
                || cfi[2] != (style == OptionStyle.American ? 'A' : 'E'))
                throw Failure(ProviderSearchFailure.MalformedPayload, "Option CFI contradicts its contractual terms.");
            cfiType = cfi[3] switch
            {
                'S' => InstrumentType.EquityOption,
                'I' => InstrumentType.IndexOption,
                _ => throw Failure(ProviderSearchFailure.Unavailable, "Option CFI underlying class is not supported.")
            };
            if (cfi[5] != 'S' || cfi[4] != (cfiType == InstrumentType.EquityOption ? 'P' : 'C'))
                throw Failure(ProviderSearchFailure.Unavailable, "Option CFI settlement is not supported by the vanilla profile.");
        }
        if (explicitType.HasValue && cfiType.HasValue && explicitType != cfiType)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Option CFI and underlying classification disagree.");
        return explicitType ?? cfiType
            ?? throw Failure(ProviderSearchFailure.Unavailable, "Option underlying classification is not verified.");
    }

    private static (DateOnly Expiration, OptionRight Right, OptionStyle Style, decimal Strike) ReadTerms(PolygonContractDetails details)
    {
        if (!DateOnly.TryParseExact(details.ExpirationDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiration)
            || details.StrikePrice is not > 0m)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Option expiration or strike is missing or invalid.");
        var right = details.ContractType?.ToLowerInvariant() switch
        {
            "call" => OptionRight.Call,
            "put" => OptionRight.Put,
            _ => throw Failure(ProviderSearchFailure.Unavailable, "Option right is missing or unsupported.")
        };
        var style = details.ExerciseStyle?.ToLowerInvariant() switch
        {
            "american" => OptionStyle.American,
            "european" => OptionStyle.European,
            _ => throw Failure(ProviderSearchFailure.Unavailable, "Option exercise style is missing or unsupported.")
        };
        return (expiration, right, style, details.StrikePrice.Value);
    }

    private static void ValidateNativeTicker(string? ticker, DateOnly expiration, OptionRight right, decimal strike)
    {
        if (ticker is not { Length: >= 18 and <= 40 } || !ticker.StartsWith("O:", StringComparison.Ordinal))
            throw Failure(ProviderSearchFailure.MalformedPayload, "Native option identity is missing or invalid.");
        var root = ticker.AsSpan(2, ticker.Length - 17);
        foreach (var ch in root)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '.')
                throw Failure(ProviderSearchFailure.MalformedPayload, "Native option root is invalid.");
        }
        if (!ticker.AsSpan(ticker.Length - 15, 6).SequenceEqual(expiration.ToString("yyMMdd", CultureInfo.InvariantCulture))
            || ticker[^9] != (right == OptionRight.Call ? 'C' : 'P')
            || !long.TryParse(ticker.AsSpan(ticker.Length - 8), NumberStyles.None, CultureInfo.InvariantCulture, out var nativeStrike)
            || nativeStrike / 1000m != strike)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Native option identity contradicts contractual terms.");
    }

    private static string GetRequestedTicker(OptionContractSpec contract)
    {
        // A caller's native identity is authoritative. Legacy requests without one can name
        // only an exactly representable OCC contract, which is still verified via reference.
        string ticker;
        if (!string.IsNullOrWhiteSpace(contract.OccSymbol))
        {
            ticker = contract.OccSymbol.Replace(" ", string.Empty, StringComparison.Ordinal);
            if (!ticker.StartsWith("O:", StringComparison.Ordinal))
                ticker = "O:" + ticker;
        }
        else
        {
            if (contract.Strike > 99_999.999m)
                throw Failure(ProviderSearchFailure.Unavailable, "Requested strike cannot be represented by an OCC identity.");
            var scaled = contract.Strike * 1000m;
            if (scaled != decimal.Truncate(scaled) || scaled > 99_999_999m)
                throw Failure(ProviderSearchFailure.Unavailable, "Requested strike cannot be represented by an OCC identity.");
            ticker = $"O:{contract.UnderlyingSymbol.Trim().ToUpperInvariant()}{contract.Expiration.ToString("yyMMdd", CultureInfo.InvariantCulture)}" +
                     $"{(contract.Right == OptionRight.Call ? 'C' : 'P')}{((long)scaled).ToString("D8", CultureInfo.InvariantCulture)}";
        }
        ValidateNativeTicker(ticker, contract.Expiration, contract.Right, contract.Strike);
        return ticker;
    }

    private static OptionChainSnapshot MapToChainSnapshot(
        string symbol, DateOnly expiration, IReadOnlyDictionary<string, OptionContractSpec> contracts,
        IReadOnlyList<PolygonOptionSnapshotResult> results, int? strikeRange, DateTimeOffset retrievedAt, CancellationToken ct)
    {
        var quotes = new List<OptionQuote>(results.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in results)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Details?.Ticker is not { } ticker)
                throw Failure(ProviderSearchFailure.MalformedPayload, "Snapshot has no native contract identity.");
            if (!seen.Add(ticker))
                throw Failure(ProviderSearchFailure.MalformedPayload, "Snapshot repeats a native contract identity.");
            if (!contracts.TryGetValue(ticker, out var contract))
                throw Failure(ProviderSearchFailure.IncompleteResponse, "Snapshot identity has no verified reference contract.");
            quotes.Add(MapToOptionQuote(contract, result, retrievedAt, result.RequestId));
        }
        if (seen.Count != contracts.Count)
            throw Failure(ProviderSearchFailure.IncompleteResponse, "Snapshot is missing reference contracts.");
        if (quotes.Select(q => q.Contract.InstrumentType).Distinct().Count() != 1)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Snapshot mixes underlying instrument classifications.");

        // Components may have been observed at different instants during pagination. Choose
        // an actual underlying observation and retain its time; never call receipt time real-time.
        var latestUnderlying = quotes.OrderByDescending(q => q.Observation!.Underlying?.UnixNanoseconds).First();
        var underlyingObservation = latestUnderlying.Observation!.Underlying;
        if (underlyingObservation?.UnixNanoseconds is { } underlyingNanoseconds
            && quotes.Any(q => q.Observation!.Underlying?.UnixNanoseconds == underlyingNanoseconds
                            && q.UnderlyingPrice != latestUnderlying.UnderlyingPrice))
            throw Failure(ProviderSearchFailure.MalformedPayload, "Underlying observations disagree at the same source time.");
        if (underlyingObservation?.UnixNanoseconds is null
            && quotes.Any(q => q.UnderlyingPrice != latestUnderlying.UnderlyingPrice))
            throw Failure(ProviderSearchFailure.Unavailable, "Undated underlying prices cannot establish a chain price.");

        var strikes = quotes.Select(q => q.Contract.Strike).Distinct().OrderBy(s => s).ToArray();
        if (strikeRange.HasValue)
        {
            var selected = strikes.OrderBy(s => Math.Abs(s - latestUnderlying.UnderlyingPrice)).ThenBy(s => s)
                .Take(checked(strikeRange.Value * 2 + 1)).ToHashSet();
            quotes = quotes.Where(q => selected.Contains(q.Contract.Strike)).ToList();
            strikes = selected.OrderBy(s => s).ToArray();
        }

        return new OptionChainSnapshot(
            Timestamp: quotes.Min(q => q.Timestamp),
            UnderlyingSymbol: symbol, UnderlyingPrice: latestUnderlying.UnderlyingPrice,
            Expiration: expiration, Strikes: strikes,
            Calls: quotes.Where(q => q.Contract.Right == OptionRight.Call).OrderBy(q => q.Contract.Strike).ToArray(),
            Puts: quotes.Where(q => q.Contract.Right == OptionRight.Put).OrderBy(q => q.Contract.Strike).ToArray(),
            InstrumentType: latestUnderlying.Contract.InstrumentType, Source: "polygon")
        {
            Observation = new OptionObservationProvenance(retrievedAt, Underlying: underlyingObservation)
        };
    }

    private static OptionQuote MapToOptionQuote(
        OptionContractSpec contract, PolygonOptionSnapshotResult result, DateTimeOffset retrievedAt, string? requestId)
    {
        if (result.Details is not { } details || !string.Equals(details.Ticker, contract.OccSymbol, StringComparison.Ordinal)
            || result.Ticker is not null && !string.Equals(result.Ticker, details.Ticker, StringComparison.Ordinal))
            throw Failure(ProviderSearchFailure.MalformedPayload, "Snapshot contract identity is missing or contradictory.");
        var terms = ReadTerms(details);
        if (terms.Expiration != contract.Expiration || terms.Right != contract.Right || terms.Style != contract.Style
            || terms.Strike != contract.Strike || details.SharesPerContract != contract.Multiplier)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Snapshot contradicts verified contract economics.");
        if (result.UnderlyingAsset is not { } underlying)
            throw Failure(ProviderSearchFailure.Unavailable, "Snapshot has no underlying observation.");
        if (!string.Equals(underlying.Ticker, contract.UnderlyingSymbol, StringComparison.OrdinalIgnoreCase))
            throw Failure(ProviderSearchFailure.MalformedPayload, "Snapshot underlying identity is missing or contradictory.");
        if (underlying.Price is not > 0m)
            throw Failure(ProviderSearchFailure.Unavailable, "Snapshot has no usable underlying price.");

        var quote = result.LastQuote;
        var trade = result.LastTrade;
        var day = result.Day;
        if (quote?.Bid < 0m || quote?.Ask < 0m || quote?.BidSize < 0 || quote?.AskSize < 0
            || trade?.Price < 0m || day?.Close < 0m || day?.PreviousClose < 0m
            || day?.Volume < 0m || day?.Volume > long.MaxValue || result.OpenInterest < 0
            || result.ImpliedVolatility < 0m)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Snapshot has a negative or out-of-range financial observation.");
        if (day?.Volume is { } volume && decimal.Truncate(volume) != volume)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Option volume is not an integral contract count.");

        var quoteTime = ObservationTime(quote?.LastUpdated, retrievedAt);
        var tradeTime = ObservationTime(trade?.SipTimestamp, retrievedAt);
        var dayTime = ObservationTime(day?.LastUpdated, retrievedAt);
        var underlyingTime = ObservationTime(underlying.LastUpdated, retrievedAt);
        if ((quote?.Bid is not null || quote?.Ask is not null) && quoteTime is null
            || trade?.Price is not null && tradeTime is null || day?.Close is not null && dayTime is null)
            throw Failure(ProviderSearchFailure.Unavailable, "A priced option component has no source observation time.");
        var timestamp = quoteTime ?? (trade?.Price is not null ? tradeTime : null) ?? dayTime
            ?? throw Failure(ProviderSearchFailure.Unavailable, "Snapshot has no source option observation time.");

        return new OptionQuote(timestamp, details.Ticker!, contract,
            BidPrice: quote?.Bid, BidSize: quote?.BidSize, AskPrice: quote?.Ask, AskSize: quote?.AskSize,
            UnderlyingPrice: underlying.Price.Value, LastPrice: trade?.Price,
            ImpliedVolatility: result.ImpliedVolatility, Delta: result.Greeks?.Delta, Gamma: result.Greeks?.Gamma,
            Theta: result.Greeks?.Theta, Vega: result.Greeks?.Vega, OpenInterest: result.OpenInterest,
            Volume: day?.Volume is { } count ? (long)count : null, Source: "polygon")
        {
            Observation = new OptionObservationProvenance(retrievedAt,
                Quote: quote is null ? null : new(quoteTime, quote.LastUpdated, quote.Timeframe),
                Trade: trade is null ? null : new(tradeTime, trade.SipTimestamp, trade.Timeframe),
                Underlying: new(underlyingTime, underlying.LastUpdated, underlying.Timeframe),
                DailyBar: day is null ? null : new(dayTime, day.LastUpdated, null),
                DailyClose: day?.Close, PreviousClose: day?.PreviousClose,
                OpenInterestSession: null, RequestId: requestId)
        };
    }

    private static DateTimeOffset? ObservationTime(long? nanoseconds, DateTimeOffset retrievedAt)
    {
        if (nanoseconds is null)
            return null;
        // A millisecond or microsecond epoch accidentally read as nanoseconds would land in
        // 1970. Options snapshots are not pre-2000 observations. Preserve the full raw long
        // in metadata; DateTimeOffset itself has only 100-nanosecond tick resolution.
        if (nanoseconds < 946_684_800_000_000_000L)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Source timestamp is not a plausible nanosecond epoch.");
        var time = DateTimeOffset.UnixEpoch.AddTicks(nanoseconds.Value / 100);
        if (time > retrievedAt.AddMinutes(5))
            throw Failure(ProviderSearchFailure.MalformedPayload, "Source observation is unexpectedly in the future.");
        return time;
    }
}
