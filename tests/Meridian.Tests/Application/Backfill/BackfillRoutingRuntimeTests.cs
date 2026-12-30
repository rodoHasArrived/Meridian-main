using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Pipeline;
using Meridian.Application.UI;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Core.Config;
using Meridian.Core.Exceptions;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Core.SymbolResolution;
using Meridian.Infrastructure.Contracts;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Microsoft.Extensions.DependencyInjection;
using BackfillRequest = Meridian.Application.Backfill.BackfillRequest;
using Acquisition = Meridian.ProviderSdk.HistoricalDailyBarAcquisition;
using Attestation = Meridian.ProviderSdk.HistoricalAcquisitionAttestation;
using Completeness = Meridian.ProviderSdk.HistoricalAcquisitionCompleteness;

namespace Meridian.Tests.Application.Backfill;

public sealed class BackfillRoutingRuntimeTests : IDisposable
{
    private static readonly DateOnly Date = new(2026, 7, 1);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"routing-runtime-{Guid.NewGuid():N}");

    [Fact]
    public async Task FirstPriorityEditAppliesToNextSnapshotWithoutClaimingDefaultPacingChanged()
    {
        var config = new AppConfig(DataRoot: _directory);
        var yahoo = new RecordingProvider("yahoo", _ => [Bar("yahoo")]);
        var stooq = new RecordingProvider("stooq", _ => [Bar("stooq")]);
        await using var host = await CreateHostAsync(config, yahoo, stooq);
        var runtime = host.GetRequiredService<BackfillRoutingRuntime>();
        var store = host.GetRequiredService<ConfigStore>();
        await runtime.StartAsync(CancellationToken.None);
        var before = runtime.Current!;

        await store.UpdateAsync(current => current with
        {
            Backfill = new BackfillConfig(Providers: new BackfillProvidersConfig(Stooq: new StooqConfig(Priority: 1)))
        });

        before.DefaultOrder.Select(provider => provider.ProviderId).Should().Equal("yahoo", "stooq");
        runtime.Current!.DefaultOrder.Select(provider => provider.ProviderId).Should().Equal("stooq", "yahoo");
        runtime.Current.DefaultOrder[0].Provider.Should().BeSameAs(stooq);
        store.GetChangeStatus().PendingChanges.Should().BeEmpty();
        store.GetChangeStatus().LastApply!.Entries.Should().ContainSingle(entry => entry.Kind == ConfigurationApplyKind.AppliedLive);
    }

    [Fact]
    public async Task BudgetChangeLeavesRunningOperationAloneAndDeferredApplyKeepsLastActivePolicy()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var provider = new RecordingProvider("stooq", _ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
            return [Bar("stooq")];
        });
        var config = new AppConfig(DataRoot: _directory, Backfill: new(Providers: new(Tiingo: new(Enabled: false))));
        await using var host = await CreateHostAsync(config, provider);
        var runtime = host.GetRequiredService<BackfillRoutingRuntime>();
        var store = host.GetRequiredService<ConfigStore>();
        await runtime.StartAsync(CancellationToken.None);
        using var coordinator = new BackfillCoordinator(store, host.GetRequiredService<ProviderRegistry>(),
            symbolResolver: new AliasResolver(), routingRuntime: runtime);
        var request = new BackfillRequest("stooq", ["SPY"], Date, Date);
        var running = Task.Run(() => coordinator.RunAsync(request));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await store.UpdateAsync(current => current with
            {
                Backfill = new BackfillBudgetEdit(30, 1, true).Apply(current.Backfill, "stooq")
            });
        }
        finally
        {
            release.Set();
        }
        (await running).QuotaReceipt!.Estimate.ReservedHeadroomPercent.Should().Be(0);
        (await coordinator.RunAsync(request)).QuotaReceipt!.Estimate.ReservedHeadroomPercent.Should().Be(30);
        var active = runtime.Current;
        await store.UpdateAsync(current => current with
        {
            Backfill = new BackfillBudgetEdit(80, null, false).Apply(current.Backfill, "stooq") with
            {
                Providers = new(Tiingo: new(Enabled: true))
            }
        });
        runtime.Current.Should().BeSameAs(active);
        store.Load().Backfill!.OperationalBudgets!["stooq"].ReserveHeadroomPercent.Should().Be(80);
        (await coordinator.PreviewAsync(request)).Quota.ReservedHeadroomPercent.Should().Be(30);
    }

    [Fact]
    public async Task EnablingAnUnbuiltProviderRetainsThePriorSnapshot()
    {
        var config = new AppConfig(DataRoot: _directory, Backfill: new(Providers: new(Tiingo: new(Enabled: false))));
        await using var host = await CreateHostAsync(config, new RecordingProvider("stooq", _ => [Bar("stooq")]));
        var runtime = host.GetRequiredService<BackfillRoutingRuntime>();
        var store = host.GetRequiredService<ConfigStore>();
        await runtime.StartAsync(CancellationToken.None);
        var before = runtime.Current;

        await store.UpdateAsync(current => current with
        {
            Backfill = current.Backfill! with { Providers = new(Tiingo: new(Enabled: true), Stooq: new(Priority: 1)) }
        });

        runtime.Current.Should().BeSameAs(before);
        store.GetChangeStatus().RequiresRestart.Should().BeTrue();
        store.GetChangeStatus().LastApply!.Entries.Should().OnlyContain(entry => entry.Kind == ConfigurationApplyKind.Deferred);

        await store.UpdateAsync(current => current with
        {
            Backfill = current.Backfill! with { Providers = current.Backfill.Providers! with { Tiingo = new(Enabled: false) } }
        });

        runtime.Current.Should().NotBeSameAs(before);
        runtime.Current!.DefaultOrder.Should().ContainSingle().Which.Priority.Should().Be(1);
        store.GetChangeStatus().PendingChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task PreferredRouteRecordsActualCallsAndPreservesObservedDataPrecedence()
    {
        var first = new RecordingProvider("first", _ => [Bar("first")]);
        var throttled = new RecordingProvider("throttled", _ => throw new RateLimitException("fixture throttle", "throttled", retryAfter: TimeSpan.FromMinutes(1)));
        var fictional = new RecordingProvider("synthetic", _ => [Bar("synthetic")], isSimulated: true);
        using var admission = new BackfillRoutingAdmission([first, throttled, fictional], perProvider: 1, new ProviderRateLimitHistory());
        var attempts = new List<BackfillRoutingAttempt>();
        var snapshot = new BackfillRoutingSnapshot([new(first, 1), new(throttled, 2), new(fictional, 0)],
            new BackfillConfig(EnableRateLimitRotation: false), admission, DateTimeOffset.UtcNow);
        using var provider = snapshot.CreateComposite(["synthetic", "throttled"], null, Serilog.Log.Logger, null, attempts.Add);

        var bars = await provider.GetDailyBarsAsync("SPY", Date, Date);

        bars.Should().ContainSingle(bar => bar.Source == "first");
        attempts.Select(attempt => (attempt.ProviderId, attempt.Reason, attempt.Attempted))
            .Should().Equal(("throttled", "rate-limited", true), ("first", "completed", true));
        admission.GetStatus("synthetic")!.RequestsInWindow.Should().Be(0);
        admission.GetStatus("throttled")!.RequestsInWindow.Should().Be(1);
        admission.GetStatus("first")!.RequestsInWindow.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SnapshotCompositeFollowsConfiguredCrossValidation(bool enabled)
    {
        var provider = new RecordingProvider("alternative", _ => [Bar("alternative")]);
        using var admission = new BackfillRoutingAdmission([provider], perProvider: 1);
        var snapshot = new BackfillRoutingSnapshot([new(provider, 0)], new BackfillConfig(EnableCrossValidation: enabled),
            admission, DateTimeOffset.UtcNow);
        using var route = snapshot.CreateComposite([], null, Serilog.Log.Logger, null);

        snapshot.CrossValidationEnabled.Should().Be(enabled);
        route.CrossValidates.Should().Be(enabled);
    }

    [Fact]
    public async Task CrossValidationSkipsComparisonWhenItsAdmissionSlotIsTaken()
    {
        var comparisonCalls = 0;
        var serving = new RecordingProvider("serving", _ => [Bar("serving")]);
        var comparison = new RecordingProvider("comparison", _ =>
        {
            Interlocked.Increment(ref comparisonCalls);
            return [Bar("comparison")];
        });
        using var admission = new BackfillRoutingAdmission([serving, comparison], perProvider: 1);
        var snapshot = new BackfillRoutingSnapshot([new(serving, 0), new(comparison, 1)],
            new BackfillConfig(EnableCrossValidation: true), admission, DateTimeOffset.UtcNow);
        using var route = snapshot.CreateComposite([], null, Serilog.Log.Logger, null);
        var capture = new BackfillProvenanceCapture(route, DataGranularity.Daily, symbolTimelineResolution: false);
        using var occupied = admission.TryAcquire("comparison");
        occupied.Should().NotBeNull();

        await route.GetDailyBarsAsync("SPY", Date, Date, capture, CancellationToken.None);

        var receipt = capture.Complete(BackfillProvenanceCapture.DescribeRequest(Date, Date, ["SPY"], DataGranularity.Daily, 1),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        receipt.CrossValidationResults!.Value.Should().ContainSingle()
            .Which.Status.Should().Be(Meridian.Contracts.Operations.ProviderCrossValidationStatus.ComparisonSkipped);
        comparisonCalls.Should().Be(0, "a comparison never waits for, or bypasses, a provider's admission slot");
        admission.TryAcquire("serving").Should().NotBeNull("the serving slot is released after the fetch");
    }

    [Fact]
    public async Task UnavailableFirstPreferenceWithoutFallbackFailsBeforeFetch()
    {
        var provider = new RecordingProvider("alternative", _ => [Bar("alternative")]);
        using var admission = new BackfillRoutingAdmission([provider], perProvider: 1);
        var snapshot = new BackfillRoutingSnapshot([new(provider, 0)], new BackfillConfig(EnableFallback: false),
            admission, DateTimeOffset.UtcNow);
        using var route = snapshot.CreateComposite(["missing", "alternative"], null, Serilog.Log.Logger, null);

        await Assert.ThrowsAsync<AggregateException>(() => route.GetDailyBarsAsync("SPY", Date, Date));
        admission.GetStatus("alternative")!.RequestsInWindow.Should().Be(0);
    }

    [Fact]
    public async Task WaitingVendorSlotObservesCooldownRecordedByEarlierRequest()
    {
        var throttled = new GatedProvider();
        var fallback = new RecordingProvider("fallback", _ => [Bar("fallback")]);
        using var admission = new BackfillRoutingAdmission([throttled, fallback], perProvider: 1);
        var snapshot = new BackfillRoutingSnapshot([new(throttled, 0), new(fallback, 1)],
            new BackfillConfig(), admission, DateTimeOffset.UtcNow);
        var secondAttempts = new List<BackfillRoutingAttempt>();
        using var first = snapshot.CreateComposite([], null, Serilog.Log.Logger, null);
        using var second = snapshot.CreateComposite([], null, Serilog.Log.Logger, null, secondAttempts.Add);

        var firstFetch = first.GetDailyBarsAsync("SPY", Date, Date);
        await throttled.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondFetch = second.GetDailyBarsAsync("QQQ", Date, Date);
        throttled.Release.TrySetResult();
        await Task.WhenAll(firstFetch, secondFetch).WaitAsync(TimeSpan.FromSeconds(5));

        throttled.Calls.Should().Be(1);
        secondAttempts.Should().Contain(attempt => attempt.ProviderId == throttled.Name &&
            attempt.Reason == "skipped-rate-limited" && !attempt.Attempted);
        admission.GetStatus(throttled.Name)!.RequestsInWindow.Should().Be(1);
    }

    [Fact]
    public async Task QuotaWaitRechecksCooldownBeforeRecordingAnAttempt()
    {
        var throttled = new GatedProvider();
        var fallback = new RecordingProvider("stooq", _ => [Bar("stooq")]);
        using var admission = new BackfillRoutingAdmission([throttled, fallback], perProvider: 2);
        var snapshot = new BackfillRoutingSnapshot([new(throttled, 5), new(fallback, 20)],
            new BackfillConfig(), admission, DateTimeOffset.UtcNow);
        var beforeQuota = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuota = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quotaAdmissions = new ConcurrentQueue<string>();
        var beforeThrottle = 0;

        using var observation = new HistoricalBackfillRequestScope(_ => 0, async (provider, ct) =>
        {
            if (provider == throttled && Interlocked.Increment(ref beforeThrottle) == 2)
            {
                beforeQuota.TrySetResult();
                await releaseQuota.Task.WaitAsync(ct);
            }
        }, _ => { }, _ => { }, (_, _, _) => { }, retryRateLimited: true, unmeteredFetchStarted: quotaAdmissions.Enqueue);

        using var first = snapshot.CreateComposite([], null, Serilog.Log.Logger, null);
        var attempts = new List<BackfillRoutingAttempt>();
        using var second = snapshot.CreateComposite([], null, Serilog.Log.Logger, null, attempts.Add);
        var provenance = new BackfillProvenanceCapture(second, DataGranularity.Daily, symbolTimelineResolution: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = DateTimeOffset.UtcNow;
        var firstFetch = first.GetDailyBarsAsync("SPY", Date, Date, deadline.Token);
        await throttled.Entered.Task.WaitAsync(deadline.Token);
        var secondFetch = second.GetDailyBarsAsync("QQQ", Date, Date, provenance, deadline.Token);
        await beforeQuota.Task.WaitAsync(deadline.Token);
        throttled.Release.TrySetResult();
        await firstFetch;
        releaseQuota.TrySetResult();
        await secondFetch;

        var request = BackfillProvenanceCapture.DescribeRequest(Date, Date, ["QQQ"], DataGranularity.Daily, 1);
        var receipt = provenance.Complete(request, started, DateTimeOffset.UtcNow);
        receipt.Providers.Select(provider => (provider.Priority, provider.Requests, provider.Unavailable))
            .Should().Equal((5, 0L, 1L), (20, 1L, 0L));
        quotaAdmissions.Should().Equal(throttled.Name, fallback.Name, fallback.Name);
        attempts.Select(attempt => (attempt.ProviderId, attempt.Reason, attempt.Attempted))
            .Should().Equal((throttled.Name, "skipped-rate-limited", false), (fallback.Name, "completed", true));
        admission.GetStatus(throttled.Name)!.RequestsInWindow.Should().Be(1);
    }

    [Fact]
    public async Task CoordinatorUsesLiveTenantRouteAndProtectsTheResultEvidence()
    {
        var restricted = ProviderRuntimeProvenance.Attach(new RecordingProvider("yahoo", _ => [Bar("yahoo")]),
            new TenantCredentials("owner"));
        var publicProvider = new RecordingProvider("stooq", _ => [Bar("stooq")]);
        await using var host = await CreateHostAsync(new AppConfig(DataRoot: _directory), publicProvider, restricted);
        var runtime = host.GetRequiredService<BackfillRoutingRuntime>();
        await runtime.StartAsync(CancellationToken.None);
        var store = host.GetRequiredService<ConfigStore>();
        using var coordinator = new BackfillCoordinator(store, host.GetRequiredService<ProviderRegistry>(),
            symbolResolver: new AliasResolver(), routingRuntime: runtime);

        var result = await coordinator.RunAsync(new BackfillRequest("composite", ["SPY"], Date, Date), "requester", CancellationToken.None);

        result.Success.Should().BeTrue();
        result.BarsWritten.Should().Be(1);
        result.ProviderProvenance!.FallbackChain.Should().Equal("stooq");
        result.RoutingAttempts.Should().ContainSingle(attempt => attempt.ProviderId == "stooq" && attempt.Attempted);
        result.QuotaReceipt!.ObservedProviders.Should().Equal("stooq");
        result.ForTenant("requester").RoutingAttempts.Should().BeSameAs(result.RoutingAttempts);
        result.ForTenant("owner").RoutingAttempts.Should().BeNull();
        runtime.Admission!.GetStatus(restricted.Name)!.RequestsInWindow.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduledRefresh_MissingExpectedSessionRestrictsLaterRowsEvenWithoutAnAttestation(bool tuesdayExpected)
    {
        var monday = new DateOnly(2026, 6, 29);
        var tuesday = monday.AddDays(1);
        var wednesday = monday.AddDays(2);
        HistoricalBar Bar(DateOnly session, decimal price) => new("SPY", session, price, price, price, price, 100, "alpaca",
            PriceBasis: HistoricalPriceBasis.SplitAdjusted);
        var writer = new JsonlBackfillBarWriter(_directory);
        await writer.WriteAsync(DataGranularity.Daily, [Bar(monday, 100)], "alpaca");
        if (tuesdayExpected)
            await writer.WriteAsync(DataGranularity.Daily, [Bar(tuesday, 102)], "alpaca");
        var provider = new RecordingProvider("alpaca", _ => [Bar(monday, 50), Bar(wednesday, 52)]);
        var store = new BackfillStatusStore(_directory);
        using var service = new HistoricalBackfillService([provider], checkpointStore: store)
        {
            ResolveSessionsAsync = (_, _, _, _) => Task.FromResult<HistoricalSessionSchedule?>(new("synthetic",
                tuesdayExpected ? [monday, tuesday, wednesday] : [monday, wednesday]))
        };
        var options = new StorageOptions { RootPath = _directory };
        await using (var pipeline = new EventPipeline(new JsonlStorageSink(options, new JsonlStoragePolicy(options)),
            capacity: 100, enablePeriodicFlush: false))
        {
            await service.RunAsync(new BackfillRequest("alpaca", ["SPY"], monday, wednesday), pipeline);
        }

        var recorded = await store.SeriesDownloads.SnapshotAsync(["SPY"], tuesday, wednesday, default);
        recorded.Should().ContainSingle().Which.IncompleteSinceUtc.HasValue.Should().Be(tuesdayExpected);
        var narrow = new List<MarketEvent>();
        await foreach (var item in new JsonlReplayer(_directory).ReadEventsAsync())
        {
            if (item.Payload is HistoricalBar bar && bar.SessionDate >= tuesday)
                narrow.Add(item);
        }
        narrow.Should().HaveCount(tuesdayExpected ? 2 : 1, "an unresolved acquisition still preserves every admitted row");
        var selected = await HistoricalBarVersions.SelectAsync(narrow, new SeriesDownloads(_directory));
        ((HistoricalBar)selected.Should().ContainSingle().Which.Payload).Close.Should().Be(tuesdayExpected ? 102m : 52m);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("partial")]
    [InlineData("future")]
    [InlineData("stale")]
    public async Task OpenEndedRefreshCannotCertifyDatesTheProviderNeverReturned(string quality)
    {
        var first = new DateOnly(2000, 1, 3);
        var last = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(quality == "stale" ? -30 : -1);
        HistoricalBar Bar(string symbol, DateOnly day) => new(symbol, day, 75, 76, 74, 75, 1_000, "alpaca",
            PriceBasis: HistoricalPriceBasis.SplitAdjusted);
        var provider = quality == "partial"
            ? new PartialProvider("alpaca", symbol => [Bar(symbol, first), Bar(symbol, last)])
            : new RecordingProvider("alpaca", symbol => quality == "future"
                ? [Bar(symbol, first), Bar(symbol, last), Bar(symbol, last.AddYears(1))]
                : [Bar(symbol, first), Bar(symbol, last)]);
        var store = new BackfillStatusStore(_directory);
        using var service = new HistoricalBackfillService([provider], checkpointStore: store);
        var options = new StorageOptions { RootPath = _directory };
        await using var pipeline = new EventPipeline(new JsonlStorageSink(options, new JsonlStoragePolicy(options)),
            capacity: 100, enablePeriodicFlush: false);

        var result = await service.RunAsync(new BackfillRequest("alpaca", ["SPY"], null, null), pipeline);
        result.BatchReceipts.Should().ContainSingle("the accepted rows remain available as evidence");
        var recorded = await store.SeriesDownloads.SnapshotAsync(["SPY"], DateOnly.MinValue, DateOnly.MaxValue, default);
        var part = recorded.Should().ContainSingle().Which;
        part.From.Should().Be(first);
        part.To.Should().Be(last);
        part.Rows.Should().HaveCount(2);
        part.IncompleteSinceUtc.HasValue.Should().Be(quality != "ordinary",
            "an incomplete refresh must identify its affected rows without authorizing a replacement");
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("partial")]
    [InlineData("future")]
    [InlineData("stale")]
    public async Task QueuedJobKeepsItsCapturedRouteAndRetainsTheCanonicalSymbol(string quality)
    {
        HistoricalBar Bar(string symbol, DateOnly day) => new(symbol, day, 100, 101, 99, 100, 1_000, "first",
            PriceBasis: HistoricalPriceBasis.FullyAdjusted);
        var provider = quality == "partial"
            ? new PartialProvider("first", symbol => [Bar(symbol, Date)])
            : new RecordingProvider("first", symbol => quality == "future"
                ? [Bar(symbol, Date), Bar(symbol, Date.AddYears(100))]
                : [Bar(symbol, Date)]);
        var other = new RecordingProvider("other", _ => quality == "stale" ? [] : throw new InvalidOperationException("Unexpected provider."));
        var config = new BackfillConfig(Jobs: new BackfillJobsConfig(MaxConcurrentRequests: 1));
        using var admission = new BackfillRoutingAdmission([provider, other], perProvider: 1);
        var current = new BackfillRoutingSnapshot([new(provider, 12), new(other, 1)], config, admission, DateTimeOffset.UtcNow);
        var writer = new CapturingWriter();
        var factory = new BackfillServiceFactory(new AtomicFileWriterAdapter(), _ => writer,
            symbolResolver: new AliasResolver(), captureRouting: () => current);
        await using var services = factory.CreateServices(new AppConfig(DataRoot: _directory, Backfill: config), config,
            _directory, [provider, other]);
        var complete = new TaskCompletionSource<BackfillJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.JobManager.OnJobStatusChanged += (job, _) =>
        {
            if (job.IsComplete)
                complete.TrySetResult(job);
        };
        var end = Date.AddDays(quality == "stale" ? 15 : 1);
        var scheduled = await services.JobManager.CreateJobAsync("alias", ["SPY"], Date, end,
            options: new BackfillJobOptions { SkipExistingData = false, FillGapsOnly = false }, preferredProviders: ["first"]);
        await services.JobManager.StartJobAsync(scheduled.JobId);
        current = new BackfillRoutingSnapshot([new(other, 0)], config, admission, DateTimeOffset.UtcNow);
        services.StartWorker();

        var result = await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));

        writer.Bars.Should().ContainSingle(bar => bar.Symbol == "SPY" && bar.Source == "first");
        writer.Bars.Single().PriceBasis.Should().Be(HistoricalPriceBasis.FullyAdjusted,
            "queued backfill canonicalization must preserve the serving provider's price basis");
        if (quality == "ordinary")
        {
            writer.Incomplete.Should().BeEmpty();
            writer.Downloads.Should().ContainSingle("the job fetches stored sessions again")
                .Which.Should().Match<(string Id, DateOnly From, DateOnly To, int Bars)>(row => row.Id == scheduled.JobId && row.From == Date && row.Bars == 1);
        }
        else
        {
            writer.Downloads.Should().BeEmpty("retaining a valid bar cannot certify a failed refresh");
            writer.Incomplete.Should().ContainSingle().Which.Should().Be((scheduled.JobId, "SPY", Date, end));
        }
        result.SymbolProgress["SPY"].ServedBy["first"].Should().Be(1L);
        result.SymbolProgress["SPY"].FilledDates.Should().ContainSingle().Which.Should().Be(Date);
        result.ProviderProvenance!.FallbackChain.Should().Equal(ProviderProvenanceLabels.ProviderId(provider.Name),
            ProviderProvenanceLabels.ProviderId(other.Name));
        result.ProviderProvenance.Providers[0].Priority.Should().Be(12);
        result.ProviderProvenance.Providers[0].Requests.Should().Be(1);
        if (quality != "stale")
            admission.GetStatus("other")!.RequestsInWindow.Should().Be(0);
    }

    private async Task<ServiceProvider> CreateHostAsync(AppConfig config, params IHistoricalDataProvider[] providers)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "appsettings.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(config, AppConfigJsonOptions.Write));
        return new ServiceCollection()
            .AddSingleton(new ConfigStore(path))
            .AddSingleton(new ProviderFactory(config, new NoCredentials()))
            .AddSingleton(_ =>
            {
                var registry = new ProviderRegistry();
                foreach (var provider in providers)
                    registry.Register(provider);
                return registry;
            })
            .AddSingleton<BackfillRoutingRuntime>()
            .BuildServiceProvider();
    }

    private static HistoricalBar Bar(string provider) => new("SPY", Date, 100, 101, 99, 100, 1_000, provider);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private sealed class PartialProvider(string id, Func<string, IReadOnlyList<HistoricalBar>> read)
        : RecordingProvider(id, read), IHistoricalAcquisitionEvidenceProvider
    {
        public async Task<Acquisition> AcquireDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        {
            var bars = await GetDailyBarsAsync(symbol, from, to, ct);
            return new Acquisition(bars, Attestation.Unattested(Name, bars.Count) with
            {
                Completeness = Completeness.Partial,
                RowsReceived = bars.Count + 1,
                RowsRejected = 1
            });
        }
    }

    private class RecordingProvider(string id, Func<string, IReadOnlyList<HistoricalBar>> read, bool isSimulated = false)
        : IHistoricalDataProvider
    {
        public string Name => id;
        public string DisplayName => id;
        public string Description => id;
        public bool IsSimulated => isSimulated;
        public int MaxRequestsPerWindow => 20;

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
            => Task.FromResult(read(symbol));
    }

    private sealed class NoCredentials : IProviderCredentialResolver, ICredentialContext
    {
        public ICredentialContext CreateContext(Type providerType, IReadOnlyDictionary<string, string?>? configuredValues = null)
            => this;
        public string? Get(string name) => null;
        public bool IsConfigured(string name) => false;
    }

    private sealed class TenantCredentials(string tenantId) : ICredentialContext
    {
        public string? ProvenanceTenantId => tenantId;
        public string? Get(string name) => null;
        public bool IsConfigured(string name) => false;
    }

    private sealed class GatedProvider : IHistoricalDataProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string Name => "throttled";
        public string DisplayName => Name;
        public string Description => Name;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            throw new RateLimitException("fixture throttle", Name, retryAfter: TimeSpan.FromMinutes(1));
        }
    }

    private sealed class CapturingWriter : IBackfillBarWriter
    {
        public List<HistoricalBar> Bars { get; } = [];
        public List<(string Id, DateOnly From, DateOnly To, int Bars)> Downloads { get; } = [];
        public List<(string Id, string Symbol, DateOnly From, DateOnly To)> Incomplete { get; } = [];

        public Task RecordIncompleteDownloadAsync(string downloadId, string symbol, DateOnly from, DateOnly to,
            DateTimeOffset startedAtUtc, IReadOnlyList<HistoricalBar> bars, string fallbackSource, CancellationToken ct = default)
        {
            bars.Should().ContainSingle(bar => bar.Symbol == symbol);
            Incomplete.Add((downloadId, symbol, from, to));
            return Task.CompletedTask;
        }

        public Task<string> WriteAsync(DataGranularity granularity, IReadOnlyList<HistoricalBar> bars, string fallbackSource,
            CancellationToken ct = default)
        {
            Bars.AddRange(bars);
            return Task.FromResult("captured");
        }

        public Task RecordDownloadAsync(string downloadId, DateOnly from, DateOnly to, IReadOnlyList<HistoricalBar> bars,
            string fallbackSource, CancellationToken ct = default)
        {
            Downloads.Add((downloadId, from, to, bars.Count));
            return Task.CompletedTask;
        }
    }

    private sealed class AliasResolver : ISymbolResolver
    {
        public string Name => "fixture";
        public Task<SymbolResolution?> ResolveAsync(string symbol, string? exchange = null, CancellationToken ct = default)
            => Task.FromResult<SymbolResolution?>(null);
        public Task<string?> MapSymbolAsync(string symbol, string fromProvider, string toProvider, CancellationToken ct = default)
            => Task.FromResult<string?>(symbol + ".alias");
        public Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(string query, int maxResults = 10, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SymbolSearchResult>>([]);
    }
}
