#if !PIPELINE_BUDGET_ONLY
using Meridian.Testing.SyntheticFinance;
using static Meridian.Testing.SyntheticFinance.SyntheticLossSamples;

namespace Meridian.Benchmarks;

/// <summary>Independent reference samplers and two-pass arithmetic. Never used to compute candidate moments.</summary>
internal static class LossCalibration
{
    private static readonly double[] BinomialCdf = Cdf(100, Math.Pow(0.98, 100), i => (101d - i) / (49 * i));
    private static readonly double[] PoissonCdf = Cdf(32, Math.Exp(-1), i => 1d / i);

    private static double[] Cdf(int end, double mass, Func<int, double> ratio)
    {
        var cumulative = new double[end + 1];
        cumulative[0] = mass;
        for (int i = 1; i <= end; i++)
        {
            mass *= ratio(i);
            cumulative[i] = cumulative[i - 1] + mass;
        }
        cumulative[end] = 1;
        return cumulative;
    }

    private static int Invert(double u, double[] cdf)
    {
        int i = 0;
        while (u > cdf[i])
            i++;
        return i;
    }

    private static double ReferenceDraw(int family, Uniform random)
    {
        if (family == Binomial)
            return Invert(random.Next(), BinomialCdf);
        if (family == Compound)
            return Invert(random.Next(), PoissonCdf) + 3 * Invert(random.Next(), PoissonCdf);

        // Marsaglia polar, independent of the candidate's trigonometric implementation.
        while (true)
        {
            double x = 2 * random.Next() - 1, y = 2 * random.Next() - 1;
            double r = x * x + y * y;
            if (r > 0 && r < 1)
                return 5 + 2 * x * Math.Sqrt(-2 * Math.Log(r) / r);
        }
    }

    internal static double[] TwoPass(double[] values)
    {
        int n = values.Length;
        double average = values.Average(), s2 = 0, s3 = 0, s4 = 0;
        foreach (double x in values)
        {
            double d = x - average;
            s2 += d * d;
            s3 += d * d * d;
            s4 += d * d * d * d;
        }
        double v = s2 / n;
        return [average, v, s3 / n / Math.Pow(v, 1.5), s4 / n / (v * v) - 3];
    }

    private static double[] Distances(double[] values, int family)
    {
        int n = values.Length;
        (double mean, double variance, double third, double fourth) = family switch
        {
            Normal => (5d, 4d, 0d, 0d),
            Binomial => (2d, 1.96, 1.8816, 1.729504),
            _ => (4d, 10d, 28d, 82d)
        };
        var observed = TwoPass(values);
        return
        [
            Math.Abs(observed[0] - mean) / Math.Sqrt(variance / n),
            Math.Abs(observed[1] - variance * (n - 1) / n),
            Math.Abs(observed[2] - third / Math.Pow(variance, 1.5)),
            Math.Abs(observed[3] - fourth / (variance * variance))
        ];
    }

    public static int Run()
    {
        for (int family = Normal; family <= Compound; family++)
            for (int size = 0; size < Sizes.Length; size++)
            {
                int n = Sizes[size];
                var buffer = new double[n];
                var calibration = new double[399][];
                for (int rep = 0; rep < calibration.Length; rep++)
                {
                    var random = new Uniform(Stream(family, size, rep));
                    for (int i = 0; i < n; i++)
                        buffer[i] = ReferenceDraw(family, random);
                    calibration[rep] = Distances(buffer, family);
                }
                var limits = Enumerable.Range(0, 4).Select(i => calibration.Select(row => row[i]).Order().ElementAt(397)).ToArray();
                int alarms = 0;
                for (int rep = 400; rep < 800; rep++)
                {
                    int j = 0;
                    foreach (double x in Draw(family, n, Stream(family, size, rep)))
                        buffer[j++] = x;
                    if (Distances(buffer, family).Where((d, i) => !double.IsFinite(d) || d > limits[i]).Any())
                        alarms++;
                }
                Console.WriteLine(FormattableString.Invariant(
                    $"{family},{n},{limits[0]:R},{limits[1]:R},{limits[2]:R},{limits[3]:R},{alarms}"));
            }
        return 0;
    }
}
#endif
