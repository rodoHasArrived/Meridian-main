#if !PIPELINE_BUDGET_ONLY
using System.Diagnostics;
using System.Globalization;

namespace Meridian.Benchmarks;

// A focused Release probe, like WorkflowProbe. Report whole-process allocation for parallel I/O.
internal static class DistributionTiming
{
    public static void Measure(string name, int n, Func<object> run, int batch = 1, int repeats = 9)
    {
        for (int i = 0; i < 3; i++)
            GC.KeepAlive(run());

        var times = new double[repeats];
        var allocations = new long[repeats];
        var collections = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
        for (var i = 0; i < repeats; i++)
        {
            var before = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            for (var j = 0; j < batch; j++)
                GC.KeepAlive(run());
            times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / batch;
            allocations[i] = (GC.GetTotalAllocatedBytes(true) - before) / batch;
        }
        Array.Sort(times);
        Array.Sort(allocations);
        var median = times[repeats / 2];
        var mad = times.Select(t => Math.Abs(t - median)).Order().ElementAt(repeats / 2);
        var gc = string.Join("/", collections.Select((count, i) => GC.CollectionCount(i) - count));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name},{n},{repeats},{batch},{median:F3},{mad:F3},{n * 1e6 / median:F0},{allocations[repeats / 2]},{gc}"));
    }
}
#endif
