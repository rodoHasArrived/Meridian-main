using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// Fallback fill model used when only OHLCV bar data is available.
/// Supports market, limit, stop-market, and stop-limit semantics with a
/// configurable midpoint slippage assumption. When <paramref name="spreadAware"/>
/// is enabled, slippage is scaled by the bar's intrabar volatility (range / midpoint),
/// simulating wider spreads in volatile conditions. The scaling formula is
/// <c>slippageBasisPoints × (1 + volatilityFactor × <paramref name="volatilityMultiplier"/>)</c>;
/// the default multiplier of 50 is an empirical calibration that maps a typical 1–2% intraday
/// bar range to a 50–100% slippage increase — adjust when calibrating against real microstructure data.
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
    decimal volatilityMultiplier = 50m,
    IReadOnlyDictionary<string, decimal>? tickSizes = null,
    decimal maxParticipationRate = 0m,
    FillConservatism conservatism = FillConservatism.Conservative) : IParticipationAwareFillModel
{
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
        var (trigger, price) = OrderFillRules.EvaluateBar(order, bar, conservatism);
        if (trigger.Action.IsResting)
        {
            return new OrderFillResult(
                order with { IsTriggered = trigger.IsTriggered },
                [],
                RemoveOrder: false,
                WasTriggered: trigger.NewlyTriggered);
        }

        if (price is not { } fillPrice)
        {
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

        if (trigger.Action.IsMarket)
            fillPrice = OrderFillRules.ApplySlippage(fillPrice, ComputeEffectiveSlippage(bar, fillPrice), isBuy);

        fillPrice = OrderFillRules.SnapToTick(fillPrice, order.Symbol, tickSizes);

        // Volume-constrained participation: cap fill at (bar.Volume * maxParticipationRate).
        // When the cap is active and partial fills are disabled, leave the order working.
        var remainingAbsolute = order.RemainingQuantity;
        var fillableAbsolute = Math.Min(ComputeFillableQuantity(remainingAbsolute, bar.Volume), Math.Max(availableVolume, 0L));

        if (fillableAbsolute == 0)
        {
            // Volume cap prevents any fill this bar — leave the order working.
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

        if (fillableAbsolute < remainingAbsolute && !BarTimeInForce.AllowsPartialFill(order))
        {
            // Volume cap would produce a partial fill but the order disallows it.
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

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
            order.AccountId);

        var newFilledQuantity = order.FilledQuantity + fillQuantitySigned;
        var isFullyFilled = Math.Abs(newFilledQuantity) >= Math.Abs(order.Quantity);
        // An immediate-or-cancel order keeps what filled and cancels the unfilled remainder
        // instead of staying working across later bars.
        var cancelRemainder = !isFullyFilled && BarTimeInForce.IsImmediate(order);
        var updated = order with
        {
            FilledQuantity = newFilledQuantity,
            CommissionCharged = order.CommissionCharged + commission,
            FilledNotional = order.FilledNotional + Math.Abs(fillQuantitySigned) * fillPrice,
            Status = isFullyFilled
                ? OrderStatus.Filled
                : cancelRemainder ? OrderStatus.Cancelled : OrderStatus.PartiallyFilled,
            IsTriggered = trigger.IsTriggered
        };

        return new OrderFillResult(
            updated,
            [fill],
            RemoveOrder: isFullyFilled || cancelRemainder,
            WasTriggered: trigger.NewlyTriggered);
    }

    /// <summary>
    /// Computes how many shares can be filled this bar.
    /// When <c>maxParticipationRate</c> is zero the full remaining
    /// quantity is returned (unconstrained mode, backward-compatible).
    /// </summary>
    private long ComputeFillableQuantity(long remainingAbsolute, long barVolume)
    {
        if (maxParticipationRate <= 0m)
            return remainingAbsolute;

        var barVolumeCap = (long)(barVolume * maxParticipationRate);
        return Math.Min(remainingAbsolute, barVolumeCap);
    }

    private decimal ComputeEffectiveSlippage(HistoricalBar bar, decimal referencePrice)
    {
        // When spread-aware mode is enabled, scale slippage by intrabar volatility.
        // Higher bar range relative to the reference price implies wider real-world spreads.
        if (!spreadAware || referencePrice <= 0m)
            return slippageBasisPoints;

        var volatilityFactor = (bar.High - bar.Low) / referencePrice; // e.g., 0.02 for a 2% bar range
        // volatilityMultiplier is a calibration factor (default 50×); see constructor doc.
        return slippageBasisPoints * (1m + volatilityFactor * volatilityMultiplier);
    }
}
