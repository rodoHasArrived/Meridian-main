using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Events;
using Meridian.Storage;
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

    private static MarketEvent Trade(long sequence, DateTimeOffset at) => MarketEvent.Trade(at, "SPY",
        new Trade(at, "SPY", 500m, 10, AggressorSide.Buy, sequence, "S", "XNAS"), source: "TEST", seq: sequence);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
