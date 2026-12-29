using System.Diagnostics;
using Meridian.Application.Monitoring;
using Meridian.QuantScript.Api;

// Compare against a direct two-pass window, avoiding per-window LINQ allocations.
// Timings describe this process only. Validate every output before reporting.
var random = new Random(101);
var values = Enumerable.Range(0, 1_000_000).Select(_ => 0.05 * (random.NextDouble() - 0.5)).ToArray();
Console.WriteLine($"Runtime {Environment.Version}, {values.Length:N0} synthetic returns");
foreach (var window in new[] { 20, 252, 1000 })
{
    foreach (var sd in new[] { false, true })
    {
        var warmup = values[..4096];
        Direct(warmup, window, sd);
        RollingMoments.Calculate(warmup, window, sd);
        var reference = Measure(() => Direct(values, window, sd));
        var rolling = Measure(() => RollingMoments.Calculate(values, window, sd));
        if (args.Contains("--legacy"))
        {
            var legacy = Measure(() => Legacy(values, window, sd));
            Console.WriteLine($"Legacy {window} {(sd ? "sd" : "mean")} {legacy.Ms:F1} ms, allocated {legacy.Bytes:N0} bytes");
            for (var i = window - 1; i < values.Length; i++)
                if (!(Math.Abs(legacy.Result[i] - rolling.Result[i]) < 1e-12))
                    throw new InvalidOperationException($"Legacy mismatch at {i}");
        }
        double worst = 0;
        for (var i = 0; i < values.Length; i++)
        {
            if (i < window - 1 && double.IsNaN(rolling.Result[i]))
                continue;
            worst = Math.Max(worst, Math.Abs(reference.Result[i] - rolling.Result[i]));
        }
        if (!(worst < 1e-12))
            throw new InvalidOperationException($"Mismatch {worst}");
        Console.WriteLine($"{window,4} {(sd ? "sd" : "mean"),4} direct {reference.Ms:F1} ms, rolling {rolling.Ms:F1} ms, allocated {rolling.Bytes:N0} bytes, max error {worst:E2}");
    }
}

foreach (var size in new[] { 8, 16 })
{
    var sampler = new LatencyBlockSampler(size, seed: 2025);
    var counts = new int[size];
    var start = Stopwatch.GetTimestamp();
    for (var i = 0; i < values.Length; i++)
        if (sampler.ShouldSample())
            counts[i % size]++;
    var time = Stopwatch.GetElapsedTime(start);
    Console.WriteLine($"Block {size}: {counts.Sum()} observations, phase counts {counts.Min()}–{counts.Max()}, {time.TotalNanoseconds / values.Length:F1} ns/event");
}

static (double[] Result, double Ms, long Bytes) Measure(Func<double[]> operation)
{
    var start = Stopwatch.GetTimestamp();
    var bytes = GC.GetAllocatedBytesForCurrentThread();
    var result = operation();
    return (result, Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - bytes);
}

static double[] Direct(double[] input, int window, bool sd)
{
    var output = new double[input.Length];
    Array.Fill(output, double.NaN, 0, window - 1);
    for (var end = window - 1; end < input.Length; end++)
    {
        var sample = input.AsSpan(end - window + 1, window);
        double sum = 0;
        foreach (var x in sample)
            sum += x;
        var mean = sum / window;
        double m2 = 0;
        if (sd)
            foreach (var x in sample)
                m2 += (x - mean) * (x - mean);
        output[end] = sd ? Math.Sqrt(m2 / (window - 1)) : mean;
    }
    return output;
}

// Reproduce the original StatisticsEngine enumeration and materialization costs.
// Keep this optional because the largest window allocates many gigabytes in total.
static double[] Legacy(IReadOnlyList<double> input, int window, bool sd)
{
    var output = new double[input.Count];
    Array.Fill(output, double.NaN, 0, window - 1);
    for (var end = window - 1; end < input.Count; end++)
    {
        var sample = input.Skip(end - window + 1).Take(window);
        if (!sd)
        {
            output[end] = sample.Average();
            continue;
        }
        var list = sample.ToList().ToList();
        var mean = list.Average();
        output[end] = Math.Sqrt(list.Sum(x => (x - mean) * (x - mean)) / (list.Count - 1));
    }
    return output;
}
