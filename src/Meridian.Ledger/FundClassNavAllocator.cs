using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>One class's net assets after its prior dealing, the weight its share of later performance follows.</summary>
/// <param name="Distributed">What the class alone distributed since that dealing. It lowers this class's net assets and does not change the weight.</param>
public sealed record FundClassNavShare(string ShareClassId, decimal PriorNetAssets, decimal Distributed = 0m);

/// <summary>The part of a book-level movement allocated to one class.</summary>
/// <param name="Weight">The class's share of the classes' prior net assets.</param>
/// <param name="AllocatedMovement">Its share of the movement, rounded to the currency's minor units.</param>
/// <param name="NetAssets">Prior net assets less what the class distributed, plus the allocated movement.</param>
/// <param name="Distributed">What the class distributed since its prior dealing.</param>
public sealed record FundClassNavAllocation(string ShareClassId, decimal PriorNetAssets, decimal Weight, decimal AllocatedMovement, decimal NetAssets,
    decimal Distributed = 0m);

/// <summary>
/// Allocates a book-level movement in net assets across share classes in proportion to the net
/// assets each held after the prior common dealing. Rounding follows the largest-remainder method,
/// so the class amounts always sum exactly to the movement.
/// </summary>
/// <remarks>
/// Method <c>pro-rata-prior-net-assets-v1</c>. It allocates movements that every class shares in
/// proportion to its capital, such as investment performance and fund-wide expenses. A class-specific
/// item, such as a fee charged only to one class or a currency hedge for one class, needs its own
/// class tagging and is not covered here.
/// </remarks>
public static class FundClassNavAllocator
{
    public const string Method = "pro-rata-prior-net-assets-v1";

    public static IReadOnlyList<FundClassNavAllocation> Allocate(IReadOnlyList<FundClassNavShare> classes, decimal movement, string currency)
    {
        ArgumentNullException.ThrowIfNull(classes);
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        if (classes.Count == 0)
            throw new ArgumentException("At least one class is needed.", nameof(classes));
        if (classes.Any(static item => item is null || string.IsNullOrWhiteSpace(item.ShareClassId) || item.PriorNetAssets < 0m))
            throw new ArgumentException("Every class needs an identifier and non-negative prior net assets.", nameof(classes));
        if (classes.Any(static item => item.Distributed < 0m))
            throw new ArgumentException("A distributed amount cannot be negative.", nameof(classes));
        if (classes.Select(static item => item.ShareClassId.Trim()).Distinct(StringComparer.Ordinal).Count() != classes.Count)
            throw new ArgumentException("A class appears more than once.", nameof(classes));
        var total = classes.Sum(static item => item.PriorNetAssets);
        if (total <= 0m)
            throw new InvalidOperationException("The classes held no net assets after the prior dealing, so there is nothing to allocate by.");

        var decimals = CurrencyMinorUnits.GetPrecision(currency);
        var unit = 1m / Pow10(decimals);
        var raw = classes.Select(item => (Item: item, Weight: item.PriorNetAssets / total, Exact: movement * item.PriorNetAssets / total)).ToArray();
        var rounded = raw.Select(item => decimal.Round(item.Exact, decimals, MidpointRounding.ToZero)).ToArray();
        var residualUnits = (int)decimal.Round((movement - rounded.Sum()) / unit, 0, MidpointRounding.AwayFromZero);
        var step = Math.Sign(residualUnits) * unit;
        // Largest absolute remainder first; ties go to the larger class, then to the identifier.
        var order = Enumerable.Range(0, raw.Length)
            .OrderByDescending(index => Math.Abs(raw[index].Exact - rounded[index]))
            .ThenByDescending(index => raw[index].Item.PriorNetAssets)
            .ThenBy(index => raw[index].Item.ShareClassId, StringComparer.Ordinal)
            .ToArray();
        for (var index = 0; index < Math.Abs(residualUnits); index++)
            rounded[order[index % order.Length]] += step;

        return raw.Select((item, index) => new FundClassNavAllocation(item.Item.ShareClassId.Trim(), item.Item.PriorNetAssets, item.Weight,
            rounded[index], item.Item.PriorNetAssets - item.Item.Distributed + rounded[index], item.Item.Distributed)).ToArray();
    }

    private static decimal Pow10(int decimals)
    {
        var result = 1m;
        for (var index = 0; index < decimals; index++)
            result *= 10m;
        return result;
    }
}
