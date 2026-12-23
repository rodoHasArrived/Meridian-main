using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Pipeline;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Sinks;

namespace Meridian.ProcessTestHelper;

/// <summary>Sink that stores one sequence number per line, durable only once flushed.</summary>
public sealed class SequenceFileSink(string path, bool unavailable = false) : IStorageSink
{
    private readonly List<string> _buffered = [];

    public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
    {
        if (unavailable)
            throw new IOException("synthetic outage");
        lock (_buffered)
            _buffered.Add(evt.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return ValueTask.CompletedTask;
    }

    public Task FlushAsync(CancellationToken ct = default)
    {
        lock (_buffered)
        {
            File.AppendAllLines(path, _buffered);
            _buffered.Clear();
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Boundaries of the pipeline's persistence phases at which a test can kill it.</summary>
public enum CompositeCrashPoint
{
    /// <summary>Sinks were offered the batch (phase 3); nothing was flushed.</summary>
    AfterSinkAppend,

    /// <summary>The composite flush succeeded (phase 4); nothing was acknowledged.</summary>
    AfterSinkFlush,

    /// <summary>The WAL commit is durable (phase 6).</summary>
    AfterWalCommit
}

internal static partial class Program
{
    // args: root, ready file, crash point, event count
    private static async Task<int> RunCompositePipelineUntilKilledAsync(IReadOnlyList<string> args)
    {
        RequireArgumentCount(args, 5);
        var root = args[1];
        var crashPoint = Enum.Parse<CompositeCrashPoint>(args[3]);
        var count = ParsePositiveInt(args[4], "count");

        var composite = new CompositeSink(
            [new SequenceFileSink(Path.Combine(root, "healthy.txt")), new SequenceFileSink(Path.Combine(root, "flaky.txt"), unavailable: true)],
            maxConsecutiveFailures: 1,
            backlogDirectory: Path.Combine(root, "wal", "undelivered"));
        await using var ledger = new PersistentDedupLedger(Path.Combine(root, "dedup"));
        await ledger.InitializeAsync().ConfigureAwait(false);
        await using var pipeline = new EventPipeline(
            new CrashPointSink(composite, crashPoint, args[2]),
            EventPipelinePolicy.DurableStreaming,
            enablePeriodicFlush: false,
            wal: new WriteAheadLog(Path.Combine(root, "wal")),
            dedupLedger: ledger);
        await pipeline.RecoverAsync().ConfigureAwait(false);

        for (var i = 1; i <= count; i++)
        {
            var at = new DateTimeOffset(2026, 1, 15, 15, 0, 0, TimeSpan.Zero).AddMilliseconds(i);
            await pipeline.PublishAsync(MarketEvent.Trade(at, "SPY",
                new Trade(at, "SPY", 500m, 10, AggressorSide.Buy, i, "TEST", "XNAS"), "TEST", i)).ConfigureAwait(false);
        }

        if (crashPoint == CompositeCrashPoint.AfterWalCommit)
        {
            while (pipeline.ConsumedCount < count)
                await Task.Delay(10).ConfigureAwait(false);
            await File.WriteAllTextAsync(args[2], "committed").ConfigureAwait(false);
        }

        await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
        return 0;
    }

    private sealed class CrashPointSink(CompositeSink inner, CompositeCrashPoint crashPoint, string ready) : IRecoverableStorageSink
    {
        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default) => inner.AppendAsync(evt, ct);

        public Task RecoverAsync(CancellationToken ct = default) => inner.RecoverAsync(ct);

        public async Task FlushAsync(CancellationToken ct = default)
        {
            if (crashPoint == CompositeCrashPoint.AfterSinkAppend)
                await SignalAndHangAsync().ConfigureAwait(false);
            await inner.FlushAsync(ct).ConfigureAwait(false);
            if (crashPoint == CompositeCrashPoint.AfterSinkFlush)
                await SignalAndHangAsync().ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private async Task SignalAndHangAsync()
        {
            await File.WriteAllTextAsync(ready, crashPoint.ToString()).ConfigureAwait(false);
            await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
        }
    }
}
