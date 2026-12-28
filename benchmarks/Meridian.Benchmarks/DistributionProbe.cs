#if !PIPELINE_BUDGET_ONLY
using Meridian.FSharp.Risk;

namespace Meridian.Benchmarks;

internal static class DistributionProbe
{
    internal static int Run()
    {
        foreach (int n in new[] { 252, 2520, 100_000, 1_000_000 })
            foreach (string kind in new[] { "ordinary", "offset", "tail", "weighted" })
            {
                double origin = kind == "offset" ? 1e12 : 0;
                var values = new double[n];
                var weights = kind == "weighted" ? new double[n] : null;
                for (int i = 0; i < n; i++)
                {
                    values[i] = origin + (kind == "tail" && i % 127 == 0 ? 1000 : i % 7 - 3);
                    if (weights is not null)
                        weights[i] = 1 + i % 5;
                }
                DistributionSummary Kernel() => weights is null
                    ? Distribution.Describe(values, "USD", "day")
                    : Distribution.DescribeWeighted(values, weights, "USD", "day");

                var oracle = Reference(values, weights, origin);
                var actual = Kernel().Cumulants;
                var errors = actual.Select((m, i) => Math.Abs(m.Value!.Value - oracle[i])).ToArray();
                if (errors.Where((error, i) => error > 1e-11 + 1e-12 * Math.Abs(oracle[i])).Any())
                    throw new InvalidOperationException("Cumulant parity failed.");
                Console.WriteLine(FormattableString.Invariant($"error-{kind},{n},{errors[0]:G4},{errors[1]:G4},{errors[2]:G4},{errors[3]:G4}"));
                DistributionTiming.Measure(kind, n, Kernel, Math.Max(1, 100_000 / n));
                DistributionTiming.Measure($"decimal-{kind}", n, () => Reference(values, weights, origin), Math.Max(1, 10_000 / n));
            }
        return 0;
    }

    // Independent two-pass decimal reference. The fixture's origin is known and the
    // shifted values and weights are small integers. No conversion via the kernel.
    private static double[] Reference(double[] x, double[]? weights, double origin)
    {
        decimal mass = 0, sum = 0;
        for (int i = 0; i < x.Length; i++)
        {
            decimal w = (decimal)(weights?[i] ?? 1);
            mass += w;
            sum += w * (decimal)(x[i] - origin);
        }
        decimal mean = sum / mass, m2 = 0, m3 = 0, m4 = 0;
        for (int i = 0; i < x.Length; i++)
        {
            decimal w = (decimal)(weights?[i] ?? 1);
            decimal d = (decimal)(x[i] - origin) - mean;
            m2 += w * d * d;
            m3 += w * d * d * d;
            m4 += w * d * d * d * d;
        }
        decimal v = m2 / mass;
        return [origin + (double)mean, (double)v, (double)(m3 / mass), (double)(m4 / mass - 3 * v * v)];
    }
}
#endif
