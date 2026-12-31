using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Meridian.Storage.Replay;
using Meridian.Testing;

namespace Meridian.Tests.Backfill;

/// <summary>
/// Regression coverage for queued-backfill defects: job progress mutated by parallel request
/// workers without synchronization, the quadratic <c>GapsFilled</c> count, and daily bars being
/// fetched and stored under a non-daily granularity.
/// </summary>
public sealed class BackfillJobProgressAndGranularityTests
{
    private static readonly DateOnly RangeStart = new(2026, 1, 5);   // Monday
    private static readonly DateOnly RangeEnd = new(2026, 3, 27);    // Friday, 12 full weeks later
    private const int WeekdaysInRange = 60;
    private const int RequestsPerSymbol = 12;

    [Fact]
    public async Task UpdateJobProgressAsync_ParallelRequestCompletions_KeepsEveryCountAndCompletesOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var artifacts = TestArtifactDirectory.Create(nameof(
            UpdateJobProgressAsync_ParallelRequestCompletions_KeepsEveryCountAndCompletesOnce));
        using var rateLimits = new ProviderRateLimitTracker();
        using var queue = new BackfillRequestQueue(rateLimits);
        using var manager = CreateManager(artifacts.RootPath, queue);
        var symbols = Enumerable.Range(0, 64).Select(i => $"SYM{i:D2}").ToArray();
        var providers = new[] { "alpha", "beta", "gamma" };
        var terminalTransitions = 0;
        manager.OnJobStatusChanged += (job, _) =>
        {
            if (job.IsComplete)
                Interlocked.Increment(ref terminalTransitions);
        };

        var job = await manager.CreateJobAsync(
            "parallel-progress", symbols, RangeStart, RangeEnd,
            options: WeeklyBatchFullBackfill(), ct: timeout.Token);
        await manager.StartJobAsync(job.JobId, timeout.Token);
        var requests = await queue.GetJobRequestsAsync(job.JobId, timeout.Token);
        requests.Should().HaveCount(symbols.Length * RequestsPerSymbol);

        for (var index = 0; index < requests.Count; index++)
        {
            requests[index].Status = BackfillRequestStatus.Completed;
            requests[index].AssignedProvider = providers[index % providers.Length];
            requests[index].BarsRetrieved = 5;
        }

        // Every request worker reports completion at once, as MaxConcurrentRequests > 1 allows.
        using var start = new ManualResetEventSlim(false);
        var updates = requests
            .Select(request => Task.Run(async () =>
            {
                start.Wait(timeout.Token);
                await manager.UpdateJobProgressAsync(request, timeout.Token);
            }, timeout.Token))
            .ToArray();
        start.Set();
        await Task.WhenAll(updates);

