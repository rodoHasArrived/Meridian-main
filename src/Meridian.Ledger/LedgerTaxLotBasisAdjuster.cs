using Meridian.Contracts.SecurityMaster;

namespace Meridian.Ledger;

/// <summary>
/// Applies reference-data-derived <see cref="LedgerTaxLotBasisAdjustment"/>s to open tax lots,
/// producing the effective lots the relief engine relieves against. This is the seam that lets
/// day-count (amortized cost), factor (pool paydown), and corporate-action (split, return of
/// capital) economics from the Security Master flow into cost-basis accounting.
/// </summary>
public static class LedgerTaxLotBasisAdjuster
{
    /// <summary>
    /// Returns <paramref name="openLots"/> restated by <paramref name="adjustments"/>. Adjustments
    /// are applied per lot in <see cref="LedgerTaxLotBasisAdjustment.EffectiveDate"/> order; a lot
    /// whose quantity is reduced to zero or below (a full factor paydown or reverse split) is
    /// dropped from the effective set. When <paramref name="adjustments"/> is empty the original
    /// lots are returned unchanged.
    /// </summary>
    public static IReadOnlyList<LedgerTaxLot> Apply(
        IReadOnlyList<LedgerTaxLot> openLots,
        IReadOnlyList<LedgerTaxLotBasisAdjustment> adjustments)
    {
        ArgumentNullException.ThrowIfNull(openLots);
        ArgumentNullException.ThrowIfNull(adjustments);

        if (adjustments.Count == 0)
            return openLots;

        var ordered = adjustments
            .Select(static adjustment => adjustment.EnsureValid())
            .OrderBy(static adjustment => adjustment.EffectiveDate)
            .ThenBy(static adjustment => adjustment.Kind)
            .ThenBy(static adjustment => adjustment.Reference, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Per-lot amortization creates many unrelated targets. Keep named targets separate from
        // shared/security-scoped adjustments without regrouping their economic application order.
        // Reverse linking preserves each sorted ordinal, including equal keys and duplicates.
        var lotHeads = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var nextOrdinal = new int[ordered.Count];
        var sharedHead = -1;
        for (var ordinal = ordered.Count - 1; ordinal >= 0; ordinal--)
        {
            var lotId = ordered[ordinal].LotId;
            if (string.IsNullOrWhiteSpace(lotId))
            {
                nextOrdinal[ordinal] = sharedHead;
                sharedHead = ordinal;
            }
            else
            {
                nextOrdinal[ordinal] = lotHeads.TryGetValue(lotId, out var head) ? head : -1;
                lotHeads[lotId] = ordinal;
            }
        }

        var effective = new List<LedgerTaxLot>(openLots.Count);
        foreach (var lot in openLots)
        {
            ArgumentNullException.ThrowIfNull(lot);
            var sharedOrdinal = sharedHead;
            var lotOrdinal = lotHeads.TryGetValue(lot.LotId, out var head) ? head : -1;
            var applied = false;

            var quantity = lot.Quantity;
            var unitCost = lot.UnitCost;
            var exactBasis = lot.CostBasis;
            var holdingPeriodStart = lot.HoldingPeriodStartDate;

            while (sharedOrdinal >= 0 || lotOrdinal >= 0)
            {
                // Merge by original ordinal: basis floors make scope-by-scope application unsafe.
                int ordinal;
                if (lotOrdinal < 0 || (sharedOrdinal >= 0 && sharedOrdinal < lotOrdinal))
                {
                    ordinal = sharedOrdinal;
                    sharedOrdinal = nextOrdinal[ordinal];
                }
                else
                {
                    ordinal = lotOrdinal;
                    lotOrdinal = nextOrdinal[ordinal];
                }

                var adjustment = ordered[ordinal];
                if (!adjustment.AppliesTo(lot))
                    continue;

                applied = true;
                // Exact current money is independent of a rounded per-unit cost. Apply the same
                // transform in monetary units, using the quantity after earlier adjustments.
                if (exactBasis is { } basis)
                    exactBasis = ApplyExactBasis(adjustment, quantity, basis);
                (quantity, unitCost) = ApplyOne(adjustment, quantity, unitCost);

                // A wash sale also carries the disallowed sale's holding period onto the
                // replacement lot (IRC §1223(3)). Several deferrals can land on one lot, so the
                // earliest carried start wins — a holding period only ever extends backward.
                if (adjustment.Kind == LedgerTaxLotBasisAdjustmentKind.WashSale
                    && adjustment.HoldingPeriodCarryDate is { } carryDate
                    && carryDate < (holdingPeriodStart ?? lot.AcquiredDate))
                {
                    holdingPeriodStart = carryDate;
                }
            }

            // Rejected candidates cannot discard exact basis or round an unaffected lot.
            if (!applied)
            {
                effective.Add(lot);
                continue;
            }

            quantity = RoundQuantity(quantity);
            if (quantity <= 0m)
                continue; // Fully paid down / reverse-split to nothing; no basis remains to relieve.

            effective.Add(new LedgerTaxLot(
                lot.LotId,
                lot.AcquiredDate,
                quantity,
                lot.UnitKind == SecurityLotUnitKind.FaceValue
                    ? Math.Max(0m, unitCost)
                    : RoundUnitCost(Math.Max(0m, unitCost)),
                lot.SecurityId,
                holdingPeriodStart,
                costBasis: exactBasis)
            {
                UnitKind = lot.UnitKind,
                Multiplier = lot.Multiplier
            });
        }

        return effective;
    }

    private static decimal ApplyExactBasis(LedgerTaxLotBasisAdjustment adjustment, decimal quantity, decimal basis)
        => adjustment.Kind switch
        {
            LedgerTaxLotBasisAdjustmentKind.Split => basis,
            LedgerTaxLotBasisAdjustmentKind.Factor => basis * adjustment.Value,
            LedgerTaxLotBasisAdjustmentKind.ReturnOfCapital => Math.Max(0m, basis - quantity * adjustment.Value),
            LedgerTaxLotBasisAdjustmentKind.Amortization => Math.Max(0m, basis + quantity * adjustment.Value),
            LedgerTaxLotBasisAdjustmentKind.WashSale => basis + adjustment.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(adjustment), adjustment.Kind, "Unsupported basis-adjustment kind."),
        };

