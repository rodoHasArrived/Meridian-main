using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Backfill;
using Meridian.Tests.Integration;
using Xunit;
using BackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

public sealed class HistoricalBackfillSessionCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"backfill-session-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("2024-01-02T23:59:00Z", "2024-01-03T00:00:00Z")]
    [InlineData("2024-01-03T00:30:00Z", "2024-01-03T00:31:00Z")]
    [InlineData("2024-07-02T23:59:00Z", "2024-07-03T00:00:00Z")]
    public async Task RunAsync_AfterHoursBar_DoesNotCheckpointTheFollowingSession(string start, string end)
    {
        var barStart = DateTimeOffset.Parse(start);
        var session = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(
            barStart, "America/New_York").DateTime);
        var provider = new IntradayProvider(new AggregateBar("SPY", barStart, DateTimeOffset.Parse(end),
            100m, 101m, 99m, 100m, 10, Source: "test"));
        var checkpoint = new BackfillStatusStore(_root);
        var service = new HistoricalBackfillService([provider], checkpointStore: checkpoint);
        await using var pipeline = new EventPipeline(new InMemoryStorageSink(),
            capacity: 100, enablePeriodicFlush: false);
        var request = new BackfillRequest("test", ["SPY"], From: session, To: session,
            Granularity: DataGranularity.Minute1);

        var firstResult = await service.RunAsync(request, pipeline);

        firstResult.Success.Should().BeTrue();
        firstResult.BatchReceipts.Should().ContainSingle().Which.IntradayCoverage!.Status.Should().Be("Unknown");
        checkpoint.TryReadSymbolCheckpoints(DataGranularity.Minute1)!["SPY"].Should().Be(session);
        var nextSession = session.AddDays(1);
        await service.RunAsync(request with
        {
            From = nextSession,
            To = nextSession,
            ResumeFromCheckpoint = true
        }, pipeline);

        provider.RequestedFrom.Should().Contain(nextSession,
            "the following session must still be fetched when resuming");
    }

    [Theory]
    [InlineData("2025-11-28", "2025-11-28T14:30:00Z", "2025-11-28T18:00:00Z")]
    [InlineData("2025-03-07", "2025-03-07T14:30:00Z", "2025-03-07T21:00:00Z")]
    [InlineData("2025-03-10", "2025-03-10T13:30:00Z", "2025-03-10T20:00:00Z")]
    public async Task Resume_ReacquiresPartialIntradaySessionUntilEveryIntervalIsRetained(
        string date, string open, string close)
    {
        var session = DateOnly.Parse(date);
        var sessionOpen = DateTimeOffset.Parse(open);
        var sessionClose = DateTimeOffset.Parse(close);
        var bars = new List<AggregateBar>();
        for (var start = sessionOpen; start < sessionClose; start = start.AddHours(1))
        {
            var end = start.AddHours(1) < sessionClose ? start.AddHours(1) : sessionClose;
            bars.Add(new AggregateBar("SPY", start, end, 100m, 101m, 99m, 100m, 10,
                Timeframe: Meridian.Domain.Models.AggregateTimeframe.Hour, Source: "test"));
        }
        var provider = new IntradayProvider(bars[0])
        {
            HasRegularIntervals = true,
            Bars = bars.Where((_, index) => index != 1).Append(bars[0]).ToArray()
        };
        var checkpoint = new BackfillStatusStore(_root);
        await checkpoint.WriteSymbolCoverageAsync(DataGranularity.Hour1, provider.Name,
            ((IHistoricalDataProvider)provider).CoverageFeed,
            [new BackfillCoverageUpdate("SPY", [new BackfillCoverageRange(session, session, 1)], ["test"])]);
        var resolver = new Meridian.Platform.Scheduling.HistoricalSessionScheduleResolver(null);
        var service = new HistoricalBackfillService([provider], checkpointStore: checkpoint)
        {
            ResolveSessionsAsync = (_, from, to, _) => Task.FromResult<Meridian.Contracts.Backfill.HistoricalSessionSchedule?>(
                resolver.UsSessions(from, to))
        };
        await using var pipeline = new EventPipeline(new InMemoryStorageSink(), capacity: 100, enablePeriodicFlush: false);
        var request = new BackfillRequest("test", ["SPY"], From: session, To: session,
            ResumeFromCheckpoint: true, Granularity: DataGranularity.Hour1);

        var partial = await service.RunAsync(request, pipeline);
        partial.BatchReceipts.Should().ContainSingle().Which.IntradayCoverage!.Status.Should().Be("Partial");

        provider.Bars = bars;
        var repaired = await service.RunAsync(request, pipeline);
        var receipt = repaired.BatchReceipts.Should().ContainSingle().Which;
        receipt.IntradayCoverage!.Status.Should().Be("Complete");
        receipt.IntradayCoverage.CompleteSessions.Should().Equal(session);
        (await checkpoint.Batches.ReadAsync(receipt.RevisionId))!.Receipt.IntradayCoverage!.Status.Should().Be("Complete");

        await service.RunAsync(request, pipeline);
        provider.RequestedFrom.Should().Equal(session, session);
    }

    private sealed class IntradayProvider(AggregateBar bar) : IHistoricalDataProvider, IHistoricalAggregateBarProvider
    {
        public string Name => "test";
        public string DisplayName => "Test";
        public string Description => string.Empty;
        public IReadOnlyList<DataGranularity> SupportedGranularities => [DataGranularity.Minute1, DataGranularity.Hour1];
        public bool HasRegularIntervals { get; init; }
        public IReadOnlyList<AggregateBar> Bars { get; set; } = [bar];
        public bool UsesRegularSessionIntervals(DataGranularity granularity) => HasRegularIntervals;
        public List<DateOnly?> RequestedFrom { get; } = [];
        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
            string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<HistoricalBar>>([]);
        public Task<IReadOnlyList<AggregateBar>> GetAggregateBarsAsync(
            string symbol, DataGranularity granularity, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        {
            RequestedFrom.Add(from);
            return Task.FromResult(Bars);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