        var stats = job.Statistics;
        stats.SuccessfulRequests.Should().Be(requests.Count);
        stats.TotalRequestsMade.Should().Be(requests.Count);
        stats.FailedRequests.Should().Be(0);
        stats.TotalBarsRetrieved.Should().Be(requests.Count * 5L);
        stats.RequestsByProvider.Values.Sum().Should().Be(requests.Count);
        stats.BarsByProvider.Values.Sum().Should().Be(requests.Count * 5);
        stats.GapsFilled.Should().Be(symbols.Length * WeekdaysInRange);
        job.SymbolProgress.Values.Should().OnlyContain(progress =>
            progress.Status == SymbolBackfillStatus.Completed &&
            progress.CompletedRequests == RequestsPerSymbol &&
            progress.FilledDates.Count == WeekdaysInRange);
        job.Status.Should().Be(BackfillJobStatus.Completed);
        terminalTransitions.Should().Be(1, "only one worker performs the terminal transition");
    }

    [Fact]
    public async Task UpdateJobProgressAsync_MultipleChunksPerSymbol_CountsEachFilledDateOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var artifacts = TestArtifactDirectory.Create(nameof(
            UpdateJobProgressAsync_MultipleChunksPerSymbol_CountsEachFilledDateOnce));
        using var rateLimits = new ProviderRateLimitTracker();
        using var queue = new BackfillRequestQueue(rateLimits);
        using var manager = CreateManager(artifacts.RootPath, queue);
        var job = await manager.CreateJobAsync(
            "gaps-filled", ["SPY"], RangeStart, RangeEnd,
            options: WeeklyBatchFullBackfill(), ct: timeout.Token);
        await manager.StartJobAsync(job.JobId, timeout.Token);
        var requests = await queue.GetJobRequestsAsync(job.JobId, timeout.Token);
        requests.Should().HaveCount(RequestsPerSymbol);

        foreach (var request in requests)
        {
            request.Status = BackfillRequestStatus.Completed;
            await manager.UpdateJobProgressAsync(request, timeout.Token);
        }

        // The previous code added the symbol's running FilledDates.Count per request:
        // 5 + 10 + ... + 60 = 390 for these twelve weekly chunks instead of 60.
        job.Statistics.GapsFilled.Should().Be(WeekdaysInRange);
    }

    [Theory]
    [InlineData(DataGranularity.Minute1)]
    [InlineData(DataGranularity.Hour1)]
    [InlineData(DataGranularity.Weekly)]
    public async Task Worker_NonDailyGranularity_FailsRequestWithoutFetchingOrWritingDailyBars(
        DataGranularity granularity)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var artifacts = TestArtifactDirectory.Create(
            $"{nameof(Worker_NonDailyGranularity_FailsRequestWithoutFetchingOrWritingDailyBars)}_{granularity}");
        var provider = new DailyBarProvider();
        var services = CreateServices(artifacts.RootPath, provider);
        var request = CreateRequest(provider.Name, granularity);

        try
        {
            await services.RequestQueue.EnqueueAsync(request, timeout.Token);
            services.Worker.Start();
            await WaitForTerminalStatusAsync(request, timeout.Token);
            await services.Worker.StopAsync(timeout.Token);

            request.Status.Should().Be(BackfillRequestStatus.Failed);
            request.ErrorMessage.Should().Contain("only supports daily bars");
            provider.FetchCount.Should().Be(0, "daily bars must not be fetched for another granularity");
            Directory.EnumerateFiles(artifacts.RootPath, "*.jsonl", SearchOption.AllDirectories)
                .Should().BeEmpty("daily bars must not be stored under a non-daily file prefix");
        }
        finally
        {
            services.Dispose();
        }
    }

    [Fact]
    public async Task Worker_DailyGranularity_StillFetchesAndWritesDailyBarFiles()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var artifacts = TestArtifactDirectory.Create(nameof(
            Worker_DailyGranularity_StillFetchesAndWritesDailyBarFiles));
        var provider = new DailyBarProvider();
        var services = CreateServices(artifacts.RootPath, provider);
        var request = CreateRequest(provider.Name, DataGranularity.Daily);

        try
        {
            await services.RequestQueue.EnqueueAsync(request, timeout.Token);
            services.Worker.Start();
            await WaitForTerminalStatusAsync(request, timeout.Token);
            await services.Worker.StopAsync(timeout.Token);

            request.Status.Should().Be(BackfillRequestStatus.Completed);
            provider.FetchCount.Should().Be(1);
            Directory.EnumerateFiles(artifacts.RootPath, "*.jsonl", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .Should().BeEquivalentTo("bar_daily_2026-07-01.jsonl", "bar_daily_2026-07-02.jsonl");
        }
        finally
        {
            services.Dispose();
        }
    }

    [Fact]
    public async Task Worker_CompletedRefreshRetainsFridayAndDisclosesTheOpenMondayOnDisk()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var artifacts = TestArtifactDirectory.Create(nameof(
            Worker_CompletedRefreshRetainsFridayAndDisclosesTheOpenMondayOnDisk));
        var provider = new DailyBarProvider { LastDayOpen = true };
        var friday = new DateOnly(2026, 7, 10);
        var monday = friday.AddDays(3);
        await using var services = CreateServices(artifacts.RootPath, provider, persist: true);
        var complete = new TaskCompletionSource<BackfillJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.JobManager.OnJobStatusChanged += (job, _) =>
        {
            if (job.IsComplete)
                complete.TrySetResult(job);
        };
        var scheduled = await services.JobManager.CreateJobAsync("open day", ["SPY"], friday, monday,
            options: WeeklyBatchFullBackfill(), preferredProviders: [provider.Name], ct: timeout.Token);
        await services.JobManager.StartJobAsync(scheduled.JobId, timeout.Token);
        services.StartWorker();
        var job = await complete.Task.WaitAsync(timeout.Token);
        await services.Worker.StopAsync(timeout.Token);
        job.Statistics.GapsFilled.Should().Be(1);
        job.SymbolProgress["SPY"].FilledDates.Should().Equal(friday);
        job.SymbolProgress["SPY"].OpenSessions.Should().Equal(monday);
        job.StatusReason.Should().Contain("open daily sessions");
        var persisted = Directory.EnumerateFiles(artifacts.RootPath, job.JobId + ".json", SearchOption.AllDirectories).Single();
        var restored = System.Text.Json.JsonSerializer.Deserialize<BackfillJob>(await File.ReadAllTextAsync(persisted, timeout.Token));
        restored!.SymbolProgress["SPY"].OpenSessions.Should().Equal(monday);
        restored.StatusReason.Should().Be(job.StatusReason);

        var received = new List<MarketEvent>();
        await foreach (var row in new JsonlReplayer(artifacts.RootPath).ReadEventsAsync(timeout.Token))
            received.Add(row);
        received.Should().HaveCount(2);
        var chosen = await HistoricalBarVersions.SelectAsync(received, new SeriesDownloads(artifacts.RootPath), timeout.Token);
        ((HistoricalBar)chosen.Should().ContainSingle().Which.Payload).SessionDate.Should().Be(friday);
    }

    [Fact]
    public async Task Worker_OpenDayIsStoredButStaysMissingUntilTheWriterAppendsAClosedBar()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var artifacts = TestArtifactDirectory.Create(nameof(
            Worker_OpenDayIsStoredButStaysMissingUntilTheWriterAppendsAClosedBar));
        var provider = new DailyBarProvider { LastDayOpen = true };
        using var services = CreateServices(artifacts.RootPath, provider);
        var request = CreateRequest(provider.Name, DataGranularity.Daily);
        await services.RequestQueue.EnqueueAsync(request, timeout.Token);
        services.Worker.Start();
        await WaitForTerminalStatusAsync(request, timeout.Token);
        await services.Worker.StopAsync(timeout.Token);

        request.Status.Should().Be(BackfillRequestStatus.Completed);
        request.BarsRetrieved.Should().Be(2);
        request.RetainedSessions.Should().Equal(request.FromDate);
        var gap = new DataGapAnalyzer(artifacts.RootPath);
        (await gap.AnalyzeSymbolGapsAsync("SPY", request.FromDate, request.ToDate, DataGranularity.Daily))
            .GapDates.Should().Equal(request.ToDate);
        var writer = new JsonlBackfillBarWriter(artifacts.RootPath);
        var closed = await new DailyBarProvider().GetDailyBarsAsync("SPY", request.ToDate, request.ToDate, timeout.Token);
        var path = await writer.WriteAsync(DataGranularity.Daily, closed, provider.Name, timeout.Token);
        File.ReadLines(path).Should().HaveCount(2);
        gap.ClearCache();
        (await gap.AnalyzeSymbolGapsAsync("SPY", request.FromDate, request.ToDate, DataGranularity.Daily))
            .HasGaps.Should().BeFalse();
    }

    [Fact]
    public async Task GapAnalyzer_PricesAndOpenObservationsMayBeInSeparatePartitions()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GapAnalyzer_PricesAndOpenObservationsMayBeInSeparatePartitions));
        var root = artifacts.RootPath;
        var day = new DateOnly(2026, 12, 15);
        var old = new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);
        var bar = AdjustedDay(day, 25);
        var open = bar with { AggregateWindow = bar.AggregateWindow! with { IsPartial = true } };
        async Task SeparateAsync(string folder, HistoricalBar observation, DateTimeOffset when)
        {
            var writer = new JsonlBackfillBarWriter(Path.Combine(root, folder), new FixedTime(when));
            await writer.WriteAsync(DataGranularity.Daily, [observation], "alpaca");
        }
        Task<SymbolDataInventory> Inventory() => new DataGapAnalyzer(root).GetSymbolInventoryAsync("SPY");
        await SeparateAsync("z", bar, old);
        await SeparateAsync("a", open, old.AddHours(1));
        (await Inventory()).DailyBarDates.Should().NotContain(day);
        const string noPrice = """
            {"sessionDate":"2026-12-15","symbol":"SPY","source":"alpaca","aggregateWindow":{"session":"daily","feed":"iex"}}
            """;
        await File.WriteAllTextAsync(Path.Combine(root, "SPY_bar_2026-12-15.jsonl"), noPrice);
        (await Inventory()).DailyBarDates.Should().NotContain(day);
        await SeparateAsync("b", bar, old.AddDays(1));
        (await Inventory()).DailyBarDates.Should().Contain(day);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GapAnalyzer_TornTailAfterAnOpenRevisionNeverRevivesAnOlderPrice(bool openFirst)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GapAnalyzer_TornTailAfterAnOpenRevisionNeverRevivesAnOlderPrice));
        var root = artifacts.RootPath;
        var day = new DateOnly(2026, 12, 15);
        var start = UsEquityTradeDate.CalendarStartUtc(day);
        var bar = AdjustedDay(day, 25);
        var open = bar with { AggregateWindow = bar.AggregateWindow! with { IsPartial = true } };
        foreach (var part in new[] { "a", "z" })
        {
            var partial = (part == "a") == openFirst;
            var writer = new JsonlBackfillBarWriter(Path.Combine(root, part), new FixedTime(start.AddHours(partial ? 11 : 10)));
            var file = await writer.WriteAsync(DataGranularity.Daily, [partial ? open : bar], "alpaca");
            if (partial)
                await File.AppendAllTextAsync(file, "{");
        }
        var scanner = new DataGapAnalyzer(root);
        (await scanner.GetSymbolInventoryAsync("SPY")).DailyBarDates.Should().NotContain(day);
        await scanner.RefreshInventoryCacheAsync();
        (await scanner.GetSymbolInventoryAsync("SPY")).DailyBarDates.Should().NotContain(day);
    }

    [Fact]
    public async Task GapAnalyzer_OpeningRevisionRequiresALaterCloseFromTheSameFeed()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GapAnalyzer_OpeningRevisionRequiresALaterCloseFromTheSameFeed));
        var day = new DateOnly(2026, 12, 15);
        var writer = new JsonlBackfillBarWriter(artifacts.RootPath);
        var bar = AdjustedDay(day, 25);
        var open = bar with { AggregateWindow = bar.AggregateWindow! with { IsPartial = true } };
        var other = bar with { AggregateWindow = bar.AggregateWindow! with { Feed = "sip" } };
        Task<SymbolDataInventory> Inventory() => new DataGapAnalyzer(artifacts.RootPath).GetSymbolInventoryAsync("SPY");

        var path = await writer.WriteAsync(DataGranularity.Daily, [bar], "alpaca");
        (await Inventory()).DailyBarDates.Should().Contain(day);
        await writer.WriteAsync(DataGranularity.Daily, [open], "alpaca");
        await File.AppendAllTextAsync(path, "{}\n");
        (await Inventory()).DailyBarDates.Should().NotContain(day);
        await writer.WriteAsync(DataGranularity.Daily, [other], "alpaca");
        (await Inventory()).DailyBarDates.Should().NotContain(day);
        await writer.WriteAsync(DataGranularity.Daily, [bar], "alpaca");
        (await Inventory()).DailyBarDates.Should().Contain(day);
    }

    [Theory]
    [InlineData(true, true, false, 25)]
    [InlineData(true, false, false, 50)]
    [InlineData(true, true, true, 50)]
    [InlineData(false, true, false, 50)]
    [InlineData(false, false, false, 50)]
    [InlineData(false, true, true, 50)]
    public async Task Worker_OnlyAConfirmedClosedDownloadCanReplaceEarlierAdjustedPrices(
        bool thanksgiving, bool hasCalendar, bool open, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var artifacts = TestArtifactDirectory.Create(nameof(Worker_OnlyAConfirmedClosedDownloadCanReplaceEarlierAdjustedPrices));
        var root = artifacts.RootPath;
        // The Thanksgiving request covers every weekday through its Saturday receipt.
        // The Christmas request ends Monday and leaves Tuesday unrequested.
        var first = thanksgiving ? new DateOnly(2026, 11, 25) : new DateOnly(2026, 12, 24);
        var last = first.AddDays(thanksgiving ? 2 : 4);
        var at = UsEquityTradeDate.CalendarStartUtc(last.AddDays(1)).AddMinutes(5);
        var original = new JsonlBackfillBarWriter(root, new FixedTime(at.AddDays(-1)));
        foreach (var date in new[] { first, last })
            await original.WriteAsync(DataGranularity.Daily, [AdjustedDay(date, 50)], "alpaca", timeout.Token);

        var provider = new DailyBarProvider { Adjusted = true, LastDayOpen = open, Holiday = first.AddDays(1) };
        var factory = new BackfillServiceFactory(new AtomicFileWriterAdapter(),
            path => new JsonlBackfillBarWriter(path, new FixedTime(at)))
        {
            ResolveSessionsAsync = hasCalendar
                ? (_, _, _, _) => Task.FromResult<Meridian.Contracts.Backfill.HistoricalSessionSchedule?>(
                    new("XNYS", [first, last]))
                : null
        };
        await using var services = factory.CreateServices(new AppConfig(DataRoot: root),
            new BackfillConfig(EnableSymbolResolution: false, EnableRateLimitRotation: false,
                Jobs: new BackfillJobsConfig(MaxConcurrentRequests: 1, MaxConcurrentPerProvider: 1)),
            root, [provider]);
        var finished = new TaskCompletionSource<BackfillJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.JobManager.OnJobStatusChanged += (job, _) =>
        {
            if (job.IsComplete)
                finished.TrySetResult(job);
        };
        var scheduled = await services.JobManager.CreateJobAsync("adjusted", ["SPY"], first, last,
            options: WeeklyBatchFullBackfill(), preferredProviders: [provider.Name], ct: timeout.Token);
        scheduled.StartedAt = at.AddMinutes(-1);
        await services.JobManager.StartJobAsync(scheduled.JobId, timeout.Token);
        services.StartWorker();
        var completed = await finished.Task.WaitAsync(timeout.Token);
        await services.Worker.StopAsync(timeout.Token);
        completed.Status.Should().Be(BackfillJobStatus.Completed);
        var rows = new List<MarketEvent>();
        await foreach (var item in new JsonlReplayer(root).ReadEventsAsync(timeout.Token))
            rows.Add(item);
        rows.Should().HaveCount(4);
        var chosen = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(root, at), timeout.Token);
        chosen.Select(item => ((HistoricalBar)item.Payload).Close).Should().Equal(expected, expected);
    }

    [Theory]
    [InlineData(true, 25)]
    [InlineData(false, 50)]
    public async Task MultipartRefresh_CannotRepriceDuringARestartOrMixAnUnadjustedTail(bool adjustedTail, int finalPrice)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(MultipartRefresh_CannotRepriceDuringARestartOrMixAnUnadjustedTail));
        var root = artifacts.RootPath;
        var thursday = new DateOnly(2026, 12, 17);
        var friday = thursday.AddDays(1);
        var start = UsEquityTradeDate.CalendarStartUtc(friday).AddHours(10);
        var afterFirst = start.AddMinutes(1);
        var afterBoth = start.AddDays(1);
        var old = new JsonlBackfillBarWriter(root, new FixedTime(start.AddHours(-1)));
        foreach (var day in new[] { thursday, friday })
            await old.WriteAsync(DataGranularity.Daily, [AdjustedDay(day, 50)], "alpaca");

        async Task Part(DateOnly day, HistoricalBar bar, DateTimeOffset received)
        {
            var writer = new JsonlBackfillBarWriter(root, new FixedTime(received));
            await writer.WriteAsync(DataGranularity.Daily, [bar], "alpaca");
            await writer.RecordDailyWindowsAsync("worker", day, day, thursday, friday, start, [bar], "alpaca");
        }

        async Task<decimal[]> Prices(SeriesDownloads reader, DateTimeOffset cutoff)
        {
            var rows = new List<MarketEvent>();
            await foreach (var item in new JsonlReplayer(root).ReadEventsAsync())
                if (item.ReceivedAtUtc <= cutoff && item.Payload is HistoricalBar { IsAdjusted: true })
                    rows.Add(item);
            var chosen = await HistoricalBarVersions.SelectAsync(rows, reader);
            return chosen.Select(static item => ((HistoricalBar)item.Payload).Close).ToArray();
        }

        await Part(thursday, AdjustedDay(thursday, 25), afterFirst);
        var snapshot = await new SeriesDownloads(root, afterFirst).SnapshotAsync(["SPY"], thursday, friday, default);
        (await Prices(new SeriesDownloads(root, afterFirst), afterFirst)).Should().Equal(50m, 50m);
        var last = AdjustedDay(friday, 25);
        var raw = new HistoricalBar("SPY", friday, 25, 25, 25, 25, 100, "alpaca",
            IsAdjusted: false, PriceBasis: HistoricalPriceBasis.Raw)
        { AggregateWindow = last.AggregateWindow };
        await Part(friday, adjustedTail ? last : raw, afterBoth);
        (await Prices(new SeriesDownloads(root, afterBoth), afterBoth)).Should().Equal(finalPrice, finalPrice);
        (await Prices(new SeriesDownloads(root, afterFirst), afterFirst)).Should().Equal(50m, 50m);
        (await Prices(new SeriesDownloads(root, afterFirst, snapshot), afterFirst)).Should().Equal(50m, 50m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlierDownloadWithALaterPrice_ProtectsTheScaleEvenWhenTheSealEndsOnMonday(bool hasManifest)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(EarlierDownloadWithALaterPrice_ProtectsTheScaleEvenWhenTheSealEndsOnMonday));
        var root = artifacts.RootPath;
        var monday = new DateOnly(2026, 12, 14);
        var tuesday = monday.AddDays(1);
        var now = UsEquityTradeDate.CalendarStartUtc(tuesday).AddHours(10);
        var first = now.AddMinutes(-5);
        var old = new JsonlBackfillBarWriter(root, new FixedTime(first));
        var original = new[] { AdjustedDay(monday, 50), AdjustedDay(tuesday, 50) };
        foreach (var bar in original)
            await old.WriteAsync(DataGranularity.Daily, [bar], "alpaca");
        if (hasManifest)
            await old.RecordDownloadAsync("legacy", monday, tuesday, original, "alpaca");
        var revision = AdjustedDay(monday, 25);
        var next = new JsonlBackfillBarWriter(root, new FixedTime(now));
        await next.WriteAsync(DataGranularity.Daily, [revision], "alpaca");
        await next.RecordDailyWindowsAsync("short", monday, monday, monday, monday, now, [revision], "alpaca");
        var rows = new List<MarketEvent>();
        await foreach (var item in new JsonlReplayer(root).ReadEventsAsync())
            rows.Add(item);
        var reader = new SeriesDownloads(root, now);
        var chosen = await HistoricalBarVersions.SelectAsync(rows, reader);
        chosen.Select(item => ((HistoricalBar)item.Payload).Close).Should().Equal(50m, 50m);

        var snapshot = await reader.SnapshotAsync(["SPY"], monday, monday, default);
        var sealedReader = new SeriesDownloads(root, now, snapshot);
        var slice = rows.Where(item => ((HistoricalBar)item.Payload).SessionDate == monday).ToArray();
        var retained = await HistoricalBarVersions.SelectAsync(slice, sealedReader);
        retained.Should().ContainSingle();
        ((HistoricalBar)retained.Single().Payload).Close.Should().Be(50m);
    }

    [Theory]
    [InlineData(true, 0, 0, true)]
    [InlineData(false, 0, 0, true)]
    [InlineData(false, 2, 2, true)]
    [InlineData(true, 2, 2, true)]
    [InlineData(false, 2, 0, true)]
    [InlineData(true, 2, 0, true)]
    [InlineData(false, 3, 0, false)]
    [InlineData(true, 3, 0, false)]
    public async Task PendingWorkerRepricing_GapFillCannotSpliceScales(
        bool markerFirst, int originalTail, int retryTail, bool complete)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(PendingWorkerRepricing_GapFillCannotSpliceScales));
        var root = artifacts.RootPath;
        var thursday = new DateOnly(2026, 12, 17);
        var friday = thursday.AddDays(1);
        var now = UsEquityTradeDate.CalendarStartUtc(friday).AddHours(11);
        var old = new JsonlBackfillBarWriter(root, new FixedTime(now.AddHours(-1)));
        await old.WriteAsync(DataGranularity.Daily, [AdjustedDay(thursday, 50)], "alpaca");
        var next = new JsonlBackfillBarWriter(root, new FixedTime(now));
        var first = AdjustedDay(thursday, 25);
        var second = AdjustedDay(friday, 26);
        var open = second with { AggregateWindow = second.AggregateWindow! with { IsPartial = true } };
        foreach (var bar in markerFirst ? new[] { open, first } : new[] { first, open })
        {
            await next.WriteAsync(DataGranularity.Daily, [bar], "alpaca");
            await next.RecordDailyWindowsAsync("parts", bar.SessionDate, bar.SessionDate,
                thursday, friday.AddDays(originalTail), now.AddMinutes(-5), [bar], "alpaca");
        }
        var gapOnly = new JsonlBackfillBarWriter(root, new FixedTime(now.AddDays(1)));
        await gapOnly.WriteAsync(DataGranularity.Daily, [second], "alpaca");
        var rows = new List<MarketEvent>();
        await foreach (var item in new JsonlReplayer(root).ReadEventsAsync())
            rows.Add(item);
        rows.Should().HaveCount(4);
        var cutoff = now.AddDays(1);
        var chosen = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(root, cutoff));
        chosen.Select(item => ((HistoricalBar)item.Payload).Close).Should().Equal(50m);
        var snapshot = await new SeriesDownloads(root, cutoff).SnapshotAsync(["SPY"], thursday, friday, default);
        var completed = new JsonlBackfillBarWriter(root, new FixedTime(cutoff.AddMinutes(1)));
        var outcome = await completed.RecordDailyWindowsAsync("both", thursday, friday, thursday,
            friday.AddDays(retryTail), cutoff, [first, second], "alpaca");
        outcome.Should().Be(complete ? DailyRefreshOutcome.Recorded : DailyRefreshOutcome.FullRefreshRequired);
        var final = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(root));
        final.Select(item => ((HistoricalBar)item.Payload).Close).Should().Equal(complete ? [25m, 26m] : [50m]);
        completed.HasPendingAdjustment("SPY", friday, (_, _, _) => true).Should().Be(!complete);
        var pinned = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(root, cutoff, snapshot));
        pinned.Select(item => ((HistoricalBar)item.Payload).Close).Should().Equal(50m);
    }

    [Fact]
    public async Task PendingAdjustment_FindsTheFirstPriceAcrossMoreThan512DailyPartitions()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(PendingAdjustment_FindsTheFirstPriceAcrossMoreThan512DailyPartitions));
        var root = artifacts.RootPath;
        var monday = new DateOnly(2026, 12, 14);
        var tuesday = monday.AddDays(1);
        var now = UsEquityTradeDate.CalendarStartUtc(tuesday).AddHours(9);
        var original = new JsonlBackfillBarWriter(root, new FixedTime(now.AddHours(-1)));
        var sessions = Enumerable.Range(0, 800).Select(i => monday.AddDays(-i))
            .Where(static date => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Take(513).ToArray();
        foreach (var date in sessions)
            await original.WriteAsync(DataGranularity.Daily, [AdjustedDay(date, 50)], "alpaca");

        var writer = new JsonlBackfillBarWriter(root, new FixedTime(now));
        var first = AdjustedDay(monday, 25);
        var last = AdjustedDay(tuesday, 26);
        var open = last with { AggregateWindow = last.AggregateWindow! with { IsPartial = true } };
        await writer.WriteAsync(DataGranularity.Daily, [first], "alpaca");
        await writer.WriteAsync(DataGranularity.Daily, [open], "alpaca");
        var outcome = await writer.RecordDailyWindowsAsync("parts", monday, tuesday, monday, tuesday,
            now.AddMinutes(-1), [first, open], "alpaca");
        outcome.Should().Be(DailyRefreshOutcome.FullRefreshRequired);
        var scope = new SeriesDownloads(root).PendingRefresh("SPY", tuesday, _ => true);
        scope.Should().Be(new DailyRefreshScope(sessions[^1], tuesday));

        // Keep interactive alignment bounded separately from the local price check.
        var archive = new Meridian.Storage.Store.JsonlMarketDataStore(root);
        var options = new Meridian.Storage.StorageOptions { RootPath = root };
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in archive.ReadAlignmentEventsAsync(new HashSet<string> { "SPY" },
                new HashSet<Meridian.Contracts.Domain.Enums.MarketEventType> { Meridian.Contracts.Domain.Enums.MarketEventType.HistoricalBar },
                options, DateTimeOffset.MinValue, now))
            {
            }
        });
        error.Message.Should().Contain("file limit");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CompetingCloseDuringASlowRefresh_CannotSupplyTheNewScaleBeforeAnOpenReply(int delayMinutes)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompetingCloseDuringASlowRefresh_CannotSupplyTheNewScaleBeforeAnOpenReply));
        var root = artifacts.RootPath;
        var thursday = new DateOnly(2026, 12, 17);
        var friday = thursday.AddDays(1);
        var midnight = UsEquityTradeDate.CalendarStartUtc(friday.AddDays(1));
        var started = midnight.AddMinutes(-1);
        var old = new JsonlBackfillBarWriter(root, new FixedTime(started.AddHours(-1)));
        await old.WriteAsync(DataGranularity.Daily, [AdjustedDay(thursday, 50)], "alpaca");
        var first = AdjustedDay(thursday, 25);
        var second = AdjustedDay(friday, 26);
        var gap = new JsonlBackfillBarWriter(root, new FixedTime(midnight.AddMinutes(delayMinutes)));
        await gap.WriteAsync(DataGranularity.Daily, [second], "alpaca");
        var open = second with { AggregateWindow = second.AggregateWindow! with { IsPartial = true } };
        var slow = new JsonlBackfillBarWriter(root, new FixedTime(midnight.AddMinutes(2)));
        await slow.WriteAsync(DataGranularity.Daily, [first], "alpaca");
        await slow.WriteAsync(DataGranularity.Daily, [open], "alpaca");
        await slow.RecordDailyWindowsAsync("slow", thursday, friday, thursday, friday, started, [first, open], "alpaca");
        var rows = new List<MarketEvent>();
        await foreach (var row in new JsonlReplayer(root).ReadEventsAsync())
            rows.Add(row);
        var current = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(root));
        current.Select(row => ((HistoricalBar)row.Payload).Close).Should().Equal(50m);
        var complete = new JsonlBackfillBarWriter(root, new FixedTime(midnight.AddMinutes(4)));
        await complete.RecordDailyWindowsAsync("replacement", thursday, friday, thursday, friday,
            midnight.AddMinutes(3), [first, second], "alpaca");
        var repriced = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(root));
        repriced.Select(row => ((HistoricalBar)row.Payload).Close).Should().Equal(25m, 26m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_RefusedClosedReplacementReportsThatPricesStillNeedAFullRefresh(bool pendingOverlap)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var artifacts = TestArtifactDirectory.Create(nameof(Worker_RefusedClosedReplacementReportsThatPricesStillNeedAFullRefresh));
        var root = artifacts.RootPath;
        var monday = new DateOnly(2026, 12, 14);
        var tuesday = monday.AddDays(1);
        var now = UsEquityTradeDate.CalendarStartUtc(tuesday).AddHours(11);
        var original = new JsonlBackfillBarWriter(root, new FixedTime(now.AddHours(-1)));
        foreach (var date in pendingOverlap ? new[] { monday } : new[] { monday, tuesday })
            await original.WriteAsync(DataGranularity.Daily, [AdjustedDay(date, 50)], "alpaca", timeout.Token);

        if (pendingOverlap)
        {
            var pending = new JsonlBackfillBarWriter(root, new FixedTime(now));
            var first = AdjustedDay(monday, 25);
            var last = AdjustedDay(tuesday, 25);
            var open = last with { AggregateWindow = last.AggregateWindow! with { IsPartial = true } };
            await pending.WriteAsync(DataGranularity.Daily, [first], "alpaca", timeout.Token);
            await pending.WriteAsync(DataGranularity.Daily, [open], "alpaca", timeout.Token);
            await pending.RecordDailyWindowsAsync("unconfirmed", monday, tuesday, monday, tuesday,
                now.AddMinutes(-15), [first, open], "alpaca", timeout.Token);
            now = now.AddDays(1);
        }

        var provider = new DailyBarProvider { Adjusted = true };
        var factory = new BackfillServiceFactory(new AtomicFileWriterAdapter(),
            path => new JsonlBackfillBarWriter(path, new FixedTime(now)));
        await using var services = factory.CreateServices(new AppConfig(DataRoot: root),
            new BackfillConfig(EnableSymbolResolution: false, EnableRateLimitRotation: false,
                Jobs: new BackfillJobsConfig(MaxConcurrentRequests: 1, MaxConcurrentPerProvider: 1, PersistJobs: true)),
            root, [provider]);
        var finished = new TaskCompletionSource<BackfillJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.JobManager.OnJobStatusChanged += (job, _) =>
        {
            if (job.IsComplete)
                finished.TrySetResult(job);
        };
        var day = pendingOverlap ? tuesday : monday;
        var scheduled = await services.JobManager.CreateJobAsync("adjusted", ["SPY"], day, day,
            options: WeeklyBatchFullBackfill(), preferredProviders: [provider.Name], ct: timeout.Token);
        scheduled.StartedAt = now.AddMinutes(-1);
        await services.JobManager.StartJobAsync(scheduled.JobId, timeout.Token);
        services.StartWorker();
        var completed = await finished.Task.WaitAsync(timeout.Token);
        await services.Worker.StopAsync(timeout.Token);
        completed.StatusReason.Should().Contain("full daily refresh");
        completed.SymbolProgress["SPY"].RequiresFullDailyRefresh.Should().BeTrue();
        provider.FetchCount.Should().Be(1);
        var rows = new List<MarketEvent>();
        await foreach (var item in new JsonlReplayer(root).ReadEventsAsync(timeout.Token))
            rows.Add(item);
        var chosen = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(root, now), timeout.Token);
        chosen.Select(item => ((HistoricalBar)item.Payload).Close).Should()
            .Equal(pendingOverlap ? new[] { 50m } : new[] { 50m, 50m });
    }

    [Theory]
    [InlineData("iex", "all", true, true)]
    [InlineData("sip", "all", true, false)]
    [InlineData("iex", "raw", true, false)]
    [InlineData("iex", "all", false, false)]
    public async Task Worker_OnlyRefusesAGapJobWhenItsActualSeriesNeedsAWholeAdjustment(
        string feed, string adjustment, bool hasEarlierPrices, bool mustRefresh)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Worker_OnlyRefusesAGapJobWhenItsActualSeriesNeedsAWholeAdjustment));
        var root = artifacts.RootPath;
        var thursday = new DateOnly(2026, 12, 17);
        var friday = thursday.AddDays(1);
        var now = UsEquityTradeDate.CalendarStartUtc(friday).AddHours(10);
        if (hasEarlierPrices)
            await new JsonlBackfillBarWriter(root, new FixedTime(now.AddHours(-1)))
                .WriteAsync(DataGranularity.Daily, [AdjustedDay(thursday, 50)], "alpaca");
        var writer = new JsonlBackfillBarWriter(root, new FixedTime(now));
        var first = AdjustedDay(thursday, 25);
        var last = AdjustedDay(friday, 26);
        var open = last with { AggregateWindow = last.AggregateWindow! with { IsPartial = true } };
        await writer.WriteAsync(DataGranularity.Daily, [first], "alpaca");
        await writer.WriteAsync(DataGranularity.Daily, [open], "alpaca");
        await writer.RecordDailyWindowsAsync("refresh", thursday, friday, thursday, friday, now, [first, open], "alpaca");

        using var handler = new Meridian.Tests.TestHelpers.StubHttpMessageHandler(
            _ => throw new InvalidOperationException("Planning must not send an HTTP request."));
        using var http = new HttpClient(handler);
        using var provider = new Meridian.Infrastructure.Adapters.Alpaca.AlpacaHistoricalDataProvider(
            "fixture", "fixture", feed, adjustment, httpClient: http);
        await using var services = CreateServices(root, provider, persist: true);
        var job = await services.JobManager.CreateJobAsync("gap", ["SPY"], friday, friday,
            options: new BackfillJobOptions { FillGapsOnly = true }, preferredProviders: [provider.Name]);
        if (mustRefresh)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                services.JobManager.StartJobAsync(job.JobId));
            error.Message.Should().Contain("full daily refresh");
            job.Status.Should().Be(BackfillJobStatus.Failed);
            job.StatusReason.Should().Be(error.Message);
            var complete = new JsonlBackfillBarWriter(root, new FixedTime(now.AddDays(1)));
            await complete.WriteAsync(DataGranularity.Daily, [last], "alpaca");
            await complete.RecordDailyWindowsAsync("all", thursday, friday, thursday, friday,
                now.AddMinutes(1), [first, last], "alpaca");
            var next = await services.JobManager.CreateJobAsync("checked", ["SPY"], friday, friday,
                options: new BackfillJobOptions(), preferredProviders: [provider.Name]);
            await services.JobManager.StartJobAsync(next.JobId);
            next.Status.Should().NotBe(BackfillJobStatus.Failed);
        }
        else
        {
            await services.JobManager.StartJobAsync(job.JobId);
            job.Status.Should().NotBe(BackfillJobStatus.Failed);
        }
        handler.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData(-2, 2, 2, 25)]
    [InlineData(-2, 2, 3, 50)]
    [InlineData(-3, 2, 2, 50)]
    [InlineData(-2, 3, 2, 50)]
    [InlineData(-3, 2, 3, 50)]
    [InlineData(-2, 3, 3, 50)]
    public async Task MultipartScope_SkipsWeekendsButNeverAssumesAWeekdayWasExcluded(
        int leading, int trailing, int receivedAfter, int expected)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(MultipartScope_SkipsWeekendsButNeverAssumesAWeekdayWasExcluded));
        var root = artifacts.RootPath;
        var monday = new DateOnly(2026, 12, 14);
        var friday = monday.AddDays(4);
        var now = UsEquityTradeDate.CalendarStartUtc(friday.AddDays(receivedAfter)).AddMinutes(1);
        var old = new JsonlBackfillBarWriter(root, new FixedTime(now.AddHours(-1)));
        var next = new JsonlBackfillBarWriter(root, new FixedTime(now));
        var week = Enumerable.Range(0, 5).Select(i => AdjustedDay(monday.AddDays(i), 25)).ToArray();
        foreach (var bar in week)
        {
            await old.WriteAsync(DataGranularity.Daily, [AdjustedDay(bar.SessionDate, 50)], "alpaca");
            await next.WriteAsync(DataGranularity.Daily, [bar], "alpaca");
        }
        await next.RecordDailyWindowsAsync("worker", monday, friday, monday.AddDays(leading), friday.AddDays(trailing),
            now.AddMinutes(-1), week, "alpaca");
        var rows = new List<MarketEvent>();
        await foreach (var item in new JsonlReplayer(root).ReadEventsAsync())
            rows.Add(item);
        var chosen = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(root, now));
        chosen.Should().HaveCount(5);
        chosen.Select(item => ((HistoricalBar)item.Payload).Close).Should().OnlyContain(price => price == expected);
    }

    private sealed class FixedTime(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }

    private static HistoricalBar AdjustedDay(DateOnly date, decimal price) =>
        new("SPY", date, price, price, price, price, 100, "alpaca", IsAdjusted: true,
            PriceBasis: HistoricalPriceBasis.FullyAdjusted)
        {
            AggregateWindow = new(UsEquityTradeDate.CalendarStartUtc(date), "1Day", TimeSpan.FromDays(1), "daily", false)
            { Feed = "iex" }
        };

    [Fact]
    public async Task GapAnalyzer_FifteenMinuteBarFiles_AreNotCountedAsFiveMinuteCoverage()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(
            GapAnalyzer_FifteenMinuteBarFiles_AreNotCountedAsFiveMinuteCoverage));
        var session = new DateOnly(2026, 7, 1);
        var writer = new JsonlBackfillBarWriter(artifacts.RootPath);
        await writer.WriteAsync(
            DataGranularity.Minute15,
            [new HistoricalBar("SPY", session, 100, 105, 99, 103, 500, "alpaca", 1)],
            "composite");
        var analyzer = new DataGapAnalyzer(artifacts.RootPath);

        var fifteenMinute = await analyzer.AnalyzeSymbolGapsAsync("SPY", session, session, DataGranularity.Minute15);
        var fiveMinute = await analyzer.AnalyzeSymbolGapsAsync("SPY", session, session, DataGranularity.Minute5);

        // "bar_15min" contains "5min"; the classifier used to test the shorter token first.
        fifteenMinute.HasGaps.Should().BeFalse();
        fiveMinute.GapDates.Should().Equal(session);
    }

    private static BackfillJobOptions WeeklyBatchFullBackfill()
        => new() { SkipExistingData = false, FillGapsOnly = false, BatchSizeDays = 5 };

    private static BackfillJobManager CreateManager(string dataRoot, BackfillRequestQueue queue)
        => new(
            new DataGapAnalyzer(dataRoot),
            queue,
            Path.Combine(dataRoot, "_jobs"),
            // Persistence still serializes the live job; only the disk write is skipped.
            static (_, _, _) => Task.CompletedTask);

    private static BackfillServices CreateServices(string dataRoot, IHistoricalDataProvider provider, bool persist = false)
        => new BackfillServiceFactory(new AtomicFileWriterAdapter(), root => new JsonlBackfillBarWriter(root))
            .CreateServices(
                new AppConfig(DataRoot: dataRoot),
                new BackfillConfig(
                    EnableSymbolResolution: false,
                    EnableRateLimitRotation: false,
                    Jobs: new BackfillJobsConfig(
                        PersistJobs: persist,
                        MaxConcurrentRequests: 1,
                        MaxConcurrentPerProvider: 1,
                        WorkerErrorRetryDelayMs: 10)),
                dataRoot,
                [provider]);

    private static BackfillRequest CreateRequest(string providerName, DataGranularity granularity)
        => new()
        {
            JobId = "granularity-scenario",
            Symbol = "SPY",
            FromDate = new DateOnly(2026, 7, 1),
            ToDate = new DateOnly(2026, 7, 2),
            Granularity = granularity,
            PreferredProviders = [providerName],
            MaxRetries = 0
        };

    private static async Task WaitForTerminalStatusAsync(BackfillRequest request, CancellationToken ct)
    {
        while (request.Status is not (BackfillRequestStatus.Completed or BackfillRequestStatus.Failed))
            await Task.Delay(10, ct);
    }

    private sealed class DailyBarProvider : IHistoricalDataProvider
    {
        public bool LastDayOpen { get; init; }
        public bool Adjusted { get; init; }
        public DateOnly? Holiday { get; init; }

        private int _fetchCount;

        public string Name => Adjusted ? "alpaca" : "daily-only";
        public string DisplayName => "Daily-only historical provider";
        public string Description => "Returns one daily bar per requested weekday.";
        public int FetchCount => Volatile.Read(ref _fetchCount);

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
            string symbol,
            DateOnly? from,
            DateOnly? to,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _fetchCount);
            var bars = new List<HistoricalBar>();
            for (var date = from!.Value; date <= to!.Value; date = date.AddDays(1))
            {
                if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || date == Holiday)
                    continue;
                var bar = Adjusted ? AdjustedDay(date, 25) :
                    new HistoricalBar(symbol, date, 100, 105, 99, 103, 500, Name, bars.Count + 1);
                if (LastDayOpen && date == to)
                    bar = bar with
                    {
                        AggregateWindow = new(UsEquityTradeDate.CalendarStartUtc(date), "1Day",
                            TimeSpan.FromDays(1), "daily", false)
                        { IsPartial = true, Feed = bar.AggregateWindow?.Feed }
                    };
                bars.Add(bar);
            }

            return Task.FromResult<IReadOnlyList<HistoricalBar>>(bars);
        }

        public void Dispose()
        {
        }
    }
}
