using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Enums;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public partial class AlpacaMarketDataClient
{
    /// <inheritdoc/>
    public bool CanServeSubscription(SymbolConfig symbol) => IsSubscriptionAvailable &&
        ((symbol.SubscribeTrades && SupportsSubscription(symbol, "trades")) ||
         (symbol.SubscribeDepth && Options.SubscribeQuotes && SupportsSubscription(symbol, "quotes")));

    protected virtual bool SupportsSymbol(SymbolConfig symbol) => StreamCapabilityProfiles.MatchesAsset(symbol, AssetClass);

    private bool SupportsSubscription(SymbolConfig cfg, string kind)
    {
        // STK + Equity is also the legacy untyped subscription. An explicit asset
        // selection must never fall through to an unrelated WebSocket.
        if (AssetClass == MarketDataAssetClass.News)
            return kind == "news";
        if (AssetClass == MarketDataAssetClass.Options && kind == "quotes" && cfg.Symbol == "*")
            return false;
        return SupportsSymbol(cfg);
    }

    private string AssetStreamId => AssetClass == MarketDataAssetClass.Equities ? "ALPACA" :
        $"ALPACA:{AssetClass}:{AlpacaStreamProfiles.FeedFor(Options, AssetClass)}";

    private decimal? CryptoQuantity(JsonElement element, string field) =>
        AssetClass == MarketDataAssetClass.Crypto
            ? StreamingQuantity.Read(element.GetProperty(field), positive: field == "s")
            : null;

    private AggressorSide TakerSide(JsonElement element) =>
        AssetClass == MarketDataAssetClass.Crypto && element.TryGetProperty("tks", out var side)
            ? side.GetString() switch
            {
                "B" => AggressorSide.Buy,
                "S" => AggressorSide.Sell,
                _ => throw new JsonException()
            }
            : AggressorSide.Unknown;

    // A single space can be a native option condition. Identifiers such as
    // symbols and venues still require nonblank text.
    private static string OptionCondition(JsonElement element) =>
        element.GetProperty("c").GetString() == " " ? " " : RequiredText(element, "c");

    private string[]? ReadConditions(JsonElement element)
    {
        if (!element.TryGetProperty("c", out var conditions))
            return null;
        if (AssetClass == MarketDataAssetClass.Options)
            return [OptionCondition(element)];
        return conditions.EnumerateArray().Select(value => value.GetString() ?? throw new JsonException()).ToArray();
    }

    // The v2 stream does not promise the historical trades field f. Never fill
    // it from a previous print, the exchange code or a guessed ID range.
    private static string? ReadUtpFacility(JsonElement row, string feed, string? venue, string? tape)
    {
        if (!TradeOrigin.UsesUtpFacility(feed, venue, tape) || !row.TryGetProperty("f", out var value))
            return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: 1 } code ||
            char.IsControl(code[0]))
            throw new JsonException("Invalid SIP reporting facility.");
        return code;
    }

    private TradeOrigin TradeProvenance(JsonElement element, DateTimeOffset time, long tradeId, byte remainder, string? venue)
    {
        var date = AssetClass switch
        {
            MarketDataAssetClass.Crypto => DateOnly.FromDateTime(time.UtcDateTime),
            MarketDataAssetClass.Options => UsEquityTradeDate.CalendarDate(time),
            _ => UsEquityTradeDate.ResolveAlpaca(time)
        };
        var feed = AlpacaStreamProfiles.FeedFor(Options, AssetClass);
        var tape = element.TryGetProperty("z", out var value) ? value.GetString() : null;
        return new(feed, date, tradeId > 0 ? tradeId.ToString(CultureInfo.InvariantCulture) : null, tape)
        {
            NanosecondRemainder = remainder,
            ReportingFacilityCode = ReadUtpFacility(element, feed, venue, tape)
        };
    }

    private QuoteOrigin QuoteProvenance(JsonElement element, decimal? bid, decimal? ask, byte remainder)
    {
        var unit = AssetClass switch
        {
            MarketDataAssetClass.Crypto => QuoteSizeUnit.BaseAsset,
            MarketDataAssetClass.Options => QuoteSizeUnit.Contracts,
            _ => QuoteSizeUnit.RoundLots
        };
        return new(AlpacaStreamProfiles.FeedFor(Options, AssetClass), unit, null, null, null, null, null, null)
        {
            BidExchangeCode = element.TryGetProperty("bx", out var bidVenue) ? bidVenue.GetString() : null,
            AskExchangeCode = element.TryGetProperty("ax", out var askVenue) ? askVenue.GetString() : null,
            ConditionCode = AssetClass == MarketDataAssetClass.Options && element.TryGetProperty("c", out _)
                ? OptionCondition(element) : null,
            RawConditions = AssetClass == MarketDataAssetClass.Equities ? ReadConditions(element) : null,
            TapeCode = AssetClass == MarketDataAssetClass.Equities && element.TryGetProperty("z", out _)
                ? RequiredText(element, "z") : null,
            NanosecondRemainder = remainder,
            ExactBidSize = bid,
            ExactAskSize = ask
        };
    }
}
