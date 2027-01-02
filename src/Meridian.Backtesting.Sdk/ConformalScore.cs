using System.Numerics;

namespace Meridian.Backtesting.Sdk;

/// <summary>
/// Compare normalized errors as ratios. Rounding 1/3 before multiplying by 3 would exclude
/// a residual of exactly 1. Convert to decimal only after scaling, rounding widths outward.
/// </summary>
internal readonly record struct ConformalScore(BigInteger Error, BigInteger Scale) : IComparable<ConformalScore>
{
    private static readonly BigInteger One = BigInteger.Pow(10, 28);
    private static readonly BigInteger Largest = new(decimal.MaxValue);

    private static BigInteger Units(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var coefficient = (BigInteger)(uint)bits[0] | ((BigInteger)(uint)bits[1] << 32)
            | ((BigInteger)(uint)bits[2] << 64);
        return (value < 0 ? -coefficient : coefficient) * BigInteger.Pow(10, 28 - value.Scale);
    }

    internal static long Rank(int samples, decimal coverage) =>
        (long)(((samples + 1L) * Units(coverage) + One - 1) / One);

    internal static ConformalScore From(CalibrationObservation row) =>
        new(BigInteger.Abs(Units(row.Actual) - Units(row.Forecast.Point)), Units(row.Forecast.Scale));

    public int CompareTo(ConformalScore other) => (Error * other.Scale).CompareTo(other.Error * Scale);

    internal static bool BoundsFit(decimal point, decimal halfWidth) =>
        BigInteger.Abs(Units(point)) + Units(halfWidth) <= Largest * One;

    internal decimal? Width(decimal scale)
    {
        var numerator = Error * Units(scale);
        var denominator = Scale;
        for (var digits = 28; digits >= 0; digits--)
        {
            var value = (numerator + denominator - 1) / denominator;
            if (value <= Largest)
                return new decimal((int)(uint)(value & uint.MaxValue), (int)(uint)((value >> 32) & uint.MaxValue),
                    (int)(uint)(value >> 64), false, (byte)digits);
            denominator *= 10;
        }
        return null;
    }
}
