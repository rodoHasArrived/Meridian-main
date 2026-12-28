namespace Meridian.Execution.Allocation;

/// <summary>
/// Defines how a block trade (or any pooled fill) should be distributed across
/// multiple sleeves, entities, or vehicles within a <c>FundLedgerBook</c>.
/// </summary>
/// <param name="RuleId">Unique identifier for this rule.</param>
/// <param name="Name">Human-readable description of the rule.</param>
/// <param name="SliceWeights">
///     Mapping of destination ID (sleeve ID, entity ID, etc.) to its relative weight.
///     Weights need not sum to 1.0 — they are normalized internally.
/// </param>
public sealed record AllocationRule(
    Guid RuleId,
    string Name,
    IReadOnlyDictionary<string, decimal> SliceWeights)
{
    private readonly IReadOnlyList<string> _priority = [];

    /// <summary>
    /// Optional destination IDs, highest priority first, used only for identical fractional
    /// remainders. Unlisted destinations follow in ordinal ID order. IDs are case sensitive.
    /// </summary>
    public IReadOnlyList<string> RemainderPriority
    {
        get => _priority;
        init => _priority = Array.AsReadOnly(value.ToArray());
    }

    /// <summary>Creates a new rule with an auto-generated ID.</summary>
    public static AllocationRule Create(string name, IReadOnlyDictionary<string, decimal> weights)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ValidateWeights(weights, nameof(weights));

        return new AllocationRule(Guid.NewGuid(), name,
            new Dictionary<string, decimal>(weights, StringComparer.Ordinal).AsReadOnly());
    }

    /// <summary>
    /// Throws when <paramref name="weights"/> cannot be allocated against: empty, negative, or
    /// summing to zero. The positional constructor (and <c>with</c>) bypass <see cref="Create"/>,
    /// so allocation re-checks this rather than failing later with an index error.
    /// </summary>
    internal static void ValidateWeights(IReadOnlyDictionary<string, decimal>? weights, string paramName)
    {
        ArgumentNullException.ThrowIfNull(weights, paramName);
        if (weights.Count == 0)
            throw new ArgumentException("At least one slice weight is required.", paramName);
        if (weights.Keys.Any(id => string.IsNullOrWhiteSpace(id) || id != id.Trim()))
            throw new ArgumentException("Destination IDs must be nonblank without surrounding whitespace.", paramName);
        // FundLedgerBook presents sleeve and entity snapshots with case-insensitive keys.
        if (weights.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != weights.Count)
            throw new ArgumentException("Destination IDs must be unique ignoring case.", paramName);
        if (weights.Values.Any(w => w < 0m))
            throw new ArgumentException("All slice weights must be non-negative.", paramName);
        if (!weights.Values.Any(w => w > 0m))
            throw new ArgumentException("Slice weights must not all be zero.", paramName);
    }

    /// <summary>
    /// Creates an equal-weight rule that distributes evenly across all
    /// <paramref name="destinationIds"/>.
    /// </summary>
    public static AllocationRule EqualWeight(string name, IEnumerable<string> destinationIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var ids = destinationIds?.ToList()
            ?? throw new ArgumentNullException(nameof(destinationIds));
        if (ids.Count == 0)
            throw new ArgumentException("At least one destination is required.", nameof(destinationIds));

        var weights = ids.ToDictionary(id => id, _ => 1m);
        return Create(name, weights);
    }

    /// <summary>
    /// Returns display ratios rounded to 28 decimal places, with midpoint ties to even.
    /// </summary>
    public IReadOnlyDictionary<string, decimal> NormalizedWeights()
    {
        var weights = new AllocationWeights(SliceWeights);
        return weights.Numerators.ToDictionary(x => x.Key, x => weights.DisplayWeight(x.Value), StringComparer.Ordinal);
    }
}
