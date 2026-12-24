using System.Diagnostics;
using System.Globalization;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Monitoring;
using Meridian.Core.Pipeline;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;

// Measures the live pipeline as the host composes it: write-ahead log, dedup ledger and JSONL day
// files. See README.md for the options.
var symbols = (int)Number("symbols", 100);
var events = (int)Number("events", 100_000);
var rate = Number("rate", 0);
var batch = (int)Number("batch", 5_000);
var savePointMs = Number("save-point-ms", 1_000);
var parent = Text("root", Path.GetTempPath());

var root = Path.Combine(parent, $"meridian-live-ingest-{Guid.NewGuid():N}");
try
{
    await RunAsync(Path.Combine(root, "warmup"), Math.Min(events, 5_000), report: false);
    await RunAsync(Path.Combine(root, "run"), events, report: true);
}
finally
{
    if (Directory.Exists(root))
        Directory.Delete(root, recursive: true);
}

async Task RunAsync(string directory, int count, bool report)
{
    var options = new StorageOptions { RootPath = directory };
    var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options), JsonlBatchOptions.Default);
    await using var ledger = new PersistentDedupLedger(Path.Combine(directory, "_dedup"));
    ledger.Initialize();
    var latencies = new LatencyRecorder(count);
    await using var pipeline = new EventPipeline(
        sink, EventPipelinePolicy.DurableStreaming, batchSize: batch,
        wal: new WriteAheadLog(Path.Combine(directory, "_wal")), metrics: latencies, dedupLedger: ledger,
        savePointInterval: savePointMs > 0 ? TimeSpan.FromMilliseconds(savePointMs) : null);
    await pipeline.RecoverAsync();

    GC.Collect();
    var allocated = GC.GetTotalAllocatedBytes(precise: true);
    var paused = GC.GetTotalPauseDuration();
    var elapsed = Stopwatch.StartNew();
    var dropped = rate > 0
        ? await Task.Factory.StartNew(() => OfferAtRate(pipeline, count), TaskCreationOptions.LongRunning)
        : await PublishAllAsync(pipeline, count);
    await pipeline.FlushAsync();
    elapsed.Stop();

    if (!report)
        return;

    var stored = count - dropped;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"symbols={symbols} batch={batch} savePointMs={savePointMs} rate={rate} events={count} | " +
        $"stored/s={stored / elapsed.Elapsed.TotalSeconds:F0} dropped={dropped} peakQueue={pipeline.PeakQueueSize} | " +
        $"latency ms p50={latencies.Percentile(0.5):F2} p95={latencies.Percentile(0.95):F2} p99={latencies.Percentile(0.99):F2} p99.9={latencies.Percentile(0.999):F2} | " +
        $"fsyncs/event={(double)sink.GetStatistics().FsyncCount / stored:F3} bytes/event={(double)(GC.GetTotalAllocatedBytes(precise: true) - allocated) / stored:F0} " +
        $"gcPauseMs={(GC.GetTotalPauseDuration() - paused).TotalMilliseconds:F0}"));
}

async Task<int> PublishAllAsync(EventPipeline pipeline, int count)
{
    for (var i = 1; i <= count; i++)
        await pipeline.PublishAsync(Event(i));
    return 0;
}

// Offers events on a fixed schedule whether or not the pipeline keeps up, as a feed does.
int OfferAtRate(EventPipeline pipeline, int count)
{
    var dropped = 0;
    var started = Stopwatch.GetTimestamp();
    for (var i = 1; i <= count; i++)
    {
        var due = started + (long)(i / rate * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < due)
            Thread.Sleep(0);
        if (!pipeline.TryPublish(Event(i)))
            dropped++;
    }

    return dropped;
}

MarketEvent Event(int i)
{
    var now = DateTimeOffset.UtcNow;
    // A multiplicative step spreads consecutive events over the symbols.
    var symbol = $"SYM{(int)((uint)i * 2654435761 % (uint)symbols):D4}";
    return MarketEvent.Trade(now, symbol,
        new Trade(now, symbol, 100m + (i % 1_000 / 100m), 100 + (i % 500), AggressorSide.Buy, i, "S", "XNAS"), "ALPACA", i);
}

double Number(string name, double fallback) =>
    double.Parse(Text(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

string Text(string name, string fallback)
{
    var index = Array.IndexOf(args, "--" + name);
    return index < 0 ? fallback : args[index + 1];
}

/// <summary>Keeps the pipeline's own latency samples (one stored event in eight).</summary>
internal sealed class LatencyRecorder(int events) : IEventMetrics
{
    private readonly List<double> _milliseconds = new((events / 8) + 1);
    private bool _sorted;

    public double Percentile(double quantile)
    {
        if (!_sorted)
            _milliseconds.Sort();
        _sorted = true;
        return _milliseconds.Count == 0 ? 0 : _milliseconds[Math.Min(_milliseconds.Count - 1, (int)(quantile * _milliseconds.Count))];
    }

    public void RecordLatency(long startTimestamp) => _milliseconds.Add(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    public long Published => 0;
    public long Dropped => 0;
    public long Integrity => 0;
    public long Trades => 0;
    public long DepthUpdates => 0;
    public long Quotes => 0;
    public long HistoricalBars => 0;
    public double EventsPerSecond => 0;
    public double DropRate => 0;
    public void IncPublished() { }
    public void IncDropped() { }
    public void IncIntegrity() { }
    public void IncTrades() { }
    public void IncDepthUpdates() { }
    public void IncQuotes() { }
    public void IncHistoricalBars() { }
    public void Reset() { }
    public MetricsSnapshot GetSnapshot() => default;
}
