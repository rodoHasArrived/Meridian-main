using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.FSharp.Trading;

namespace Meridian.Backtesting.Engine;

/// <summary>
/// The traded volume a single bar makes available to all working orders in its symbol together:
/// <c>floor(bar volume × maximum participation rate)</c>. Accepted fills on either side consume it,
/// so four resting ladder buys under a 2% cap on a 1,000-share bar fill at most 20 shares in total.
/// </summary>
internal sealed class ParticipationBudget
{
    private ParticipationBudget(long capacity) => Remaining = capacity;

    /// <summary>Shares still available to the orders not yet visited on this event.</summary>
    public long Remaining { get; private set; }

    /// <summary>
    /// Returns the shared budget for <paramref name="evt"/>, or <c>null</c> when no cap applies:
    /// the event is not a bar or the rate is zero (unconstrained, the historical behaviour).
    /// </summary>
    public static ParticipationBudget? ForEvent(MarketEvent evt, decimal maxParticipationRate)
    {
        if (maxParticipationRate <= 0m || evt.Payload is not HistoricalBar bar)
            return null;

        return new ParticipationBudget(bar.TradedQuantity is { } volume
            ? FillLiquidity.ParticipationCapacity(volume, maxParticipationRate) : 0L);
    }

    public void Consume(long quantity) => Remaining = Math.Max(0L, Remaining - Math.Abs(quantity));

    /// <summary>
    /// The deterministic order in which working orders in <paramref name="symbol"/> draw on a
    /// shared budget: orders without a limit price (market and stop-market) first, then buys
    /// before sells, then price priority (highest buy limit, lowest sell limit), then submission
    /// time, then the order in which the orders were placed.
    /// </summary>
    public static IReadOnlyList<int> PriorityOrder(IReadOnlyList<Order> orders, string symbol)
    {
        var indices = new List<int>();
        for (var i = 0; i < orders.Count; i++)
        {
            if (orders[i].Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                indices.Add(i);
        }

        if (indices.Count > 1)
            indices.Sort((left, right) => OrderPriority.Compare(Priority(orders[left], left), Priority(orders[right], right)));

        return indices;
    }

    private static OrderPriority Priority(Order order, int index) =>
        new(order.Type is OrderType.Limit or OrderType.StopLimit, order.Quantity > 0, order.LimitPrice, order.SubmittedAt, index);
}
