namespace Meridian.Execution.Allocation;

/// <summary>
/// The allocation assigned to a single destination slice (sleeve, entity, or vehicle)
/// after a block trade has been distributed.
/// </summary>
/// <param name="DestinationId">
///     Identifier of the destination (e.g., sleeve ID, entity ID).
/// </param>
/// <param name="AllocatedQuantity">Number of shares/contracts allocated to this slice.</param>
/// <param name="AllocatedWeight">Display ratio (0–1), rounded independently of the quantity decision.</param>
/// <param name="ProRataValue">
///     Dollar value of the allocation (allocated quantity × fill price).
/// </param>
public sealed record AllocationSlice(
    string DestinationId,
    long AllocatedQuantity,
    decimal AllocatedWeight,
    decimal ProRataValue)
{
    /// <summary>True if the destination received one unit above its floor quota.</summary>
    public bool ReceivedResidualUnit { get; init; }

    /// <summary>One-based rank in the explicit tie order, or null for ordinal fallback.</summary>
    public int? RemainderPriority { get; init; }
}

/// <summary>
/// The full result of distributing a block trade across destinations using an
/// <see cref="AllocationRule"/>.
/// </summary>
/// <param name="RuleId">The rule that produced this allocation.</param>
/// <param name="Symbol">Instrument symbol.</param>
/// <param name="TotalQuantity">Total quantity of the block trade being allocated.</param>
/// <param name="FillPrice">Execution price of the block fill.</param>
/// <param name="Slices">Per-destination allocation slices.</param>
/// <param name="AllocatedAt">Timestamp of the allocation calculation.</param>
public sealed record AllocationResult(
    Guid RuleId,
    string Symbol,
    long TotalQuantity,
    decimal FillPrice,
    IReadOnlyList<AllocationSlice> Slices,
    DateTimeOffset AllocatedAt)
{
    /// <summary>
    /// Security Master identity of the block instrument, carried from order admission. Required to
    /// post the allocation: per-security ledger accounts are keyed by SecurityId (Security Master
    /// review F2), with <see cref="Symbol"/> kept for display.
    /// </summary>
    public Guid? SecurityId { get; init; }

    /// <summary>
    /// Validates that all slice quantities sum to the block total.
    /// </summary>
    public bool IsBalanced =>
        TotalQuantity > 0 && Slices.All(s => s.AllocatedQuantity >= 0)
        && Slices.Sum(s => (decimal)s.AllocatedQuantity) == TotalQuantity;

    /// <summary>Total gross value of the block trade.</summary>
    public decimal TotalGrossValue => TotalQuantity * FillPrice;
}
