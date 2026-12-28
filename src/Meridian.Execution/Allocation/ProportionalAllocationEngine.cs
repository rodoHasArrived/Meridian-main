using System.Numerics;

namespace Meridian.Execution.Allocation;

/// <summary>
/// Distributes whole units by exact largest remainder. Ties use the rule's explicit
/// priority, then ordinal destination ID. The returned slices are in ordinal ID order.
/// </summary>
public sealed class ProportionalAllocationEngine : IAllocationEngine
{
    /// <inheritdoc/>
    public AllocationResult Allocate(
        string symbol,
        long totalQuantity,
        decimal fillPrice,
        AllocationRule rule,
        DateTimeOffset allocatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(rule);
        if (totalQuantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(totalQuantity), "Must be positive.");

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fillPrice);
        var weights = new AllocationWeights(rule.SliceWeights);
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in rule.RemainderPriority)
        {
            if (id is null || !weights.Numerators.ContainsKey(id) || !ranks.TryAdd(id, ranks.Count + 1))
                throw new ArgumentException("Each priority must identify a distinct destination in the rule.", nameof(rule));
        }

        // Even decimal multiplication can silently drop digits. Validate the block as
        // well as each slice before returning any result to a potential ledger consumer.
        var gross = AllocationWeights.Gross(totalQuantity, fillPrice);
        var quotas = weights.Numerators.Select(pair =>
        {
            var floor = BigInteger.DivRem(totalQuantity * pair.Value, weights.Total, out var remainder);
            return (Id: pair.Key, Weight: pair.Value, Floor: (long)floor, Remainder: remainder);
        }).ToArray();

        // All fractions have the same denominator. The deficit is strictly less than
        // the destination count and only positive remainders can receive an extra unit.
        var remaining = checked((int)(totalQuantity - quotas.Sum(q => q.Floor)));
        var recipients = quotas.OrderByDescending(q => q.Remainder)
            .ThenBy(q => ranks.GetValueOrDefault(q.Id, int.MaxValue))
            .ThenBy(q => q.Id, StringComparer.Ordinal)
            .Take(remaining).Select(q => q.Id).ToHashSet(StringComparer.Ordinal);

        var slices = quotas.OrderBy(q => q.Id, StringComparer.Ordinal).Select(q =>
        {
            var extra = recipients.Contains(q.Id);
            var quantity = q.Floor + (extra ? 1 : 0);
            return new AllocationSlice(q.Id, quantity, weights.DisplayWeight(q.Weight), AllocationWeights.Gross(quantity, fillPrice))
            {
                ReceivedResidualUnit = extra,
                RemainderPriority = ranks.TryGetValue(q.Id, out var rank) ? rank : null
            };
        }).ToArray();
        if (slices.Sum(s => s.ProRataValue) != gross)
            throw new OverflowException("Summing the allocated values loses decimal precision.");
        return new AllocationResult(rule.RuleId, symbol, totalQuantity, fillPrice, Array.AsReadOnly(slices), allocatedAt);
    }
}
