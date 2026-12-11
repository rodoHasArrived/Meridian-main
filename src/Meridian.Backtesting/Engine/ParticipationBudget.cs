using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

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

        var rate = Math.Min(maxParticipationRate, 1m);
        return new ParticipationBudget(Math.Max(0L, (long)(Math.Max(bar.Volume, 0L) * rate)));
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

        return indices
            .OrderBy(i => orders[i].Type is OrderType.Limit or OrderType.StopLimit ? 1 : 0)
            .ThenBy(i => orders[i].Quantity > 0 ? 0 : 1)
            .ThenBy(i => PricePriority(orders[i]))
            .ThenBy(i => orders[i].SubmittedAt)
            .ThenBy(i => i)
            .ToArray();
    }

    private static decimal PricePriority(Order order)
    {
        if (order.LimitPrice is not { } limit)
            return 0m;

        return order.Quantity > 0 ? -limit : limit;
    }
}
