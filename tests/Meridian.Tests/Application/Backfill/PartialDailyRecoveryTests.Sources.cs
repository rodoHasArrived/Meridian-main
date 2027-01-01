using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Finnhub;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.ProviderSdk;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Meridian.Tests.TestHelpers;
using Xunit;
using AppBackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

public sealed partial class PartialDailyRecoveryTests
{
    [Theory]
    [InlineData(true, false, 15)]
    [InlineData(false, true, 15)]
    [InlineData(false, false, 18)]
    public async Task RawSip_ReloadsCoveredDatesOnlyWhenAnAdjustedAlternativeCanServe(
        bool pinAlpaca, bool excludePolygon, int expectedThrough)
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("No acquisition during planning."));
        using var http = new HttpClient(handler);
        using var alpaca = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "raw", httpClient: http);
        using var polygon = new PolygonHistoricalDataProvider("sample", http);
        var policy = new HistoricalSourcePolicy { Use = "research", PinnedSources = pinAlpaca ? [" ALPACA "] : null };
        using var route = new SourcePolicyHistoricalDataProvider("composite", [alpaca, polygon], policy,
            excludePolygon ? [new("polygon", ["display"])] : null);
        var request = new AppBackfillRequest(route.Name, ["AAPL"], Day(14), Day(18), ResumeFromCheckpoint: true)
        { SourcePolicy = policy };
        var store = new BackfillStatusStore(_root.FullName);
        var prior = HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(route).Last();
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, route.Name, prior,
            [new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(15), 2)], [alpaca.Name])]);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, route.Name,
            HistoricalAcquisitionEvidence.DailyCheckpointFeed(route),
            [new BackfillCoverageUpdate("AAPL", [new(Day(16), Day(18), 3)], [alpaca.Name])]);

        var plan = new BackfillResumeCoverage(request, route, store).ForSymbol("AAPL");
        plan.Ranges.Should().ContainSingle().Which.Should().Be(((DateOnly?)Day(14), (DateOnly?)Day(expectedThrough)));
        handler.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OpenSipAdjustment_CannotInvalidateACoveredPolicyThatExcludesAlpaca(bool pinPolygon, bool excludeAlpaca)
    {
        await SeedOpenSipAdjustmentAsync();
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("No acquisition during planning."));
        using var http = new HttpClient(handler);
        using var alpaca = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "all", httpClient: http);
        using var polygon = new PolygonHistoricalDataProvider("sample", http);
        var policy = new HistoricalSourcePolicy { Use = "research", PinnedSources = pinPolygon ? ["polygon"] : null };
        using var route = new SourcePolicyHistoricalDataProvider("composite", [alpaca, polygon], policy,
            excludeAlpaca ? [new("alpaca", ["display"])] : null);
        var request = new AppBackfillRequest(route.Name, ["AAPL"], Day(14), Day(15), ResumeFromCheckpoint: true)
        { SourcePolicy = policy };
        var store = new BackfillStatusStore(_root.FullName);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, route.Name,
            HistoricalAcquisitionEvidence.DailyCheckpointFeed(route),
            [new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(15), 2)], [polygon.Name])]);

        var plan = new BackfillResumeCoverage(request, route, store).ForSymbol("AAPL");
        if (pinPolygon || excludeAlpaca)
        {
            plan.Pending.Should().BeNull();
            plan.Ranges.Should().BeEmpty();
        }
        else
        {
            plan.Pending.Should().NotBeNull();
            plan.Ranges.Should().ContainSingle().Which.Should().Be(((DateOnly?)Day(14), (DateOnly?)Day(15)));
        }
        // Current permissions affect acquisition. Only an immutable source pin can rule out SIP on a past run.
        HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(route).Should().HaveCount(pinPolygon ? 1 : 2);
        handler.CallCount.Should().Be(0);
    }

    private async Task SeedOpenSipAdjustmentAsync()
    {
        _feed = "sip";
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        _scale = 2m;
        await ReadAsync(14, 14, false, 14);
        _clock.Now = _clock.Now.AddHours(1);
        _scale = 1m;
        await ReadAsync(14, 15, false, 14, 15);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OpenSipAdjustment_WorkerChecksThePolicyUsedForAcquisition(bool pinPolygon, bool excludeAlpaca)
    {
        await SeedOpenSipAdjustmentAsync();
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("No acquisition during planning."));
        using var http = new HttpClient(handler);
        using var alpaca = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "all", httpClient: http);
        using var polygon = new PolygonHistoricalDataProvider("sample", http);
        var policy = new HistoricalSourcePolicy { Use = "research", PinnedSources = pinPolygon ? ["polygon"] : null };
        var config = new BackfillConfig(EnableSymbolResolution: false, EnableRateLimitRotation: false,
            Jobs: new BackfillJobsConfig(PersistJobs: true),
            SourceDeclarations: excludeAlpaca ? [new("alpaca", ["display"])] : null);
        var factory = new BackfillServiceFactory(new AtomicFileWriterAdapter(), path => new JsonlBackfillBarWriter(path));
        await using var services = factory.CreateServices(new AppConfig(DataRoot: _root.FullName, Backfill: config),
            config, _root.FullName, [alpaca, polygon]);
        var job = await services.JobManager.CreateJobAsync("gap", ["AAPL"], Day(14), Day(15),
            options: new BackfillJobOptions { SourcePolicy = policy, FillGapsOnly = true });
        if (pinPolygon || excludeAlpaca)
        {
            await services.JobManager.StartJobAsync(job.JobId);
            job.Status.Should().NotBe(BackfillJobStatus.Failed);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                services.JobManager.StartJobAsync(job.JobId));
            error.Message.Should().Contain("full daily refresh");
        }
        handler.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SipMigration_RespectsOtherDailySourcesWithoutCertifyingSip(bool pinFinnhub) =>
        VerifyFinnhubMigrationAsync(pinFinnhub, priorAlpaca: false);

    [Fact]
    public Task SipMigration_ExcludedAlpacaDatesDoNotExtendFinnhubHistory() =>
        VerifyFinnhubMigrationAsync(pinFinnhub: false, priorAlpaca: true);

    private async Task VerifyFinnhubMigrationAsync(bool pinFinnhub, bool priorAlpaca)
    {
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        var store = new BackfillStatusStore(_root.FullName);
        using var handler = new StubHttpMessageHandler(req =>
        {
            req.RequestUri!.Host.Should().Be("finnhub.io");
            var seconds = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    s = "ok",
                    t = new[] { seconds },
                    o = new[] { 25 },
                    h = new[] { 26 },
                    l = new[] { 24 },
                    c = new[] { 25 },
                    v = new[] { 1000 }
                }))
            };
        });
        using var http = new HttpClient(handler);
        using var alpaca = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "all", 1, 200, http);
        using var finnhub = new FinnhubHistoricalDataProvider("sample", http);
        using var composite = new CompositeHistoricalDataProvider([alpaca, finnhub], ownsProviders: false);
        using var service = new HistoricalBackfillService([composite], checkpointStore: store)
        {
            ObservationClock = _clock,
            SourceDeclarations = [new("alpaca", ["display"])]
        };
        var request = new AppBackfillRequest(composite.Name, ["AAPL"], Day(14), Day(14), ResumeFromCheckpoint: true)
        {
            SourcePolicy = new() { Use = "research", PinnedSources = pinFinnhub ? ["Finnhub"] : null }
        };
        var route = service.ResolveRunProvider(request);
        // v1 hashed both ordered members, including any that a pin excluded.
        var old = $"closed-daily-v1:{route.CoverageFeed}:623aeb0905b5ec7a107e8f0fbedcd24ba7fce205d15e378760fe616d572de39e";
        if (pinFinnhub)
            HistoricalAcquisitionEvidence.DailyCheckpointFeed(route).Should().Be(old);
        else
            HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(route).Should().Contain(old);
        var previous = priorAlpaca
            ? new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(15), 2)], [alpaca.Name])
            : new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(14), 1)], [finnhub.Name]);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, route.Name, old, [previous]);
        var options = new StorageOptions { RootPath = _root.FullName };
        await using var pipeline = new EventPipeline(new JsonlStorageSink(options, new JsonlStoragePolicy(options)),
            capacity: 1000, enablePeriodicFlush: false);

        var first = await service.RunAsync(request, pipeline);
        if (pinFinnhub)
            first.SkippedSymbols.Should().Equal("AAPL");
        else
            first.SkippedSymbols.Should().BeEmpty();
        (await service.RunAsync(request, pipeline)).SkippedSymbols.Should().Equal("AAPL");
        handler.CallCount.Should().Be(pinFinnhub ? 0 : 1);
        if (!pinFinnhub)
            (await EffectiveAsync()).Should().Equal((14, 25m));
        store.TryReadSymbolCoverage(DataGranularity.Daily, alpaca.Name, "closed-daily-v2:sip:all")
            .Should().BeNullOrEmpty();
    }

    [Theory]
    [InlineData(19, true)]
    [InlineData(22, false)]
    public async Task SipMigration_AlternativeAdjustedPricesCannotSpliceAChangedPrefix(int today, bool canReplace)
    {
        _clock.Now = new(2026, 12, 19, 5, 0, 0, TimeSpan.Zero);
        var store = new BackfillStatusStore(_root.FullName);
        var writer = new JsonlBackfillBarWriter(_root.FullName, _clock);
        for (var day = 14; day <= 18; day++)
        {
            var close = day <= 15 ? 50 : 25;
            var bar = new HistoricalBar("AAPL", Day(day), close, close + 1, close - 1, close, 1000, "finnhub",
                Day(day).DayNumber, PriceBasis: HistoricalPriceBasis.SplitAdjusted);
            await writer.WriteAsync(DataGranularity.Daily, [bar], "finnhub");
        }
        _clock.Now = new(2026, 12, today, 6, 0, 0, TimeSpan.Zero);
        using var handler = new StubHttpMessageHandler(req =>
        {
            req.RequestUri!.Host.Should().Be("finnhub.io");
            var last = long.Parse(req.RequestUri.Query.Split("&to=")[1].Split('&')[0], CultureInfo.InvariantCulture);
            var seconds = Enumerable.Range(14, DateTimeOffset.FromUnixTimeSeconds(last).Day - 13)
                .Select(day => new DateTimeOffset(2026, 12, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()).ToArray();
            int[] Fill(int value) => Enumerable.Repeat(value, seconds.Length).ToArray();
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    s = "ok",
                    t = seconds,
                    o = Fill(25),
                    h = Fill(26),
                    l = Fill(24),
                    c = Fill(25),
                    v = Fill(1000)
                }))
            };
        });
        using var http = new HttpClient(handler);
        using var alpaca = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "all", 1, 200, http);
        using var finnhub = new FinnhubHistoricalDataProvider("sample", http);
        using var composite = new CompositeHistoricalDataProvider([alpaca, finnhub], ownsProviders: false);
        using var service = new HistoricalBackfillService([composite], checkpointStore: store)
        {
            ObservationClock = _clock,
            SourceDeclarations = [new("alpaca", ["display"])]
        };
        var request = new AppBackfillRequest(composite.Name, ["AAPL"], Day(14), Day(18), ResumeFromCheckpoint: true)
        { SourcePolicy = new() { Use = "research" } };
        var route = service.ResolveRunProvider(request);
        var old = HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(route).Last();
        var current = HistoricalAcquisitionEvidence.DailyCheckpointFeed(route);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, route.Name, old,
            [new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(15), 2)], [finnhub.Name])]);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, route.Name, current,
            [new BackfillCoverageUpdate("AAPL", [new(Day(16), Day(18), 3)], [finnhub.Name])]);
        var options = new StorageOptions { RootPath = _root.FullName };
        await using var pipeline = new EventPipeline(new JsonlStorageSink(options, new JsonlStoragePolicy(options)),
            capacity: 1000, enablePeriodicFlush: false);

        var result = await service.RunAsync(request, pipeline);
        result.SkippedSymbols.Should().BeEmpty();
        var plan = new BackfillResumeCoverage(request, route, store).ForSymbol("AAPL");
        handler.CallCount.Should().Be(1);
        if (canReplace)
        {
            (await EffectiveAsync()).Should().Equal((14, 25m), (15, 25m), (16, 25m), (17, 25m), (18, 25m));
            plan.Ranges.Should().BeEmpty();
        }
        else
        {
            // A partial refresh missing a more recent weekday cannot replace adjusted history.
            plan.Ranges.Should().ContainSingle().Which.Should().Be(((DateOnly?)Day(14), (DateOnly?)Day(18)));
            result.SymbolValidationSignals.Single().Status.Should().Be("Warn");
        }
    }
}
