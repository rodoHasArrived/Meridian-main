using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.FSharp.Trading;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// Realistic fill model that walks stored <see cref="LOBSnapshot"/> bid/ask levels.
/// Buy orders consume ask levels in ascending price order; sell orders consume bid levels
/// in descending order. Supports partial fills, stop triggers, and time-in-force semantics.
/// When <paramref name="tickSizes"/> is provided, fill prices are rounded to the
/// instrument's tick grid before being returned.
/// When <paramref name="queueAheadFraction"/> is greater than zero, the model infers that
/// the configured fraction of visible depth at each executable level is queued ahead of
/// the simulated order. This keeps L3-style queue simulation bounded to the current
/// snapshot and avoids retaining per-order book state across large replay windows.
/// </summary>
internal sealed class OrderBookFillModel(
    ICommissionModel commissionModel,
    IReadOnlyDictionary<string, decimal>? tickSizes = null,
    decimal queueAheadFraction = 0m) : IFillModel
{
    internal ReplayTickHistory? TickHistory { get; init; }

    private readonly decimal _queueAheadFraction = Math.Clamp(queueAheadFraction, 0m, 1m);

    public OrderFillResult TryFill(Order order, MarketEvent evt)
    {
        if (evt.Payload is not LOBSnapshot lob)
            return new OrderFillResult(order, [], RemoveOrder: false);
        if (!lob.Symbol.Equals(order.Symbol, StringComparison.OrdinalIgnoreCase))
            return new OrderFillResult(order, [], RemoveOrder: false);
        if (order.IsComplete || order.HasEndedUnfilled())
            return new OrderFillResult(order, [], RemoveOrder: true);

        var isBuy = order.Quantity > 0;
        var trigger = OrderFillRules.EvaluateBook(order, lob);
        if (trigger.Action.IsResting)
            return BarTimeInForce.NoFillThisBar(order, trigger);

        var remainingAbsolute = order.RemainingQuantity;

        var levels = BestFirst(isBuy ? lob.Asks : lob.Bids, isBuy);

        var bound = OrderFillRules.LimitOrMarket(order, trigger);
        var tick = OrderFillRules.TickAt(order.Symbol, tickSizes, TickHistory, evt.Timestamp);
        if (order.TimeInForce == TimeInForce.FillOrKill && !HasDepth(levels, remainingAbsolute, isBuy, bound, tick))
        {
            return BarTimeInForce.NoFillThisBar(order, trigger);
        }

        // A fill-or-kill order that got past the depth check above is covered by the executable
        // levels together, so it sweeps them level by level and still ends completely filled. Other
        // orders split across levels only when they allow partial fills.
        var allowPartial = BarTimeInForce.AllowsPartialFill(order) ||
            order.TimeInForce == TimeInForce.FillOrKill;
        var fills = new List<FillEvent>();
        var commissionOrder = order;
        for (var i = 0; i < levels.Count && remainingAbsolute > 0; i++)
        {
            var (price, levelQuantity) = ExecutableLevel(levels[i], isBuy, bound, tick);
            if (levelQuantity <= 0 || price is not { } fillPrice)
                continue;

            var fillQuantity = allowPartial
                ? Math.Min(remainingAbsolute, levelQuantity)
                : remainingAbsolute <= levelQuantity ? remainingAbsolute : 0;

            if (fillQuantity == 0)
                break;

            var signedQuantity = isBuy ? fillQuantity : -fillQuantity;
            fills.Add(CreateFill(ref commissionOrder, signedQuantity, fillPrice, evt.Timestamp));

            remainingAbsolute -= fillQuantity;
        }

        if (fills.Count == 0)
        {
            return BarTimeInForce.NoFillThisBar(order, trigger);
        }

        return BarTimeInForce.AfterAttempt(order, trigger, fills,
            commissionOrder.FilledQuantity - order.FilledQuantity,
            commissionOrder.CommissionCharged, commissionOrder.FilledNotional);
    }

    internal SnapshotDepth? Prepare(MarketEvent evt, OrderBookReplayPolicy? policy) =>
        policy is not null && evt.Payload is LOBSnapshot book
            ? SnapshotDepth.Prepare(book, evt.Timestamp, policy.MaximumAge, _queueAheadFraction,
                policy.Participation, policy.MaximumLevels)
            : null;

    internal OrderFillResult TryFillShared(Order order, MarketEvent evt, SnapshotDepth depth, TimeSpan latency,
        bool allowSameInstant, out BookSweep? plan)
    {
        plan = null;
        if (order.IsComplete || order.HasEndedUnfilled())
            return new OrderFillResult(order, [], RemoveOrder: true);
        if (!ReferenceEquals(evt.Payload, depth.Snapshot)
            || !string.Equals(depth.Snapshot.Symbol, order.Symbol, StringComparison.OrdinalIgnoreCase)
            || !depth.CanAttempt(order.SubmittedAt, latency, allowSameInstant)
            || depth.Statistics is not { } quote)
            return new OrderFillResult(order, [], RemoveOrder: false);

        var buy = order.Quantity > 0;
        var trigger = OrderFillRules.EvaluateBook(order, buy ? quote.BestAsk : quote.BestBid);
        if (trigger.Action.IsResting)
            return BarTimeInForce.NoFillThisBar(order, trigger);

        var tick = OrderFillRules.TickAt(order.Symbol, tickSizes, TickHistory, evt.Timestamp);
        plan = depth.Plan(buy, order.RemainingQuantity, OrderFillRules.LimitOrMarket(order, trigger),
            tick, BarTimeInForce.AllowsPartialFill(order));
        if (plan.Filled == 0)
            return BarTimeInForce.NoFillThisBar(order, trigger);

        var fills = new FillEvent[plan.Slices.Length];
        var updated = order;
        for (var i = 0; i < fills.Length; i++)
        {
            var slice = plan.Slices[i];
            fills[i] = CreateFill(ref updated, buy ? slice.Quantity : -slice.Quantity, slice.Price, evt.Timestamp);
        }
        return BarTimeInForce.AfterAttempt(order, trigger, fills, updated.FilledQuantity - order.FilledQuantity,
            updated.CommissionCharged, updated.FilledNotional);
    }

    private FillEvent CreateFill(ref Order order, long signedQuantity, decimal price, DateTimeOffset at)
    {
        var commission = OrderCommission.CalculateIncrement(commissionModel, order, signedQuantity, price);
        order = order with
        {
            FilledQuantity = order.FilledQuantity + signedQuantity,
            CommissionCharged = order.CommissionCharged + commission,
            FilledNotional = order.FilledNotional + Math.Abs(signedQuantity) * price
        };
        return new FillEvent(Guid.NewGuid(), order.OrderId, order.Symbol, signedQuantity, price,
            commission, at, order.AccountId, order.TargetLotId);
    }

    // Stored snapshots are normally already best to worst. Preserve stable
    // price priority for unsorted inputs without copying every replayed book.
    private static IReadOnlyList<OrderBookLevel> BestFirst(IReadOnlyList<OrderBookLevel> levels, bool isBuy)
    {
        for (var i = 1; i < levels.Count; i++)
        {
            var previous = levels[i - 1].Price;
            if (isBuy ? previous > levels[i].Price : previous < levels[i].Price)
                return isBuy
                    ? levels.OrderBy(static l => l.Price).ToArray()
                    : levels.OrderByDescending(static l => l.Price).ToArray();
        }
        return levels;
    }

    // Preflight and execution must price the same levels. Otherwise a level
    // that rounds through the limit could turn fill-or-kill into a partial fill.
    private bool HasDepth(IReadOnlyList<OrderBookLevel> levels, long required, bool isBuy, PriceConstraint bound, decimal tick)
    {
        for (var i = 0; i < levels.Count; i++)
        {
            var (_, quantity) = ExecutableLevel(levels[i], isBuy, bound, tick);
            if (quantity >= required)
                return true;
            required -= quantity;
        }

        return false;
    }

    private (decimal? Price, long Quantity) ExecutableLevel(
        OrderBookLevel level, bool isBuy, PriceConstraint bound, decimal tick)
    {
        var price = FillPricing.Replay(isBuy, bound, level.Price, tick).ExecutablePrice;
        return (price, price.HasValue ? FillLiquidity.VisibleQuantity(level.Size, _queueAheadFraction) : 0L);
    }
}
