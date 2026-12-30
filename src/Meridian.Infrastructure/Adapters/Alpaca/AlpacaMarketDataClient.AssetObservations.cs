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

    private string[]? ReadConditions(JsonElement element)
    {
        if (!element.TryGetProperty("c", out var conditions))
            return null;
        if (AssetClass == MarketDataAssetClass.Options)
            return [RequiredText(element, "c")];
        return conditions.EnumerateArray().Select(value => value.GetString() ?? throw new JsonException()).ToArray();
    }

    private TradeOrigin TradeProvenance(JsonElement element, DateTimeOffset time, long tradeId)
    {
        var date = AssetClass switch
        {
            MarketDataAssetClass.Crypto => DateOnly.FromDateTime(time.UtcDateTime),
            MarketDataAssetClass.Options => UsEquityTradeDate.CalendarDate(time),
            _ => UsEquityTradeDate.ResolveAlpaca(time)
        };
        return new(AlpacaStreamProfiles.FeedFor(Options, AssetClass), date,
            tradeId > 0 ? tradeId.ToString(CultureInfo.InvariantCulture) : null,
            element.TryGetProperty("z", out var tape) ? tape.GetString() : null);
    }

    // TryReadSourceTime has validated the RFC 3339 timestamp and retained the
    // first seven fractional digits. Alpaca can distinguish quotes inside a tick.
    private static byte QuoteNanosecondRemainder(JsonElement element)
    {
        var text = element.GetProperty("t").GetString()!;
        if (text[19] != '.')
            return 0;
        var fraction = text.AsSpan(20, text.Length - 20 - (text[^1] == 'Z' ? 1 : 6));
        return fraction.Length switch
        {
            <= 7 => 0,
            8 => (byte)((fraction[7] - '0') * 10),
            9 => (byte)((fraction[7] - '0') * 10 + fraction[8] - '0'),
            _ => throw new JsonException("Unsupported quote timestamp precision.")
        };
    }

    private QuoteOrigin QuoteProvenance(JsonElement element, decimal? bid, decimal? ask)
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
                ? RequiredText(element, "c") : null,
            RawConditions = AssetClass == MarketDataAssetClass.Equities ? ReadConditions(element) : null,
            TapeCode = AssetClass == MarketDataAssetClass.Equities && element.TryGetProperty("z", out _)
                ? RequiredText(element, "z") : null,
            NanosecondRemainder = QuoteNanosecondRemainder(element),
            ExactBidSize = bid,
            ExactAskSize = ask
        };
    }
}
