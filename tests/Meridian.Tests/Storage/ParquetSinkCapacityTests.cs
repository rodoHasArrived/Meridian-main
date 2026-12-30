using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Columnar;
using Meridian.Storage.Services;
using Meridian.Storage.Sinks;
using Meridian.Tests.Infrastructure;
using Parquet;
using Parquet.Schema;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class ParquetSinkCapacityTests : TempDirectoryAsyncTestBase
{
    private static readonly DateTimeOffset Timestamp = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(16)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(1_000)]
    [InlineData(10_000)]
    [InlineData(50_000)]
    public async Task SparsePath_ReservesSmallListsThatGrowCloseToTheThreshold(int threshold)
    {
        await using var sink = new ParquetStorageSink(new StorageOptions { RootPath = TestDataRoot }, Options(threshold));
        await sink.AppendAsync(TradeEvent(1));

        var buffers = (ConcurrentDictionary<string, MarketEventBuffer>)typeof(ParquetStorageSink)
            .GetField("_buffers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sink)!;
        var buffer = buffers.Values.Single();

        // Drain and restore once per backing list, as a retry would.
        for (var i = 0; i < 2; i++)
        {
            var events = buffer.DrainAll();
            var capacity = events.Should().BeOfType<List<MarketEvent>>().Subject.Capacity;
            buffer.RestoreToFront(events);
            capacity.Should().BeInRange(1, Math.Min(256, threshold));
            if (threshold <= 256)
                capacity.Should().Be(threshold);
        }

        // Fill the actual active list without triggering a sink flush at the threshold.
        var sample = TradeEvent(2);
        for (var i = 1; i < threshold; i++)
            buffer.Add(sample);
        var full = buffer.DrainAll().Should().BeOfType<List<MarketEvent>>().Subject;
        full.Count.Should().Be(threshold);
        full.Capacity.Should().BeLessThanOrEqualTo(threshold + threshold / 100);
    }

    [Fact]
    public async Task GrownBuffer_FlushesAtConfiguredCount_AndRestoresEveryEventAfterFailure()
    {
        const int threshold = 1_001;
        var attempts = 0;
        await using var sink = new ParquetStorageSink(
            new StorageOptions { RootPath = TestDataRoot }, Options(threshold),
            (path, write, ct) =>
            {
                if (++attempts == 1)
                    throw new IOException("Injected failure before publication");
                return AtomicFileWriter.WriteStreamAsync(path, write, ct);
            }, timeProvider: new FixedClock());

        for (var i = 1; i < threshold; i++)
            await sink.AppendAsync(TradeEvent(i));
        attempts.Should().Be(0);

        await sink.AppendAsync(TradeEvent(threshold));
        attempts.Should().Be(1);
        await sink.AppendAsync(TradeEvent(threshold + 1));
        attempts.Should().Be(2);
        await sink.FlushAsync();
        attempts.Should().Be(2);

        var path = Directory.GetFiles(TestDataRoot, "*" + ParquetStorageSink.PartFileExtension, SearchOption.AllDirectories).Single();
        await using var stream = File.OpenRead(path);
        await using var reader = await ParquetReader.CreateAsync(stream);
        reader.RowGroupCount.Should().Be(1);
        using var group = reader.OpenRowGroupReader(0);
        var field = reader.Schema.GetDataFields().Single(f => f.Name == "SequenceNumber");
        var column = await group.ReadColumnAsync(field);
        column.Data.Should().BeOfType<long[]>().Subject.Should()
            .Equal(Enumerable.Range(1, threshold + 1).Select(i => (long)i));
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Timestamp;
    }

    private static ParquetStorageOptions Options(int threshold) =>
        new() { BufferSize = threshold, FlushInterval = TimeSpan.FromHours(1) };

    private static MarketEvent TradeEvent(int sequence) =>
        MarketEvent.Trade(Timestamp, "SPY",
            new Trade(Timestamp, "SPY", Price: 12.34m, Size: 1, Aggressor: AggressorSide.Buy, SequenceNumber: sequence),
            seq: sequence, source: "test");
}
