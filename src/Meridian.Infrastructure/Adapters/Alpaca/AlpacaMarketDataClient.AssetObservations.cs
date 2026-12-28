using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Enums;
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
        if (cfg.InstrumentType != InstrumentType.Equity && !SupportedInstrumentTypes.Contains(cfg.InstrumentType))
            return false;
        return cfg.SecurityType?.Trim().ToUpperInvariant() switch
        {
            "CRYPTO" => AssetClass == MarketDataAssetClass.Crypto,
            "OPT" or "IND_OPT" => AssetClass == MarketDataAssetClass.Options,
            "STK" or null or "" => true,
            _ => false
        };
    }

    private string AssetStreamId => AssetClass == MarketDataAssetClass.Equities ? "ALPACA" :
        $"ALPACA:{AssetClass}:{AlpacaStreamProfiles.FeedFor(Options, AssetClass)}";

    private decimal? CryptoQuantity(JsonElement element, string field)
    {
        if (AssetClass != MarketDataAssetClass.Crypto)
            return null;
        var value = element.GetProperty(field);
        var amount = value.GetDecimal();
        if (amount < 0 || amount > long.MaxValue || field == "s" && amount == 0)
            throw new JsonException();
        // Decimal parsing can round quantities below its supported scale. Reject those
        // rather than certifying an inferred zero or a rounded value as venue evidence.
        var text = value.GetRawText();
        if (text.Length > 28 || text.Contains('e', StringComparison.OrdinalIgnoreCase))
        {
            using var projected = JsonDocument.Parse(amount.ToString("G29", CultureInfo.InvariantCulture));
            if (!JsonElement.DeepEquals(value, projected.RootElement))
                throw new JsonException();
        }
        return amount;
    }

    private AggressorSide TakerSide(JsonElement element) =>
        AssetClass == MarketDataAssetClass.Crypto && element.TryGetProperty("tks", out var side)
            ? side.GetString() switch
            {
                "B" => AggressorSide.Buy,
                "S" => AggressorSide.Sell,
                _ => throw new JsonException()
            }
            : AggressorSide.Unknown;

    private string[]? TradeConditions(JsonElement element)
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
            ExactBidSize = bid,
            ExactAskSize = ask
        };
    }
}
