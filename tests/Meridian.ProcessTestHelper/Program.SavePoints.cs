using System.Globalization;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Pipeline;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;

namespace Meridian.ProcessTestHelper;

/// <summary>A live-shaped pipeline: write-ahead log, dedup ledger, JSONL day files and save points.</summary>
public sealed class SavePointPipeline : IAsyncDisposable
{
    private static readonly string[] Symbols = ["SPY", "QQQ", "IWM"];
    private readonly PersistentDedupLedger _ledger;

    private SavePointPipeline(EventPipeline pipeline, JsonlStorageSink sink, PersistentDedupLedger ledger)
    {
        Pipeline = pipeline;
        Sink = sink;
        _ledger = ledger;
    }

    public EventPipeline Pipeline { get; }

    public JsonlStorageSink Sink { get; }

    public static async Task<SavePointPipeline> OpenAsync(string root, TimeSpan interval)
    {
        var options = new StorageOptions { RootPath = Path.Combine(root, "data") };
        // A small buffer leaves some of a window in the files and the rest in memory at a kill.
        var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options), new JsonlBatchOptions { BatchSize = 40 });
        var ledger = new PersistentDedupLedger(Path.Combine(root, "dedup"));
        await ledger.InitializeAsync().ConfigureAwait(false);
        var pipeline = new EventPipeline(
            sink,
            EventPipelinePolicy.DurableStreaming,
            batchSize: 500,
            wal: new WriteAheadLog(Path.Combine(root, "wal")),
            dedupLedger: ledger,
            savePointInterval: interval);
        await pipeline.RecoverAsync().ConfigureAwait(false);
        return new SavePointPipeline(pipeline, sink, ledger);
    }

    public static MarketEvent Event(long sequence)
    {
        var at = new DateTimeOffset(2026, 1, 15, 15, 0, 0, TimeSpan.Zero).AddMilliseconds(sequence);
        var symbol = Symbols[sequence % Symbols.Length];
        return MarketEvent.Trade(at, symbol,
            new Trade(at, symbol, 500m + (sequence % 100 / 100m), 10, AggressorSide.Buy, sequence, "TEST", "XNAS"), "TEST", sequence);
    }

    public async ValueTask DisposeAsync()
    {
        await Pipeline.DisposeAsync().ConfigureAwait(false);
        await _ledger.DisposeAsync().ConfigureAwait(false);
    }
}

internal static partial class Program
{
    // args: root, ready file, first sequence, event count (0 = until killed), save-point interval (ms)
    private static async Task<int> RunSavePointPipelineUntilKilledAsync(IReadOnlyList<string> args)
    {
        RequireArgumentCount(args, 6);
        var first = long.Parse(args[3], CultureInfo.InvariantCulture);
        var count = long.Parse(args[4], CultureInfo.InvariantCulture);
        var interval = TimeSpan.FromMilliseconds(ParsePositiveInt(args[5], "interval"));

        await using var live = await SavePointPipeline.OpenAsync(args[1], interval).ConfigureAwait(false);
        var signalled = false;
        for (var i = first; count == 0 || i < first + count; i++)
        {
            await live.Pipeline.PublishAsync(SavePointPipeline.Event(i)).ConfigureAwait(false);
            if (count != 0 || i % 200 != 0)
                continue;

            await Task.Delay(1).ConfigureAwait(false);
            // The kill timer starts here, so it always interrupts a pipeline that is storing events.
            if (!signalled && live.Pipeline.ConsumedCount > 0)
            {
                signalled = true;
                await File.WriteAllTextAsync(args[2], "ingesting").ConfigureAwait(false);
            }
        }

        while (live.Sink.EventsBuffered + live.Sink.EventsWritten < count)
            await Task.Delay(10).ConfigureAwait(false);
        await File.WriteAllTextAsync(args[2], "accepted").ConfigureAwait(false);
        await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
        return 0;
    }
}