    private static (decimal quantity, decimal unitCost) ApplyOne(
        LedgerTaxLotBasisAdjustment adjustment,
        decimal quantity,
        decimal unitCost)
        => adjustment.Kind switch
        {
            // Split: total basis is preserved (quantity × unit cost is invariant).
            LedgerTaxLotBasisAdjustmentKind.Split => (quantity * adjustment.Value, unitCost / adjustment.Value),

            // Return of capital reduces per-unit basis, floored at zero.
            LedgerTaxLotBasisAdjustmentKind.ReturnOfCapital => (quantity, Math.Max(0m, unitCost - adjustment.Value)),

            // Factor paydown scales remaining face; per-unit basis is unchanged, so the paid-down
            // principal is relieved from basis in proportion to the factor reduction.
            LedgerTaxLotBasisAdjustmentKind.Factor => (quantity * adjustment.Value, unitCost),

            // Premium amortization (negative) / discount accretion (positive) moves basis toward par.
            LedgerTaxLotBasisAdjustmentKind.Amortization => (quantity, Math.Max(0m, unitCost + adjustment.Value)),

            // A deferred wash-sale loss is a total amount capitalized into the replacement lot, so
            // it is spread across the lot's quantity to reach a per-unit basis increase. A lot with
            // no remaining quantity has nothing to capitalize into and is left alone (the
            // zero-quantity guard in Apply drops it from the effective set anyway).
            LedgerTaxLotBasisAdjustmentKind.WashSale => (
                quantity,
                quantity > 0m ? unitCost + (adjustment.Value / quantity) : unitCost),

            _ => throw new ArgumentOutOfRangeException(nameof(adjustment), adjustment.Kind, "Unsupported basis-adjustment kind."),
        };

    private static decimal RoundQuantity(decimal quantity)
        => decimal.Round(quantity, 10, MidpointRounding.AwayFromZero);

    private static decimal RoundUnitCost(decimal unitCost)
        => decimal.Round(unitCost, 10, MidpointRounding.AwayFromZero);
}
