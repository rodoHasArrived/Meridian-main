using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.FSharp.Trading;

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
    internal static decimal MaxImpactFraction => FillLiquidity.MaxImpactFraction;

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
        var (trigger, price, bound, slippage) = OrderFillRules.EvaluateBar(order, bar, conservatism, slippageBasisPoints);
        if (price is not { } baseFillPrice || bar.TradedQuantity is not { } volume || volume <= 0)
            return BarTimeInForce.NoFillThisBar(order, trigger);

        var quantity = FillLiquidity.BarQuantityExact(order.RemainingQuantity, volume,
            availableVolume, maxParticipationRate, BarTimeInForce.AllowsPartialFill(order));
        if (quantity == 0)
            return BarTimeInForce.NoFillThisBar(order, trigger);

        var tick = TickHistory?.TickAt(order.Symbol, evt.Timestamp) ?? 0m;
        var plan = FillLiquidity.PlanImpactExact(quantity, volume, impactCoefficient, maxPartialFills);
        var fills = new List<FillEvent>();
        var commissionOrder = order;
        for (var i = 0; i < plan.Slices; i++)
        {
            var sliceQty = plan.QuantityAt(i);
            if (sliceQty == 0)
                break;

            if (plan.PriceAt(i, isBuy, baseFillPrice, bound, tick).ExecutablePrice is not { } fillPrice)
                continue;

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
                fillPrice,
                commission,
                evt.Timestamp,
                order.AccountId, order.TargetLotId));
        }

        if (fills.Count == 0)
        {
            return BarTimeInForce.NoFillThisBar(order, trigger);
        }

        var totalFilled = commissionOrder.FilledQuantity - order.FilledQuantity;
        var isFullyFilled = order.RemainingQuantity - Math.Abs(totalFilled) == 0;

        // Slices whose impact-adjusted price crossed the limit were skipped above, so the
        // executed total can fall short even when the volume cap allowed the whole order. An
        // order that disallows partial fills (or is fill-or-kill) must then take nothing.
        if (!isFullyFilled && !BarTimeInForce.AllowsPartialFill(order))
        {
            return BarTimeInForce.NoFillThisBar(order, trigger);
        }

        return BarTimeInForce.AfterAttempt(order, trigger, fills, totalFilled,
            commissionOrder.CommissionCharged, commissionOrder.FilledNotional) with
        { SlippageBasisPoints = slippage };
    }
}
