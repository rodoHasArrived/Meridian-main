using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Enums;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public partial class AlpacaMarketDataClient
{
    private bool SupportsSubscription(SymbolConfig cfg, string kind)
    {
        // STK + Equity is also the legacy untyped subscription. An explicit asset
        // selection must never fall through to an unrelated WebSocket.
        if (AssetClass == MarketDataAssetClass.News)
            return kind == "news";
        if (AssetClass == MarketDataAssetClass.Options && kind == "quotes" && cfg.Symbol == "*")
            return false;
        return StreamCapabilityProfiles.MatchesAsset(cfg, AssetClass);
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

    private TradeOrigin TradeProvenance(JsonElement element, DateTimeOffset time, long tradeId, byte remainder)
    {
        var date = AssetClass switch
        {
            MarketDataAssetClass.Crypto => DateOnly.FromDateTime(time.UtcDateTime),
            MarketDataAssetClass.Options => UsEquityTradeDate.CalendarDate(time),
            _ => UsEquityTradeDate.ResolveAlpaca(time)
        };
        return new(AlpacaStreamProfiles.FeedFor(Options, AssetClass), date,
            tradeId > 0 ? tradeId.ToString(CultureInfo.InvariantCulture) : null,
            element.TryGetProperty("z", out var tape) ? tape.GetString() : null)
        { NanosecondRemainder = remainder };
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
