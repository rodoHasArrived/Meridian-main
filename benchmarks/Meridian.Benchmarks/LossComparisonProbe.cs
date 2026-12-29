#if !PIPELINE_BUDGET_ONLY
using System.Text.Json;
using Meridian.Backtesting.Research;
using Meridian.Testing.SyntheticFinance;
using static Meridian.Testing.SyntheticFinance.SyntheticLossSamples;

namespace Meridian.Benchmarks;

internal static class LossComparisonProbe
{
    private static LossSampleRun Describe(AnalyticalLossModel model, int stream, int count, int replicate = 900) =>
        new($"validation/{model.Family}/{stream}", Rng, stream, $"single stream, replicate {replicate}", count,
            model.Unit, model.Horizon, model.Direction, "IID", true);

    internal static int Credit()
    {
        var model = AnalyticalLossModel.Credit();
        int stream = Stream(Binomial, 0, 900);
        var run = Describe(model, stream, Sizes[0]);
        var result = LossModelComparison.Compare(model, run, Draw(Binomial, run.Count, stream, 60_000));
        Console.WriteLine(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
        return result.Status switch { "WithinBounds" => 0, "Discrepancy" => 1, _ => 2 };
    }

    internal static int Holdout()
    {
        for (int family = Normal; family <= Compound; family++)
            for (int size = 0; size < Sizes.Length; size++)
            {
                var model = Model(family);
                int n = Sizes[size], alarms = 0;
                for (int rep = 400; rep < 800; rep++)
                {
                    int stream = Stream(family, size, rep);
                    var result = LossModelComparison.Compare(model, Describe(model, stream, n, rep), Draw(family, n, stream));
                    if (result.Checks.Count != 4 || result.Observations != n)
                        throw new InvalidOperationException(result.Reason);
                    if (result.Checks.Any(x => x.Status != "WithinBounds"))
                        alarms++;
                }
                Console.WriteLine($"{model.Family},{n},{alarms}");
            }
        return 0;
    }

    private static AnalyticalLossModel Model(int family) => family switch
    {
        Normal => AnalyticalLossModel.Normal(5, 2),
        Binomial => AnalyticalLossModel.Binomial(100, 0.02),
        Compound => AnalyticalLossModel.CompoundPoisson(2, [1, 3], [1, 1]),
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    internal static int Run(bool asJson)
    {
        List<LossComparison>? reports = asJson ? [] : null;
        for (int family = Normal; family <= Compound; family++)
            for (int size = 0; size < Sizes.Length; size++)
            {
                var model = Model(family);
                int n = Sizes[size], stream = Stream(family, size, 900);
                var run = Describe(model, stream, n);
                IEnumerable<double> Generate() => Draw(family, n, stream);
                LossComparison EndToEnd() => LossModelComparison.Compare(model, run, Generate());
                if (reports is not null)
                {
                    reports.Add(EndToEnd());
                    continue;
                }

                Measure(model, run, Generate, EndToEnd);
                GC.Collect();
                using var probe = new ResourceProbe();
                GC.KeepAlive(EndToEnd());
                var peak = probe.Finish();
                Console.WriteLine($"memory-{model.Family},{n},{peak.PeakManagedBytes},{peak.PeakWorkingSetBytes}");
            }
        if (reports is null)
            return 0;

        Console.WriteLine(JsonSerializer.Serialize(reports, JsonSerializerOptions.Web));
        return reports.Any(r => r.Status == "Discrepancy") ? 1 : reports.All(r => r.Status == "WithinBounds") ? 0 : 2;
    }

    // Keep buffered checks in their own stack frame. A growing LINQ buffer can leave
    // rented segments in the process pool even after the input is no longer reachable.
    private static void Measure(AnalyticalLossModel model, LossSampleRun run,
        Func<IEnumerable<double>> generate, Func<LossComparison> endToEnd)
    {
        int n = run.Count;
        string id = model.Family;
        var sample = new double[n];
        int count = 0;
        foreach (double value in generate())
            sample[count++] = value;
        if (count != n)
            throw new InvalidOperationException("Incomplete synthetic sample.");

        LossComparison Compare() => LossModelComparison.Compare(model, run, sample);
        var result = Compare();
        if (result.Observations != n || result.Checks.Count != 4 ||
            !result.Checks.SequenceEqual(endToEnd().Checks))
            throw new InvalidOperationException("Seeded replay mismatch.");
        var direct = LossCalibration.TwoPass(sample);
        double maxError = 0;
        for (int i = 0; i < direct.Length; i++)
        {
            double actual = result.Checks[i].Observed ?? throw new InvalidOperationException("Observation missing.");
            double error = Math.Abs(actual - direct[i]);
            // An arithmetic cross-check only, of order N times unit roundoff for plain sums.
            if (!double.IsFinite(error) || error > 2e-10 + 2e-10 * Math.Abs(direct[i]))
                throw new InvalidOperationException("Streaming and two-pass estimates disagree.");
            maxError = Math.Max(maxError, error);
        }
        Console.WriteLine(FormattableString.Invariant($"smoke-{id},{n},{run.Seed},{result.Status},{maxError:G4}"));
        DistributionTiming.Measure($"generate-{id}", n, () => generate().Sum());
        DistributionTiming.Measure($"compare-{id}", n, Compare);
        DistributionTiming.Measure($"stream-{id}", n, endToEnd);
    }
}
#endif
