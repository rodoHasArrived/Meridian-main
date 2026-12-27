using System.Diagnostics;
using Meridian.DataIntegration.Monitoring.DataQuality;

namespace Meridian.Benchmarks;

internal static class LatencyMeanProbe
{
    internal static int Run()
    {
        using var histogram = new LatencyHistogram();
        for (var symbol = 0; symbol < 50; symbol++)
        {
            var name = $"SYM{symbol}";
            for (var sample = 0; sample < 100_000; sample++)
                histogram.RecordLatency(name, symbol + sample % 137 / 10000d);
        }

        var expected = histogram.GetStatistics().GlobalMeanMs;
        _ = histogram.GlobalMeanMs();
        const int calls = 1_000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < calls; i++)
            if (histogram.GlobalMeanMs() != expected)
                throw new InvalidDataException("Global mean differs from the distribution mean.");
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds / calls;
        var bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / calls;
        Console.WriteLine($"50 x 100,000 samples, mean {expected} ms, {ms:F5} ms and {bytes} bytes per call");
        return ms < 1 && bytes < 100_000 ? 0 : 1;
    }
}
