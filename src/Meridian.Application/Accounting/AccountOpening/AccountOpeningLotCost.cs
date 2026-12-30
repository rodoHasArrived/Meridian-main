namespace Meridian.Application.Accounting.AccountOpening;

/// <summary>One lot the ledger can hold: <c>Quantity * UnitCost</c> is exactly <c>Cost</c>.</summary>
public sealed record AccountOpeningLotPart(decimal Quantity, decimal UnitCost, decimal Cost);

/// <summary>
/// Restates a broker's lot so the ledger can hold its total cost without rounding. The ledger keeps a
/// cost per unit, and 3 shares for 100.00 have none that multiplies back. Such a lot becomes a few lots
/// with the same dates: together they have the broker's quantity and the broker's cost to the last digit.
/// </summary>
public static class AccountOpeningLotCost
{
    private const int UnitScale = 12;
    private const int AmountScale = 10;
    private const int UsefulUnitDecimals = 6;

    /// <summary>Returns null when no exact statement exists within the ledger's decimals.</summary>
    public static IReadOnlyList<AccountOpeningLotPart>? Split(decimal quantity, decimal cost)
    {
        if (quantity <= 0m || cost <= 0m || Scale(quantity) > UnitScale || Scale(cost) > AmountScale)
            return null;
        if (Exact(quantity, decimal.Round(cost / quantity, UnitScale), cost) is { } whole)
            return [whole];

        // One part is a power of ten, which any cost divides into evenly. It takes the remainder. A
        // fraction of a share stands alone, because it leaves room for fewer decimals in its unit cost.
        for (var k = 9; k >= -9; k--)
        {
            var carrier = PowerOfTen(k);
            if (carrier >= quantity)
                continue;
            var rest = quantity - carrier;
            var units = decimal.Truncate(rest);
            var parts = new List<AccountOpeningLotPart>();
            var left = cost;
            foreach (var piece in new[] { units, rest - units }.Where(static piece => piece > 0m))
            {
                var decimals = Math.Min(UsefulUnitDecimals, AmountScale - Scale(piece));
                var unitCost = decimals < 0 ? 0m : Floor(cost / quantity, decimals);
                if (Exact(piece, unitCost, piece * unitCost) is { } part)
                {
                    parts.Add(part);
                    left -= part.Cost;
                }
            }

            if (parts.Sum(static part => part.Quantity) == rest && left > 0m
                && Exact(carrier, decimal.Round(left / carrier, UnitScale), left) is { } remainder)
                return [remainder, .. parts];
        }

        return null;
    }

    private static AccountOpeningLotPart? Exact(decimal quantity, decimal unitCost, decimal cost)
        => unitCost > 0m && cost > 0m && Scale(unitCost) <= UnitScale && Scale(cost) <= AmountScale && quantity * unitCost == cost
            ? new(quantity, unitCost, cost) : null;

    private static decimal Floor(decimal value, int decimals)
        => decimal.Round(value, decimals, MidpointRounding.ToZero);

    private static decimal PowerOfTen(int exponent)
    {
        var value = 1m;
        for (var i = 0; i < Math.Abs(exponent); i++)
            value = exponent > 0 ? value * 10m : value / 10m;
        return value;
    }

    /// <summary>Decimals the value needs, ignoring trailing zeros.</summary>
    internal static int Scale(decimal value)
        => (decimal.GetBits(value / 1.0000000000000000000000000000m)[3] >> 16) & 0xFF;
}
