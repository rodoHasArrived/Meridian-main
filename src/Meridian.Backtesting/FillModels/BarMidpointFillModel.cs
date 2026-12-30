using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.FSharp.Trading;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// Fallback fill model used when only OHLCV bar data is available.
/// Supports market, limit, stop-market, and stop-limit semantics with a
/// configurable midpoint slippage assumption. When <paramref name="spreadAware"/>
/// is enabled, slippage is scaled by the bar's intrabar volatility (range / reference price),
/// simulating wider spreads in volatile conditions. The scaling formula is
/// <c>slippageBasisPoints × (1 + volatilityFactor × <paramref name="volatilityMultiplier"/>)</c>.
/// The engine passes <see cref="BacktestRequest.SlippageVolatilityMultiplier"/>; its default of 50
/// is an empirical calibration that maps a typical 1–2% intraday bar range to a 50–100% slippage
/// increase, and zero charges exactly the stated basis points.
/// When <paramref name="tickSizes"/> is provided, fill prices are rounded to the
/// instrument's tick grid before being returned.
/// When <paramref name="maxParticipationRate"/> is greater than zero, the fill is
/// capped at that fraction of the bar's traded volume. Orders that exceed the cap
/// and have <see cref="Order.AllowPartialFills"/> set to <c>true</c> receive a
/// partial fill; orders with partial fills disabled are left unfilled for the bar.
/// <paramref name="conservatism"/> selects between conservative limit/stop semantics
/// (trade-through limits, gap-aware stop pricing — the default) and the legacy optimistic
/// touch-fill behaviour; see <see cref="FillConservatism"/> for the exact rules.
/// </summary>
internal sealed class BarMidpointFillModel(
    ICommissionModel commissionModel,
    decimal slippageBasisPoints = 5m,
    bool spreadAware = false,
    decimal volatilityMultiplier = BacktestDefaults.SlippageVolatilityMultiplier,
    IReadOnlyDictionary<string, decimal>? tickSizes = null,
    decimal maxParticipationRate = 0m,
    FillConservatism conservatism = FillConservatism.Conservative) : IParticipationAwareFillModel
{
    internal ReplayTickHistory? TickHistory { get; init; }

    public OrderFillResult TryFill(Order order, MarketEvent evt) => TryFill(order, evt, long.MaxValue);

    public OrderFillResult TryFill(Order order, MarketEvent evt, long availableVolume)
    {
        if (evt.Payload is not HistoricalBar bar)
            return new OrderFillResult(order, [], RemoveOrder: false);
        if (!bar.Symbol.Equals(order.Symbol, StringComparison.OrdinalIgnoreCase))
            return new OrderFillResult(order, [], RemoveOrder: false);
        if (order.IsComplete || order.HasEndedUnfilled())
            return new OrderFillResult(order, [], RemoveOrder: true);

        var isBuy = order.Quantity > 0;
        var (trigger, price, bound, slippage) = OrderFillRules.EvaluateBar(order, bar, conservatism,
            slippageBasisPoints, spreadAware ? volatilityMultiplier : 0m);
        if (price is not { } raw || bar.TradedQuantity is not { } volume)
            return BarTimeInForce.NoFillThisBar(order, trigger);

        var tick = OrderFillRules.TickAt(order.Symbol, tickSizes, TickHistory, evt.Timestamp);
        if (FillPricing.Replay(isBuy, bound, raw, tick).ExecutablePrice is not { } fillPrice)
            return BarTimeInForce.NoFillThisBar(order, trigger);

        var fillableAbsolute = FillLiquidity.BarQuantityExact(order.RemainingQuantity, volume,
            availableVolume, maxParticipationRate, BarTimeInForce.AllowsPartialFill(order));
        if (fillableAbsolute == 0)
            return BarTimeInForce.NoFillThisBar(order, trigger);

        var fillQuantitySigned = isBuy ? fillableAbsolute : -fillableAbsolute;
        var commission = OrderCommission.CalculateIncrement(commissionModel, order, fillQuantitySigned, fillPrice);
        var fill = new FillEvent(
            Guid.NewGuid(),
            order.OrderId,
            order.Symbol,
            fillQuantitySigned,
            fillPrice,
            commission,
            evt.Timestamp,
            order.AccountId, order.TargetLotId);

        return BarTimeInForce.AfterAttempt(order, trigger, [fill], fillQuantitySigned,
            order.CommissionCharged + commission,
            order.FilledNotional + Math.Abs(fillQuantitySigned) * fillPrice) with
        { SlippageBasisPoints = slippage };
    }
}
