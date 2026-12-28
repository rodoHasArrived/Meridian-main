using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Core.Pipeline;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;

namespace Meridian.Benchmarks;

/// <summary>
/// Measures the live storage pipeline as a host composes it: queue, dedup, WAL and data files on a real
/// disk, until every event is committed. The other pipeline benchmarks stop at memory and cannot see
/// flush cost or cost that grows with the size of a day file.
/// </summary>
/// <remarks>
/// <c>dotnet Meridian.Benchmarks.dll --durable-pipeline [--output file] [--directory path]</c>. Use
/// <c>--stall-batch</c> for a negative control and <c>--crash-check</c> for process-kill recovery.
/// </remarks>
public static partial class DurablePipelineProbe
{
    private const double MinimumEventsPerSecond = 2_000;
    private const double MaximumFlushesPerEvent = 0.02;
    private const double MinimumLargeFileRatio = 0.5;
    private const int LargeFileMegabytes = 150;

    public static async Task<int> RunAsync(string[] args)
    {
        if (Option(args, "--crash-child") is { } child)
            return await CrashChildAsync(child, int.Parse(Option(args, "--phase")!));

        var directory = Path.Combine(Option(args, "--directory") ?? Path.GetTempPath(), $"meridian-durable-{Guid.NewGuid():N}");
        try
        {
            if (args.Contains("--crash-check"))
                return await CrashCheckAsync(directory);

            await MeasureAsync(Path.Combine(directory, "warm-up"), 5_000, 50, 0);
            var spread = await MeasureAsync(Path.Combine(directory, "spread"), 100_000, 50, 0);
            var fresh = await MeasureAsync(Path.Combine(directory, "fresh"), 50_000, 1, 0);
            var large = await MeasureAsync(Path.Combine(directory, "large"), 50_000, 1, LargeFileMegabytes);

            var parquet = new List<Measurement>();
            var paced = new List<Measurement>();
            var parquetPaced = new List<Measurement>();
            var stall = args.Contains("--stall-batch") ? 20 : 0;
            for (var i = 0; i < 3; i++)
            {
                parquet.Add(await MeasureAsync(Path.Combine(directory, $"parts-{i}"), 50_000, 50, 0, parquet: true));
                paced.Add(await MeasureAsync(Path.Combine(directory, $"paced-{i}"), 30_000, 50, 0, rate: 10_000, stallMs: stall));
                parquetPaced.Add(await MeasureAsync(Path.Combine(directory, $"parts-paced-{i}"), 15_000, 50, 0, parquet: true, rate: 5_000));
            }

            var failures = new List<string>();
            if (parquet.OrderBy(m => m.EventsPerSecond).ElementAt(1).EventsPerSecond < 15_000)
                failures.Add("Parquet median throughput below 15,000/s");
            if (paced.OrderBy(m => m.P99Ms).ElementAt(1).P99Ms > 18)
                failures.Add("10,000/s median p99 above 18 ms");
            if (parquetPaced.OrderBy(m => m.P99Ms).ElementAt(1).P99Ms > 15)
                failures.Add("Parquet 5,000/s median p99 above 15 ms");
            if (spread.EventsPerSecond < MinimumEventsPerSecond)
                failures.Add($"50 symbols: {spread.EventsPerSecond:F0} events/s is below {MinimumEventsPerSecond:F0}");
            if (spread.FlushesPerEvent > MaximumFlushesPerEvent)
                failures.Add($"50 symbols: {spread.FlushesPerEvent:F4} data-file flushes per event is above {MaximumFlushesPerEvent}");
            if (large.EventsPerSecond < fresh.EventsPerSecond * MinimumLargeFileRatio)
                failures.Add($"a {LargeFileMegabytes} MB day file runs at {large.EventsPerSecond / fresh.EventsPerSecond:P0} of an empty one; the limit is {MinimumLargeFileRatio:P0}");

            var report = JsonSerializer.Serialize(
                new { spread, fresh, large, parquet, paced, parquetPaced, largeFileMegabytes = LargeFileMegabytes, failures, processors = Environment.ProcessorCount },
                new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Console.WriteLine(report);
            if (Option(args, "--output") is { } output)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
                await File.WriteAllTextAsync(output, report);
            }

            return failures.Count == 0 ? 0 : 1;
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static string? Option(string[] args, string name) =>
        Array.IndexOf(args, name) is >= 0 and var index && index + 1 < args.Length ? args[index + 1] : null;

    internal static async Task<Measurement> MeasureAsync(string root, int events, int symbols, int existingMegabytes,
        Func<Task>? ready = null, Action? flushed = null, bool parquet = false, int rate = 0, int stallMs = 0)
    {
        var options = new StorageConfig().ToStorageOptions(root, compress: null);
        var policy = new JsonlStoragePolicy(options);
        var workload = CreateWorkload(events, symbols);
        if (existingMegabytes > 0)
            CreateExistingFile(policy.GetPath(workload[0]), existingMegabytes);

        var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.Default, null, null, Path.Combine(root, "_wal", "sink-checkpoint.json"));
        await using var ledger = new PersistentDedupLedger(Path.Combine(root, "_dedup"));
        await ledger.InitializeAsync();
        var latencies = rate > 0 ? new double[events] : [];
        var observed = 0;
        var batches = 0;
        double longestGapMs = 0;
        double pauseInGapMs = 0;
        var lastPause = GC.GetTotalPauseDuration();
        long lastFlush = 0;
        var sendDelays = rate > 0 ? new double[events] : [];
        long started = 0;
        long Intended(int index) => started + (long)index * Stopwatch.Frequency / rate;
        void Observe(int size)
        {
            if (stallMs > 0)
                Thread.Sleep(stallMs);
            var now = Stopwatch.GetTimestamp();
            var pause = GC.GetTotalPauseDuration();
            var gap = Stopwatch.GetElapsedTime(lastFlush, now).TotalMilliseconds;
            if (gap > longestGapMs)
            {
                longestGapMs = gap;
                pauseInGapMs = (pause - lastPause).TotalMilliseconds;
            }
            batches++;
            lastFlush = now;
            lastPause = pause;
            for (var i = 0; i < size; i++, observed++)
                latencies[observed] = Stopwatch.GetElapsedTime(Intended(observed), now).TotalMilliseconds;
        }

        await using var pipeline = new EventPipeline(parquet ? new CompositeSink([sink, new ParquetStorageSink(options)],
            backlogDirectory: Path.Combine(root, "_backlog")) : sink, EventPipelinePolicy.DurableStreaming,
            wal: new WriteAheadLog(Path.Combine(root, "_wal")), dedupLedger: ledger, checkpointInterval: TimeSpan.FromSeconds(1))
        {
            WalBatchFlushed = rate > 0 ? Observe : null
        };
        await pipeline.RecoverAsync();

        if (ready is not null)
            await ready();
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        lastPause = GC.GetTotalPauseDuration();
        lastFlush = started = Stopwatch.GetTimestamp();
        for (var i = 0; i < events; i++)
        {
            if (rate > 0)
            {
                var due = Intended(i);
                long sent;
                while ((sent = Stopwatch.GetTimestamp()) < due)
                    Thread.SpinWait(16);
                // Diagnostic only. The gate still includes this delay from the intended send time.
                sendDelays[i] = Stopwatch.GetElapsedTime(due, sent).TotalMilliseconds;
            }
            await pipeline.PublishAsync(workload[i]);
        }
        await pipeline.FlushAsync();
        var elapsed = Stopwatch.GetElapsedTime(started);
        flushed?.Invoke();
        if (pipeline.ConsumedCount != events)
            throw new InvalidOperationException($"Stored {pipeline.ConsumedCount} of {events} events.");

        if (rate > 0 && observed != events)
            throw new InvalidOperationException($"Timed {observed} of {events} WAL records.");
        Array.Sort(latencies);
        Array.Sort(sendDelays);
        double Percentile(double p) => rate == 0 ? 0 : latencies[(int)Math.Ceiling(p * events) - 1];
        return new Measurement(events, symbols, events / elapsed.TotalSeconds,
            (double)sink.GetStatistics().FsyncCount / events, (GC.GetTotalAllocatedBytes(precise: true) - allocated) / events,
            rate, Percentile(0.5), Percentile(0.99), Percentile(0.999), batches,
            rate == 0 ? 0 : sendDelays[(int)Math.Ceiling(0.99 * events) - 1], longestGapMs, pauseInGapMs);
    }

    // Whatever format the sink writes for this configuration, the file already holds this much.
    private static void CreateExistingFile(string path, int megabytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        using Stream content = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(file, CompressionLevel.NoCompression)
            : file;
        var block = new byte[1024 * 1024];
        new Random(1).NextBytes(block);
        for (var i = 0; i < block.Length; i++)
            block[i] = (byte)('a' + block[i] % 26);
        block[^1] = (byte)'\n';
        for (var i = 0; i < megabytes; i++)
            content.Write(block);
    }

    private static MarketEvent[] CreateWorkload(int count, int symbols)
    {
        var random = new Random(42);
        // One fixed session, so a run around midnight UTC does not split its files.
        var start = new DateTimeOffset(2026, 12, 21, 14, 30, 0, TimeSpan.Zero);
        var events = new MarketEvent[count];
        for (var i = 0; i < count; i++)
        {
            var symbol = $"SYM{random.Next(symbols)}";
            var at = start.AddMilliseconds(i);
            events[i] = MarketEvent.Trade(at, symbol,
                new Trade(at, symbol, 100m + random.Next(40_000) / 100m, random.Next(1, 1_000),
                    i % 2 == 0 ? AggressorSide.Buy : AggressorSide.Sell, i + 1, "BENCH", "XNAS"), source: "BENCH", seq: i + 1);
        }

        return events;
    }

    internal sealed record Measurement(int Events, int Symbols, double EventsPerSecond, double FlushesPerEvent, long AllocatedBytesPerEvent,
        int OfferedRate, double P50Ms, double P99Ms, double P999Ms,
        int TimedBatches, double SendP99Ms, double LongestWalGapMs, double GcPauseInLongestGapMs);
}
