using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// Fill model that simulates realistic market impact for large orders.
/// Uses a square-root market impact formula: impact = impactCoefficient * sqrt(orderQty / barVolume).
/// Fills are split into multiple partial fills to simulate time-slicing through bar volume.
/// Order types and triggers follow <see cref="OrderFillRules"/>, the same rules as <see cref="BarMidpointFillModel"/>.
/// </summary>
internal sealed class MarketImpactFillModel(
    ICommissionModel commissionModel,
    decimal impactCoefficient = 0.1m,
    decimal slippageBasisPoints = 5m,
    int maxPartialFills = 5,
    decimal maxParticipationRate = 0m,
    FillConservatism conservatism = FillConservatism.Conservative) : IParticipationAwareFillModel
{
    /// <summary>
    /// Upper bound on the square-root impact fraction. Without a bound, a thin bar (for example
    /// 200 shares against a volume of 2) yields impact of 100% or more, which drives a sell fill
    /// price to zero or below and corrupts cash and P&amp;L. Half the base price is already far
    /// beyond any realistic single-bar impact, so the cap only guards degenerate inputs.
    /// </summary>
    internal const decimal MaxImpactFraction = 0.5m;

    private readonly decimal _maxParticipationRate = Math.Clamp(maxParticipationRate, 0m, 1m);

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

        if (price is not { } baseFillPrice)
        {
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

        if (trigger.Action.IsMarket)
            baseFillPrice = OrderFillRules.ApplySlippage(baseFillPrice, slippageBasisPoints, isBuy);

        // A zero-volume bar has no traded liquidity to fill against. Treating it as volume 1
        // turned any order into a huge participation rate (and unbounded impact), so leave the
        // order working until a bar with volume arrives — the same outcome the participation cap
        // already produces for such bars.
        if (bar.Volume <= 0)
        {
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

        var remainingAbsolute = order.RemainingQuantity;
        var fillableAbsolute = Math.Min(ComputeFillableQuantity(remainingAbsolute, bar.Volume), Math.Max(availableVolume, 0L));

        if (fillableAbsolute == 0)
        {
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

        if (fillableAbsolute < remainingAbsolute && !BarTimeInForce.AllowsPartialFill(order))
        {
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

        // Calculate participation rate and market impact
        var participationRate = (decimal)fillableAbsolute / bar.Volume;
        var impactFraction = Math.Min(
            MaxImpactFraction,
            impactCoefficient * (decimal)Math.Sqrt((double)participationRate));

        // Determine number of partial fills based on order size vs. bar volume
        var numFills = participationRate > 0.05m
            ? Math.Min(maxPartialFills, (int)Math.Ceiling(participationRate * 10m))
            : 1;
        numFills = Math.Max(numFills, 1);

        var fills = new List<FillEvent>();
        var commissionOrder = order;
        var perSliceQuantity = fillableAbsolute / numFills;
        var remainder = fillableAbsolute % numFills;

        for (var i = 0; i < numFills; i++)
        {
            var sliceQty = perSliceQuantity + (i < remainder ? 1 : 0);
            if (sliceQty == 0)
                continue;

            // Impact increases with each slice (cumulative participation)
            var cumulativeParticipation = (decimal)(i + 1) / numFills;
            var sliceImpact = impactFraction * cumulativeParticipation;

            var fillPrice = isBuy
                ? baseFillPrice * (1m + sliceImpact)
                : baseFillPrice * (1m - sliceImpact);

            // Ensure limit orders don't exceed limit price
            if (trigger.Action.IsLimit)
            {
                if (isBuy && fillPrice > order.LimitPrice!.Value)
                    continue;
                if (!isBuy && fillPrice < order.LimitPrice!.Value)
                    continue;
            }

            fillPrice = Math.Round(fillPrice, 4);
            var signedQuantity = isBuy ? sliceQty : -sliceQty;
            var commission = OrderCommission.CalculateIncrement(commissionModel, commissionOrder, signedQuantity, fillPrice);
            commissionOrder = commissionOrder with
            {
                FilledQuantity = commissionOrder.FilledQuantity + signedQuantity,
                CommissionCharged = commissionOrder.CommissionCharged + commission,
                FilledNotional = commissionOrder.FilledNotional + Math.Abs(signedQuantity) * fillPrice
            };
            fills.Add(new FillEvent(
                Guid.NewGuid(),
                order.OrderId,
                order.Symbol,
                signedQuantity,
                Math.Round(fillPrice, 4),
                commission,
                evt.Timestamp,
                order.AccountId));
        }

        if (fills.Count == 0)
        {
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

        var totalFilled = fills.Sum(static f => f.FilledQuantity);
        var isFullyFilled = order.RemainingQuantity - Math.Abs(totalFilled) == 0;

        // Slices whose impact-adjusted price crossed the limit were skipped above, so the
        // executed total can fall short even when the volume cap allowed the whole order. An
        // order that disallows partial fills (or is fill-or-kill) must then take nothing.
        if (!isFullyFilled && !BarTimeInForce.AllowsPartialFill(order))
        {
            return BarTimeInForce.NoFillThisBar(order, trigger.IsTriggered);
        }

        // An immediate-or-cancel order keeps what filled and cancels the unfilled remainder
        // instead of staying working across later bars.
        var cancelRemainder = !isFullyFilled && BarTimeInForce.IsImmediate(order);
        var updated = order with
        {
            FilledQuantity = order.FilledQuantity + totalFilled,
            CommissionCharged = commissionOrder.CommissionCharged,
            FilledNotional = commissionOrder.FilledNotional,
            Status = isFullyFilled
                ? OrderStatus.Filled
                : cancelRemainder ? OrderStatus.Cancelled : OrderStatus.PartiallyFilled,
            IsTriggered = trigger.IsTriggered
        };

        return new OrderFillResult(
            updated,
            fills,
            RemoveOrder: updated.IsComplete || cancelRemainder,
            WasTriggered: trigger.NewlyTriggered);
    }

    private long ComputeFillableQuantity(long remainingAbsolute, long barVolume)
    {
        if (_maxParticipationRate <= 0m)
            return remainingAbsolute;
        if (barVolume <= 0)
            return 0L;

        var barVolumeCap = (long)(barVolume * _maxParticipationRate);
        return Math.Min(remainingAbsolute, Math.Max(0L, barVolumeCap));
    }
}
