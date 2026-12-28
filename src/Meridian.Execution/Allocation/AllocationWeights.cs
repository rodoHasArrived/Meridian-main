using System.Numerics;

namespace Meridian.Execution.Allocation;

/// <summary>One common denominator for all destinations, including mixed decimal scales.</summary>
internal sealed class AllocationWeights
{
    private const decimal Scale = 10_000_000_000_000_000_000_000_000_000m;
    internal Dictionary<string, BigInteger> Numerators { get; } = new(StringComparer.Ordinal);
    internal BigInteger Total { get; }

    internal AllocationWeights(IReadOnlyDictionary<string, decimal> weights)
    {
        AllocationRule.ValidateWeights(weights, nameof(weights));
        foreach (var (id, weight) in weights)
        {
            var numerator = Units(weight);
            Numerators.Add(id, numerator);
            Total += numerator;
        }
    }

    // Only the displayed ratio is rounded. A share decision always uses the original integers.
    internal decimal DisplayWeight(BigInteger numerator)
    {
        var quotient = BigInteger.DivRem(numerator * (BigInteger)Scale, Total, out var remainder);
        if (2 * remainder > Total || (2 * remainder == Total && !quotient.IsEven))
            quotient++;
        return (decimal)quotient / Scale;
    }

    internal static decimal Gross(long quantity, decimal price)
    {
        var gross = quantity * price;
        if (Units(gross) != quantity * Units(price))
            throw new OverflowException("The allocation amount cannot be represented exactly as a decimal.");
        return gross;
    }

    // Express a decimal in units of 10^-28 without overflowing its 96-bit coefficient.
    private static BigInteger Units(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var magnitude = unchecked((BigInteger)(uint)bits[0] | (BigInteger)(uint)bits[1] << 32 | (BigInteger)(uint)bits[2] << 64);
        return (value < 0m ? -magnitude : magnitude) * BigInteger.Pow(10, 28 - value.Scale);
    }
}
