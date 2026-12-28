namespace Meridian.Testing.SyntheticFinance;

/// <summary>Bounded IID validation fixtures only. No portfolio paths or historical series.</summary>
internal static class SyntheticLossSamples
{
    internal const string Rng = "SplitMix64/1, upper 52 bits midpoint, stride 2^24";
    internal const int Normal = 0, Binomial = 1, Compound = 2;
    internal static readonly int[] Sizes = [10_000, 100_000, 1_000_000];

    internal static int Stream(int family, int sizeIndex, int replicate) =>
        1_000_000 + family * 10_000 + sizeIndex * 1_000 + replicate;

    // Partition one SplitMix64 cycle, refusing to spill into the next reserved stream.
    internal sealed class Uniform(int stream)
    {
        private readonly SyntheticRandom _random = new(unchecked((ulong)stream * (1UL << 24) * 0x9E3779B97F4A7C15UL));
        private int _remaining = 1 << 24;

        internal double Next()
        {
            if (--_remaining < 0)
                throw new InvalidOperationException("Synthetic stream exhausted.");
            return ((_random.NextUInt64() >> 12) + 0.5) / (1UL << 52);
        }
    }

    internal static IEnumerable<double> Draw(int family, int count, int stream, double scale = 1, double probability = 0.02)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (family == Binomial && !(probability is >= 0 and <= 1))
            throw new ArgumentOutOfRangeException(nameof(probability));
        if (!double.IsFinite(scale))
            throw new ArgumentOutOfRangeException(nameof(scale));
        var random = new Uniform(stream);
        // If subtraction rounds to one, the quadratic term in log(1-p) is below
        // the binary64 precision of p. Degenerate laws consume no uniforms.
        double logSurvival = 1 - probability == 1 ? -probability : Math.Log(1 - probability);
        for (int i = 0; i < count; i++)
        {
            switch (family)
            {
                case Normal:
                    // One Box-Muller variate per pair.
                    yield return scale * (5 + 2 * Math.Sqrt(-2 * Math.Log(random.Next())) * Math.Cos(2 * Math.PI * random.Next()));
                    break;
                case Binomial:
                    if (probability is 0 or 1)
                    {
                        yield return scale * (100 * probability);
                        break;
                    }
                    // Geometric waiting times between defaults in 100 trials.
                    int defaults = 0;
                    for (int trial = 0; ;)
                    {
                        double failures = Math.Log(random.Next()) / logSurvival;
                        if (failures >= 100 - trial)
                            break;
                        trial += 1 + (int)failures;
                        defaults++;
                    }
                    yield return scale * defaults;
                    break;
                case Compound:
                    // Rate two count by exponential arrivals, independently marked 1 or 3.
                    int severity = 0;
                    for (double product = random.Next(); product > Math.Exp(-2); product *= random.Next())
                        severity += random.Next() < 0.5 ? 1 : 3;
                    yield return scale * severity;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(family));
            }
        }
    }
}
