using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// How an order is triggered and priced against one OHLCV bar. Both bar-based fill models
/// (<see cref="BarMidpointFillModel"/> and <see cref="MarketImpactFillModel"/>) use these rules;
/// each then applies its own slippage, impact, volume cap and rounding to the price returned here.
/// </summary>
internal static class BarOrderPricing
{
    /// <summary>
    /// Whether the order is live on this bar. An order without a stop price is live when it is a
    /// market or limit order. A buy stop triggers when the bar's high reaches the stop, a sell
    /// stop when the bar's low does; a bare touch triggers.
    /// </summary>
    public static bool IsTriggered(Order order, HistoricalBar bar, bool isBuy)
    {
        if (order.StopPrice is null)
            return order.Type is OrderType.Market or OrderType.Limit;

        return isBuy
            ? bar.High >= order.StopPrice.Value
            : bar.Low <= order.StopPrice.Value;
    }

    /// <summary>
    /// Resolves the price the order executes at on this bar before any slippage or impact.
    /// Returns <c>false</c> when the order does not execute on this bar.
    /// </summary>
    /// <param name="executableType">
    /// <see cref="OrderType.Market"/> or <see cref="OrderType.Limit"/>, from
    /// <see cref="OrderFillRules.GetExecutableType"/>.
    /// </param>
    /// <param name="newlyTriggered">The order's stop triggered on this bar, not an earlier one.</param>
    /// <param name="takesSlippage">
    /// <c>true</c> for market and stop-market executions, which the caller moves against the
    /// order by its slippage. Limit executions are priced exactly and take none.
    /// </param>
    public static bool TryResolveReferencePrice(
        HistoricalBar bar,
        Order order,
        OrderType executableType,
        bool isBuy,
        bool newlyTriggered,
        FillConservatism conservatism,
        out decimal price,
        out bool takesSlippage)
    {
        price = 0m;
        takesSlippage = false;

        switch (executableType)
        {
            case OrderType.Market:
                takesSlippage = true;

                // A stop-market order that triggers inside this bar must not execute at the bar
                // midpoint — that can beat the stop price, which is impossible live. Anchor the
                // fill to the worse of the stop and the open (gaps fill at the open). Plain
                // market orders (and stops triggered on an earlier bar) keep midpoint semantics.
                if (conservatism == FillConservatism.Conservative
                    && order.Type is OrderType.StopMarket
                    && newlyTriggered
                    && order.StopPrice is { } stop)
                {
                    price = isBuy ? Math.Max(stop, bar.Open) : Math.Min(stop, bar.Open);
                    return true;
                }

                // Midpoint is defined as (Open + Close) / 2 — the bar's open-to-close centre —
                // rather than the OHLC midpoint ((High + Low) / 2). This models fills executing
                // somewhere in the middle of the bar's price path, not at its intrabar extreme.
                price = (bar.Open + bar.Close) / 2m;
                return true;

            case OrderType.Limit:
                var limitPrice = order.LimitPrice!.Value;

                if (conservatism == FillConservatism.Conservative)
                {
                    if (order.Type == OrderType.StopLimit && newlyTriggered)
                        return TryResolveConservativeTriggerBarStopLimit(bar, order.StopPrice!.Value, limitPrice, isBuy, out price);
                    return TryResolveConservativeLimit(bar, limitPrice, isBuy, out price);
                }

                if (isBuy && bar.Low > limitPrice)
                    return false;
                if (!isBuy && bar.High < limitPrice)
                    return false;
                price = limitPrice;
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Moves <paramref name="price"/> against the order by <paramref name="slippageBasisPoints"/>:
    /// up for a buy, down for a sell.
    /// </summary>
    public static decimal ApplySlippage(decimal price, decimal slippageBasisPoints, bool isBuy)
    {
        var slip = price * (slippageBasisPoints / 10_000m);
        return isBuy ? price + slip : price - slip;
    }

    /// <summary>
    /// Conservative resting-limit semantics: a bar that opens through the limit fills at the open;
    /// otherwise the bar must trade strictly through the limit — a bare touch leaves the order
    /// working (queue-position risk).
    /// </summary>
    private static bool TryResolveConservativeLimit(HistoricalBar bar, decimal limitPrice, bool isBuy, out decimal fillPrice)
    {
        fillPrice = 0m;

        if (isBuy)
        {
            if (bar.Open <= limitPrice)
            {
                fillPrice = bar.Open;
                return true;
            }
            if (bar.Low < limitPrice)
            {
                fillPrice = limitPrice;
                return true;
            }
            return false;
        }

        if (bar.Open >= limitPrice)
        {
            fillPrice = bar.Open;
            return true;
        }
        if (bar.High > limitPrice)
        {
            fillPrice = limitPrice;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Conservative stop-limit semantics for the bar in which the stop first triggers.
    /// The trigger price is the worse of the stop and the open (gaps trigger at the open). When the
    /// limit is marketable at that trigger the fill is priced at the worst in-range price the limit
    /// permits; when the bar opened beyond the limit the order stays working (already triggered) and
    /// is handled as a resting limit on later bars.
    /// </summary>
    private static bool TryResolveConservativeTriggerBarStopLimit(HistoricalBar bar, decimal stopPrice, decimal limitPrice, bool isBuy, out decimal fillPrice)
    {
        fillPrice = 0m;

        if (isBuy)
        {
            var triggerPrice = Math.Max(stopPrice, bar.Open);
            if (limitPrice < triggerPrice)
                return false;
            fillPrice = Math.Min(limitPrice, bar.High);
            return true;
        }

        var sellTriggerPrice = Math.Min(stopPrice, bar.Open);
        if (limitPrice > sellTriggerPrice)
            return false;
        fillPrice = Math.Max(limitPrice, bar.Low);
        return true;
    }
}
