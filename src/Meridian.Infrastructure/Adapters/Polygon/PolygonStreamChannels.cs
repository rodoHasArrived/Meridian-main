using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Bind subscriptions, replay and publication to the same asset-specific channel names.
/// Meridian uses compact OCC symbols and slash-separated pairs. Massive uses O: for
/// options and documents hyphenated pair requests, but can return slash-separated data.
/// </summary>
internal sealed class PolygonStreamChannels(string feed)
{
    public string? Trade { get; } = feed switch
    {
        PolygonFeeds.Crypto => "XT",
        PolygonFeeds.Forex => null,
        _ => "T"
    };
    public string Quote { get; } = feed switch
    {
        PolygonFeeds.Crypto => "XQ",
        PolygonFeeds.Forex => "C",
        _ => "Q"
    };
    public string Second { get; } = feed switch
    {
        PolygonFeeds.Crypto => "XAS",
        PolygonFeeds.Forex => "CAS",
        _ => "A"
    };
    public string Minute { get; } = feed switch
    {
        PolygonFeeds.Crypto => "XA",
        PolygonFeeds.Forex => "CA",
        _ => "AM"
    };

    public string Channel(string prefix, string symbol)
    {
        var ticker = feed switch
        {
            PolygonFeeds.Options => "O:" + symbol,
            PolygonFeeds.Forex or PolygonFeeds.Crypto => symbol.Replace('/', '-'),
            _ => symbol
        };
        return $"{prefix}.{ticker}";
    }

    public string[] Aggregates(string symbol) => [Channel(Second, symbol), Channel(Minute, symbol)];

    public string[] Quotes(string symbol, bool includeAggregates)
    {
        var channel = Channel(Quote, symbol);
        return includeAggregates ? [channel, .. Aggregates(symbol)] : [channel];
    }

    public string[] Trades(string symbol, bool includeAggregates)
    {
        if (Trade is null)
            throw new InvalidOperationException("Polygon forex has no trade stream.");
        var channel = Channel(Trade, symbol);
        return includeAggregates ? [channel, .. Aggregates(symbol)] : [channel];
    }

    public string Acknowledgment(string channels) =>
        feed is PolygonFeeds.Forex or PolygonFeeds.Crypto ? channels.Replace('/', '-') : channels;

    public MarketDataAssetClass Asset { get; } = feed switch
    {
        PolygonFeeds.Crypto => MarketDataAssetClass.Crypto,
        PolygonFeeds.Forex => MarketDataAssetClass.Forex,
        PolygonFeeds.Options => MarketDataAssetClass.Options,
        _ => MarketDataAssetClass.Equities
    };

    public string? SubscriptionSymbol(SymbolConfig config) =>
        StreamCapabilityProfiles.MatchesAsset(config, Asset) ? Normalize(config.Symbol?.Trim(), fromWire: false) : null;

    public string? EventSymbol(string prefix, JsonElement element)
    {
        var key = feed switch
        {
            PolygonFeeds.Crypto => "pair",
            PolygonFeeds.Forex => prefix == Quote ? "p" : "pair",
            _ => "sym"
        };
        return element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? Normalize(value.GetString(), fromWire: true) : null;
    }

    private string? Normalize(string? raw, bool fromWire)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > 32)
            return null;
        var symbol = raw.ToUpperInvariant();
        switch (feed)
        {
            case PolygonFeeds.Options:
                if (symbol.StartsWith("O:", StringComparison.Ordinal))
                    symbol = symbol[2..];
                else if (fromWire)
                    return null;
                return symbol.Length is >= 16 and <= 21 && symbol.All(char.IsAsciiLetterOrDigit) &&
                    SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, symbol, out _) &&
                    DateOnly.TryParseExact(symbol.AsSpan(symbol.Length - 15, 6), "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? symbol : null;
            case PolygonFeeds.Crypto:
            case PolygonFeeds.Forex:
                symbol = symbol.Replace('-', '/');
                var split = symbol.IndexOf('/');
                if (feed == PolygonFeeds.Forex)
                    return split == 3 && symbol.Length == 7 && symbol[..split].All(char.IsAsciiLetter) && symbol[4..].All(char.IsAsciiLetter)
                        ? symbol : null;
                return symbol.Length <= 20 && SecurityIdentifierNormalizer.IsMarketPair(symbol)
                    ? symbol : null;
            case PolygonFeeds.Stocks:
                return symbol.Length <= 20 && char.IsAsciiLetterOrDigit(symbol[0]) &&
                    symbol.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') &&
                    (symbol.Length < 16 || !SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, symbol, out _))
                    ? symbol : null;
            default:
                return null;
        }
    }
}
