using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;
using Meridian.Storage.Sinks;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class DeferredCompressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-deferred-gzip-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData("Archival", false, false)]
    [InlineData("LowLatency", null, false)]
    public void ConfiguredCompressValue_WinsOverTheProfile(string? profile, bool? compress, bool expected)
    {
        var options = new StorageConfig(Profile: profile).ToStorageOptions(_root, compress);

        options.Compress.Should().Be(expected);
        options.CompressWhenClosed.Should().Be(expected);
        StorageProfilePresets.CreateFromProfile(profile, _root, compress).Compress.Should().Be(expected);
        new JsonlStoragePolicy(options).GetPath(Trade(1, DateTimeOffset.UtcNow)).Should().EndWith(".jsonl");
    }

    [Fact]
    public async Task OpenPeriodStaysPlain_ClosedPeriodIsCompressed_AndALateEventJoinsTheArchive()
    {
        var options = new StorageConfig().ToStorageOptions(_root, null);
        var policy = new JsonlStoragePolicy(options);
        var closed = new DateTimeOffset(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
        var open = DateTimeOffset.UtcNow;
        await using (var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.Default))
        {
            for (var i = 1; i <= 20; i++)
            {
                await sink.AppendAsync(Trade(i, closed.AddSeconds(i)));
                await sink.AppendAsync(Trade(i, open));
            }
        }

        var result = await new FileMaintenanceService(options).CompressAsync(new FileCompressionOptions(
            BackupBeforeCompression: false, OnlyClosedPeriods: true, RequireDatedPeriod: true));

        result.Errors.Should().BeEmpty();
        var closedPath = policy.GetPath(Trade(1, closed));
        var openPath = policy.GetPath(Trade(1, open));
        File.Exists(closedPath + ".gz").Should().BeTrue();
        File.Exists(closedPath).Should().BeFalse();
        File.Exists(openPath).Should().BeTrue();
        File.Exists(openPath + ".gz").Should().BeFalse();

        await using (var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.Default))
            await sink.AppendAsync(Trade(21, closed.AddMinutes(5)));

        var sequences = new List<long>();
        await foreach (var evt in new JsonlReplayer(Path.GetDirectoryName(closedPath)!).ReadEventsAsync())
        {
            if (evt.Timestamp < open.AddDays(-1))
                sequences.Add(evt.Sequence);
        }

        sequences.Order().Should().Equal(Enumerable.Range(1, 21).Select(i => (long)i));
    }

    [Fact]
    public async Task FileWithoutADateInItsPath_IsNeverTreatedAsClosed()
    {
        var options = new StorageConfig(DatePartition: "None").ToStorageOptions(_root, null);
        var policy = new JsonlStoragePolicy(options);
        await using (var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.Default))
            await sink.AppendAsync(Trade(1, DateTimeOffset.UtcNow.AddDays(-30)));

        var result = await new FileMaintenanceService(options).CompressAsync(new FileCompressionOptions(
            BackupBeforeCompression: false, RequireDatedPeriod: true));

        result.FilesCompressed.Should().Be(0);
        result.Deferred.Should().ContainSingle();
    }

    [Fact]
    public async Task TwoLiveSinksAndABarWriterOnOnePlainFile_KeepEveryRow()
    {
        var options = new StorageOptions { RootPath = _root, FilePrefix = BackfillBarFiles.Prefix(DataGranularity.Daily) };
        var policy = new JsonlStoragePolicy(options);
        var batching = new JsonlBatchOptions { BatchSize = 100_000, FlushInterval = TimeSpan.FromHours(1) };
        var day = new DateOnly(2026, 11, 2);
        // Each bar has its own values: the bar writer skips a repeat of the values it stored last.
        HistoricalBar Bar(int sequence) => new("SPY", day, 1m, 2m, 0.5m, 1.5m, sequence, "TEST", sequence);
        MarketEvent Event(int sequence) => MarketEvent.HistoricalBar(Bar(sequence).ToTimestampUtc(), "SPY", Bar(sequence), "TEST", sequence);
        await using (var first = new JsonlStorageSink(options, policy, batching))
        await using (var second = new JsonlStorageSink(options, policy, batching))
        {
            var bars = new JsonlBackfillBarWriter(_root);
            for (var round = 0; round < 40; round++)
            {
                await first.AppendAsync(Event(round * 3 + 1));
                await second.AppendAsync(Event(round * 3 + 2));
                await Task.WhenAll(
                    Task.Run(() => first.FlushAsync()),
                    Task.Run(() => second.FlushAsync()),
                    Task.Run(() => bars.WriteAsync(DataGranularity.Daily, [Bar(round * 3 + 3)], "TEST")));
            }
        }

        policy.GetPath(Event(1)).Should().Be(new JsonlBackfillBarWriter(_root).GetPath(DataGranularity.Daily, Bar(1), "TEST"),
            "the test needs all three writers on one file");
        var stored = File.ReadAllLines(policy.GetPath(Event(1)))
            .Select(line => JsonSerializer.Deserialize(line, MarketDataJsonContext.Default.MarketEvent)!.Sequence);
        stored.Order().Should().Equal(Enumerable.Range(1, 120).Select(i => (long)i));
    }

    [Fact]
    public async Task AutomaticPass_TakesOnlyFilesTheSinkWrote_EvenAfterARestart()
    {
        var options = new StorageConfig().ToStorageOptions(_root, null);
        var policy = new JsonlStoragePolicy(options);
        var closed = new DateTimeOffset(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
        var record = Path.Combine(_root, "_wal", "sink-checkpoint.json");
        var offered = new List<string>();
        Func<IReadOnlyList<string>, CancellationToken, Task> compress = (files, _) =>
        {
            offered.AddRange(files);
            return Task.CompletedTask;
        };
        var foreign = Path.Combine(_root, "SPY", "HistoricalBar", "2026-11-02.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        await File.WriteAllTextAsync(foreign, "{}\n");
        await using (var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.Default, null, null, record, compress))
        {
            await sink.AppendAsync(Trade(1, closed));
            await sink.FlushAsync();
        }

        await using (var restarted = new JsonlStorageSink(options, policy, JsonlBatchOptions.Default, null, null, record, compress))
            await restarted.CompressOwnClosedFilesAsync(CancellationToken.None);

        offered.Should().Equal(Path.GetFullPath(policy.GetPath(Trade(1, closed))));
    }

    [Fact]
    public async Task Archive_KeepsTheAgeOfTheDataItReplaces()
    {
        var options = new StorageConfig().ToStorageOptions(_root, null);
        var policy = new JsonlStoragePolicy(options);
        var evt = Trade(1, new DateTimeOffset(2026, 11, 2, 15, 0, 0, TimeSpan.Zero));
        await using (var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.Default))
            await sink.AppendAsync(evt);
        var written = new DateTime(2026, 11, 2, 21, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(policy.GetPath(evt), written);

        (await new FileMaintenanceService(options).CompressAsync(new FileCompressionOptions(BackupBeforeCompression: false)))
            .Errors.Should().BeEmpty();

        File.GetLastWriteTimeUtc(policy.GetPath(evt) + ".gz").Should().Be(written);
    }

    private static MarketEvent Trade(long sequence, DateTimeOffset at) => MarketEvent.Trade(at, "SPY",
        new Trade(at, "SPY", 500m, 10, AggressorSide.Buy, sequence, "S", "XNAS"), source: "TEST", seq: sequence);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
