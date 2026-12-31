namespace Meridian.Backtesting.Sdk;

public enum PassiveQueueModel { Touch, FixedFraction, Conservative, Probabilistic, OrderFifo }
public enum QueueEventKind { Add, Cancel, Trade, Unknown }

public sealed record PassiveQueuePolicy(PassiveQueueModel Model, int Seed = 0, decimal Exponent = 1m);
public sealed record QueueEvent(long Sequence, DateTimeOffset At, QueueEventKind Kind, long Quantity, string? OrderId = null);
public sealed record PassiveFill(int ChildIndex, long Sequence, DateTimeOffset At, long Quantity);
public sealed record QueueOutcome(ExecutionRealismDescriptor Evidence, IReadOnlyList<PassiveFill> Fills,
    long Unfilled, long Ahead, long Behind, int IgnoredEvents);

/// <summary>
/// One instrument, venue, resting side and price per tape. Children join together in
/// placement order. Supply initial depth as adds before eligibility. Trade means
/// confirmed contra volume at this level, never an inferred snapshot reduction.
/// </summary>
public static class PassiveQueueReplay
{
    public static IReadOnlyList<QueueOutcome> Compare(BacktestRequest request, DateTimeOffset submitted,
        IReadOnlyList<long> children, IEnumerable<QueueEvent> events, params PassiveQueuePolicy[] policies)
    {
        var tape = events.ToArray();
        var sizes = children.ToArray();
        var evidence = request.ToRealismDescriptor();
        return policies.Select(policy => Replay(evidence with { PassiveQueue = policy }, submitted, sizes, tape)).ToArray();
    }

    private static QueueOutcome Replay(ExecutionRealismDescriptor evidence, DateTimeOffset submitted,
        long[] sizes, QueueEvent[] tape)
    {
        var policy = evidence.PassiveQueue ?? throw new ArgumentException("Missing queue model.");
        var book = evidence.OrderBookReplay ?? throw new ArgumentException("Explicit book replay limits required.");
        book.Validate();
        if (!Enum.IsDefined(policy.Model) || policy.Exponent <= 0 || evidence.OrderBookQueueAheadFraction is < 0 or > 1
            || sizes.Length == 0 || sizes.Any(size => size <= 0))
            throw new ArgumentException("Invalid queue assumptions or child quantities.");

        var eligible = submitted + book.MinimumLatency;
        var random = new Random(policy.Seed);
        var fifo = policy.Model == PassiveQueueModel.OrderFifo ? new LinkedList<QueueEvent>() : null;
        var ids = new Dictionary<string, LinkedListNode<QueueEvent>>(StringComparer.Ordinal);
        var fills = new List<PassiveFill>();
        var remaining = sizes.Sum();
        var child = 0;
        var leaves = sizes[0];
        long ahead = 0, behind = 0;
        var ignored = 0;
        var joined = false;
        QueueEvent? previous = null;
        foreach (var item in tape)
        {
            if (item.Quantity <= 0 || previous != null && (item.Sequence <= previous.Sequence || item.At < previous.At))
                throw new ArgumentException("Expected positive quantities and unique ordered events.");
            previous = item;
            if (!joined && item.At >= eligible)
            {
                joined = true;
                var fraction = policy.Model switch
                {
                    PassiveQueueModel.Touch => 0m,
                    PassiveQueueModel.FixedFraction => evidence.OrderBookQueueAheadFraction,
                    _ => 1m
                };
                behind = ahead - (long)decimal.Ceiling(ahead * fraction);
                ahead -= behind;
            }

            var quantity = item.Quantity;
            switch (item.Kind)
            {
                case QueueEventKind.Add:
                    if (fifo != null && (string.IsNullOrWhiteSpace(item.OrderId) || !ids.TryAdd(item.OrderId, fifo.AddLast(item))))
                        throw new ArgumentException("FIFO requires unique active order IDs.");
                    if (joined)
                        behind = checked(behind + quantity);
                    else
                        ahead = checked(ahead + quantity);
                    break;

                case QueueEventKind.Cancel:
                    if (quantity > (decimal)ahead + behind)
                        throw new ArgumentException("Cancellation exceeds displayed depth.");
                    long removed;
                    if (fifo != null)
                    {
                        if (item.OrderId == null || !ids.TryGetValue(item.OrderId, out var node) || quantity > node.Value.Quantity)
                            throw new ArgumentException("Unmatched FIFO cancellation.");
                        removed = node.Value.At < eligible ? quantity : 0;
                        Reduce(node, quantity);
                    }
                    else
                    {
                        // Behind first unless the stochastic model attributes this block ahead.
                        removed = Math.Max(0, quantity - behind);
                        if (policy.Model == PassiveQueueModel.Probabilistic && ahead > 0 && behind > 0 &&
                            random.NextDouble() < 1 / (1 + Math.Pow((double)behind / ahead, (double)policy.Exponent)))
                            removed = Math.Min(quantity, ahead);
                    }
                    ahead -= removed;
                    behind -= quantity - removed;
                    break;

                case QueueEventKind.Trade:
                    if (fifo != null && item.OrderId != null && (fifo.First?.Value.OrderId != item.OrderId || quantity > fifo.First.Value.Quantity))
                        throw new ArgumentException("Named trade must match the FIFO head.");
                    if (fifo != null)
                    {
                        var volume = quantity;
                        while (volume > 0 && fifo.First is { } first)
                        {
                            var take = Math.Min(volume, first.Value.Quantity);
                            Reduce(first, take);
                            volume -= take;
                        }
                        if (volume != 0)
                            throw new ArgumentException("Incomplete FIFO trade history.");
                    }
                    // Historical depth evolves independently of the hypothetical allocation.
                    var residual = Math.Max(0, quantity - ahead);
                    ahead = Math.Max(0, ahead - quantity);
                    behind = Math.Max(0, behind - residual);
                    var budget = joined ? Math.Min(residual, (long)decimal.Floor(quantity * book.Participation)) : 0;
                    while (budget > 0 && remaining > 0)
                    {
                        var fill = Math.Min(leaves, budget);
                        fills.Add(new(child, item.Sequence, item.At, fill));
                        budget -= fill;
                        remaining -= fill;
                        leaves -= fill;
                        if (leaves == 0 && remaining > 0)
                            leaves = sizes[++child];
                    }
                    break;

                default:
                    ignored++;
                    break;
            }
        }
        return new(evidence, fills.AsReadOnly(), remaining, ahead, behind, ignored);

        void Reduce(LinkedListNode<QueueEvent> node, long amount)
        {
            var order = node.Value;
            if (order.Quantity == amount)
            {
                ids.Remove(order.OrderId!);
                fifo!.Remove(node);
            }
            else
                node.Value = order with { Quantity = order.Quantity - amount };
        }
    }
}
