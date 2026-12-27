using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Pipeline;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Xunit;

namespace Meridian.Tests.Application.Pipeline;

/// <summary>
/// An unsequenced depth feed is numbered by the collector, from 1 after every restart or book reset.
/// These tests run the real collector, pipeline and persistent ledger to prove that the new books are
/// stored, while a replay of a stored book is still suppressed.
/// </summary>
public sealed class DedupBookAndIntegrityIdentityTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 24, 14, 30, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"dedup_book_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Restart_WithTheSameLedger_StoresEveryNewBook()
    {
        (await RunSessionAsync(collector => PublishBooks(collector, Start, 10))).Should().HaveCount(10);

        // The next session's collector counts from 1 again and passes the previous maximum.
        var second = await RunSessionAsync(collector => PublishBooks(collector, Start.AddMinutes(5), 15));

        second.Should().HaveCount(15);
        second.Select(snapshot => snapshot.SequenceNumber).Should().Equal(Enumerable.Range(1, 15).Select(value => (long)value));
    }

    [Fact]
    public async Task BookReset_WithinASession_StoresTheBooksAfterIt()
    {
        var stored = await RunSessionAsync(collector =>
        {
            PublishBooks(collector, Start, 10);
            collector.ResetSymbolStream("SPY");
            PublishBooks(collector, Start.AddSeconds(30), 10);
        });

        stored.Should().HaveCount(20);
    }

    [Fact]
    public async Task IntegrityFailure_StoresBothTheFailureAndTheResyncRequest()
    {
        var sink = await RunPipelineAsync(collector =>
            collector.OnDepth(Update(Start, position: 5, DepthOperation.Update, 100m)));

        sink.Events.Select(evt => evt.Payload!.GetType()).Should()
            .BeEquivalentTo([typeof(DepthIntegrityEvent), typeof(IntegrityEvent)]);
    }

    [Fact]
    public async Task BookKey_SurvivesTheWalRoundTrip_SoRecoveryStillSuppressesAStoredBook()
    {
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "keys"));
        var published = new[]
        {
            Book(Start, 7, 100.50m, 3.250m, "ARCA"),
            Book(Start, 7, 100.50m, 3.250m, null),
            Book(Start, 7, 100.50m, 3.250m, ""),
            MarketEvent.ResyncRequested(Start, "SPY", "gap", "TEST", "s", "v", 7)
        };

        await using var wal = new WriteAheadLog(Path.Combine(_root, "wal"));
        await wal.InitializeAsync();
        foreach (var evt in published)
            await wal.AppendAsync(evt, evt.Type.ToString());
        await wal.FlushAsync();

        var recovered = new List<string>();
        await foreach (var record in wal.GetUncommittedRecordsAsync())
            recovered.Add(ledger.ComputeKeyForBenchmark(record.DeserializePayload<MarketEvent>()!));

        recovered.Should().Equal(published.Select(ledger.ComputeKeyForBenchmark));
    }

    [Fact]
    public async Task BookKey_SeparatesEveryPartOfTheBook_ButNotDecimalScaleOrOffset()
    {
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "keys"));
        var baseline = Key(Book(Start, 7, 100.50m, 3m, "ARCA"));

        Key(Book(Start.ToOffset(TimeSpan.FromHours(-5)), 7, 100.5000m, 3.0m, "ARCA")).Should().Be(baseline);
        new[]
        {
            Key(Book(Start.AddTicks(1), 7, 100.50m, 3m, "ARCA")),
            Key(Book(Start, 8, 100.50m, 3m, "ARCA")),
            Key(Book(Start, 7, 100.51m, 3m, "ARCA")),
            Key(Book(Start, 7, 100.50m, 4m, "ARCA")),
            Key(Book(Start, 7, 100.50m, 3m, "NSDQ")),
            Key(Book(Start, 7, 100.50m, 3m, null)),
            Key(Book(Start, 7, 100.50m, 3m, "ARCA", side: OrderBookSide.Ask)),
            baseline
        }.Should().OnlyHaveUniqueItems();

        string Key(MarketEvent evt) => ledger.ComputeKeyForBenchmark(evt);
    }

    [Fact]
    public async Task ReplayOfOldBooks_AfterTheLedgerIsReloaded_IsStillSuppressed()
    {
        var old = Enumerable.Range(1, 5).Select(i => Book(Start.AddMilliseconds(i), i, 100m + i, 3m, null)).ToArray();
        await using (var before = new PersistentDedupLedger(Path.Combine(_root, "reload")))
        {
            await before.InitializeAsync();
            foreach (var book in old)
                (await before.IsDuplicateAsync(book, CancellationToken.None)).Should().BeFalse();
            await before.FlushAsync(CancellationToken.None);
        }

        await using var after = new PersistentDedupLedger(Path.Combine(_root, "reload"));
        await after.InitializeAsync();
        foreach (var i in Enumerable.Range(1, 5))
            (await after.IsDuplicateAsync(Book(Start.AddMinutes(1), i, 100m + i, 3m, null), CancellationToken.None)).Should().BeFalse();
        foreach (var book in old)
            (await after.IsDuplicateAsync(book, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task BookKey_OfTheWidestDeepBook_IsComputedAndStillSeesItsLastLevel()
    {
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "keys"));
        var key = Key(decimal.MaxValue);

        Key(decimal.MaxValue).Should().Be(key);
        Key(decimal.MaxValue - 1m).Should().NotBe(key);

        string Key(decimal lastSize)
        {
            var levels = Enumerable.Range(0, 500).Select(i => new OrderBookLevel(OrderBookSide.Ask, (ushort)(65_000 + i),
                7.9228162514264337593543950335m, i == 499 ? lastSize : decimal.MaxValue, "\u20ac\u20ac\u20ac\u20ac")).ToArray();
            return ledger.ComputeKeyForBenchmark(MarketEvent.L2Snapshot(Start, "SPY",
                new LOBSnapshot(Start, "SPY", levels, levels, SequenceNumber: long.MaxValue), "TEST"));
        }
    }

    private static MarketEvent Book(DateTimeOffset at, long sequence, decimal price, decimal size, string? maker,
        OrderBookSide side = OrderBookSide.Bid)
    {
        OrderBookLevel[] levels = [new(side, 0, price, size, maker)];
        var snapshot = new LOBSnapshot(at, "SPY", side == OrderBookSide.Bid ? levels : [],
            side == OrderBookSide.Ask ? levels : [], SequenceNumber: sequence, StreamId: "IB");
        return MarketEvent.L2Snapshot(at, "SPY", snapshot, "TEST");
    }

    private static void PublishBooks(MarketDepthCollector collector, DateTimeOffset from, int count)
    {
        for (var i = 0; i < count; i++)
        {
            collector.OnDepth(Update(from.AddMilliseconds(i), position: 0,
                i == 0 ? DepthOperation.Insert : DepthOperation.Update, 100m + (i * 0.01m)));
        }
    }

    private static MarketDepthUpdate Update(DateTimeOffset at, ushort position, DepthOperation operation, decimal price)
        => new(at, "SPY", position, operation, OrderBookSide.Bid, price, 5m, SequenceNumber: 0, StreamId: "IB", Source: "IB");

    private async Task<IReadOnlyList<LOBSnapshot>> RunSessionAsync(Action<MarketDepthCollector> publish)
        => (await RunPipelineAsync(publish)).Events.Select(evt => evt.Payload).OfType<LOBSnapshot>().ToArray();

    private async Task<RecordingSink> RunPipelineAsync(Action<MarketDepthCollector> publish)
    {
        var sink = new RecordingSink();
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "ledger"));
        await ledger.InitializeAsync();
        await using var pipeline = new EventPipeline(sink, EventPipelinePolicy.DurableStreaming, dedupLedger: ledger);
        publish(new MarketDepthCollector(new PipelinePublisher(pipeline), requireExplicitSubscription: false));
        await pipeline.FlushAsync();
        return sink;
    }

    private sealed class PipelinePublisher(EventPipeline pipeline) : IMarketEventPublisher
    {
        public bool TryPublish(in MarketEvent evt) => pipeline.TryPublish(in evt);
    }

    private sealed class RecordingSink : IStorageSink
    {
        public ConcurrentQueue<MarketEvent> Events { get; } = new();

        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
        {
            Events.Enqueue(evt);
            return ValueTask.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
