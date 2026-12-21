using Meridian.FSharp.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// Exact carrying-basis allocation for the shared decimal consumption walk. Callers retain
/// ownership of lot ordering, scope validation, currency precision and journal consequences.
/// Invoke independently for each retained currency basis; no FX rate is inferred here.
/// </summary>
public static class LotBasisRelief
{
    public static IReadOnlyList<LotBasisSlice<TLot>> Allocate<TLot>(
        IReadOnlyList<LotSlice<TLot>> slices,
        Func<TLot, decimal> openQuantity,
        Func<TLot, decimal> openBasis,
        LotBasisPool? pool = null)
    {
        ArgumentNullException.ThrowIfNull(slices);
        ArgumentNullException.ThrowIfNull(openQuantity);
        ArgumentNullException.ThrowIfNull(openBasis);
        if (pool is { Quantity: <= 0m } or { CostBasis: < 0m })
            throw new ArgumentOutOfRangeException(nameof(pool), "A basis pool requires positive quantity and non-negative basis.");

        // Freeze the plan and check aggregate overflow before invoking either user selector.
        var result = new LotBasisSlice<TLot>[slices.Count];
        if (pool is { } retained)
            return AllocatePooled(slices, openQuantity, result, retained);

        var quantity = 0m;
        for (var index = 0; index < result.Length; index++)
        {
            var slice = slices[index];
            if (slice.Quantity <= 0m)
                throw new ArgumentException("Relief quantities must be positive.", nameof(slices));
            quantity += slice.Quantity;
            result[index] = new(slice.Lot, slice.Quantity, slice.ClosesLot, 0m);
        }

        // Validate the entire frozen plan before observing any individual basis.
        Span<decimal> available = result.Length <= 128 ? stackalloc decimal[result.Length] : new decimal[result.Length];
        for (var index = 0; index < result.Length; index++)
        {
            ref readonly var slice = ref result[index];
            var current = openQuantity(slice.Lot);
            CheckAvailability(slice.Quantity, current, slice.ClosesLot);
            available[index] = current;
        }

        var allocated = 0m;
        for (var index = 0; index < result.Length; index++)
        {
            ref var slice = ref result[index];
            var current = openBasis(slice.Lot);
            var basis = slice.ClosesLot ? current : TradeAccounting.PartialBasis(current, slice.Quantity, available[index]);
            allocated += basis; // Preserve aggregate carrying-basis overflow detection.
            slice = new(slice.Lot, slice.Quantity, slice.ClosesLot, basis);
        }

        return result;
    }

    private static LotBasisSlice<TLot>[] AllocatePooled<TLot>(
        IReadOnlyList<LotSlice<TLot>> slices, Func<TLot, decimal> openQuantity,
        LotBasisSlice<TLot>[] result, LotBasisPool pool)
    {
        // A pool already supplies the complete basis. Compute parcels as we freeze
        // the plan, then check the snapshot against the open lots exactly once.
        var quantity = 0m;
        var allocated = 0m;
        for (var index = 0; index < result.Length; index++)
        {
            var slice = slices[index];
            if (slice.Quantity <= 0m)
                throw new ArgumentException("Relief quantities must be positive.", nameof(slices));
            quantity += slice.Quantity;
            if (quantity > pool.Quantity)
                throw new ArgumentException("Relief cannot exceed its basis pool quantity.", nameof(pool));

            var basis = result.Length == 1
                ? TradeAccounting.AllocateSlice(pool.CostBasis, slice.Quantity, pool.Quantity)
                : TradeAccounting.PartialBasis(pool.CostBasis, slice.Quantity, pool.Quantity);
            if (index == result.Length - 1)
            {
                var target = TradeAccounting.AllocateSlice(pool.CostBasis, quantity, pool.Quantity);
                basis = TradeAccounting.FinalPoolParcel(basis, target, allocated);
            }
            else
                allocated += basis;

            // Durable posting cannot retain an exhausted positive pool as a zero-basis parcel.
            if (basis <= 0m && pool.CostBasis > 0m)
                throw new InvalidOperationException(
                    "Pooled basis cannot retain a positive amount for every relief slice at decimal precision.");
            result[index] = new(slice.Lot, slice.Quantity, slice.ClosesLot, basis);
        }
        foreach (ref readonly var slice in result.AsSpan())
            CheckAvailability(slice.Quantity, openQuantity(slice.Lot), slice.ClosesLot);
        return result;
    }

    private static void CheckAvailability(decimal requested, decimal available, bool closes)
    {
        if (!TradeAccounting.MatchesAvailability(requested, available, closes))
            throw new ArgumentException("Relief slices must agree with the available lot quantity.", "slices");
    }
}

/// <summary>One currency's non-negative pool basis; quantity includes all open lots in that pool.</summary>
public readonly record struct LotBasisPool(decimal Quantity, decimal CostBasis);

/// <summary>A consumption slice valued at its exact current carrying basis.</summary>
public readonly record struct LotBasisSlice<TLot>(TLot Lot, decimal Quantity, bool ClosesLot, decimal CostBasis);
