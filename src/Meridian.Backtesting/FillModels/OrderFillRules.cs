using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// Order rules that do not depend on the kind of market data a fill model reads: what a stop
/// order becomes once triggered, and how a fill price is placed on an instrument's tick grid.
/// </summary>
internal static class OrderFillRules
{
    /// <summary>
    /// The order type to execute as on this event: a triggered stop-market executes as a market
    /// order and a triggered stop-limit as a limit order. An untriggered stop is not executable
    /// and returns <c>null</c>.
    /// </summary>
    public static OrderType? GetExecutableType(OrderType originalType, bool triggered)
    {
        return originalType switch
        {
            OrderType.Market => OrderType.Market,
            OrderType.Limit => OrderType.Limit,
            OrderType.StopMarket when triggered => OrderType.Market,
            OrderType.StopLimit when triggered => OrderType.Limit,
            _ => null
        };
    }

    /// <summary>
    /// Rounds <paramref name="price"/> to the nearest multiple of the symbol's tick size, with
    /// exact half-ticks going to the even multiple. A symbol with no positive tick size is
    /// returned unchanged.
    /// </summary>
    public static decimal SnapToTick(decimal price, string symbol, IReadOnlyDictionary<string, decimal>? tickSizes)
    {
        if (tickSizes is null || !tickSizes.TryGetValue(symbol, out var tickSize) || tickSize <= 0m)
            return price;
        return Math.Round(price / tickSize, MidpointRounding.ToEven) * tickSize;
    }
}
