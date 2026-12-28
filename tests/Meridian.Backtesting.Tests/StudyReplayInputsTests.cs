using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Backtesting.WalkForward;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// The runs of one study share one reading of the stored bars. Sharing must not change any run's
/// numbers, carry data into a later study, or let a run skip a check it makes on its own.
/// </summary>
public sealed class StudyReplayInputsTests : IDisposable
{
    private static readonly DateOnly From = new(2024, 1, 1);
    private static readonly DateOnly To = new(2024, 12, 31);
    private static readonly Dictionary<string, int> Spy = new(StringComparer.OrdinalIgnoreCase) { ["SPY"] = 0 };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-study-inputs-{Guid.NewGuid():N}");

    public StudyReplayInputsTests()
    {
        WriteBars("SPY", offset: 0m);
        WriteBars("TLT", offset: 7m);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(null)]
    [InlineData(60)]
    public async Task SharedRuns_MatchRunsThatReadTheFilesThemselves(int? warmupDays)
    {
        var inputs = new StudyReplayInputs(From, To);
        foreach (var month in new[] { 4, 6, 9 })
        {
            var from = new DateOnly(2024, month, 1);
            var request = Request(from, from.AddMonths(2)) with { WarmupFrom = warmupDays is { } days ? from.AddDays(-days) : null };

            var own = await Engine().RunAsync(request, new DipBuyer(3));
            var shared = await Engine().RunAsync(request, new DipBuyer(3), progress: null, inputs, CancellationToken.None);

            own.Fills.Should().NotBeEmpty();
            Describe(shared).Should().Be(Describe(own));
        }

        inputs.CaptureAttempts.Should().Be(2, "each symbol's folder is read once for all three windows");
    }

    [Fact]
    public async Task StrategyStudy_AttributesTheDifferenceBetweenTwoRetainedNativeReplays()
    {
        var inputs = new StudyReplayInputs(From, To);
        var request = Request(From, To);
        async Task<StrategyStudyRun> Replay(int size) => new($"size-{size}", "stored-bars", "dip-buyer-v1", "USD",
            await Engine().RunAsync(request, new DipBuyer(size), progress: null, inputs, CancellationToken.None));
        var small = await Replay(3);
        var large = await Replay(7);
        Assert.NotEmpty(large.Result.Fills);

        var report = StrategyStudy.Attribute(["order size"], [new(small, []), new(large, ["order size"])]);
        var comparison = StrategyStudy.Compare(small, [large], new(BlockLength: 7, Replications: 499));
        var difference = large.Result.Snapshots[^1].TotalEquity - small.Result.Snapshots[^1].TotalEquity;
        Assert.NotEqual(0m, difference);
        Assert.Equal(difference, Assert.Single(report.Shares).Shapley.Net);
        Assert.Equal(difference, Assert.Single(comparison.Comparisons).Change.Net);
        Assert.Equal(small.Result.Metrics.TotalCommissions - large.Result.Metrics.TotalCommissions, report.Change.Commissions);
        Assert.Equal(2, inputs.CaptureAttempts);
    }

    [Fact]
    public async Task ALaterRunOfAStudy_RecordsWhenTheStudyReadItsBars()
    {
        var inputs = new StudyReplayInputs(From, To);
        async Task<DateTimeOffset> RecordedAsync() => (await Engine().RunAsync(
            Request(From, To), new DipBuyer(3), progress: null, inputs, CancellationToken.None))
            .EngineMetadata!.InputCoverage!.DataReceivedThroughUtc!.Value;

        await RecordedAsync();
        var afterTheRead = DateTimeOffset.UtcNow;

        (await RecordedAsync()).Should().BeOnOrBefore(afterTheRead, "bars stored since then are not in the run");
    }

    [Fact]
    public async Task Batch_ReadsTheBarsOnce_AndTheNextBatchReadsRevisedBars()
    {
        var revised = false;
        Task<BatchBacktestSummary> RunAsync(bool reviseAfterFirst) => Batch().RunBatchAsync(new BatchBacktestRequest
        {
            BaseRequest = Request(From, To),
            ParameterGrid = [.. Enumerable.Range(0, 3).Select(index => new Dictionary<string, object> { ["run"] = index })],
            MaxConcurrency = 1,
            StrategyDescriptor = "dip",
            StrategyFactory = parameters =>
            {
                if (reviseAfterFirst && (int)parameters["run"] == 1)
                {
                    WriteBars("SPY", offset: 50m);
                    revised = true;
                }

                return new DipBuyer(3);
            }
        }, null!, CancellationToken.None);

        var original = Describe(await Engine().RunAsync(Request(From, To), new DipBuyer(3)));
        var during = await RunAsync(reviseAfterFirst: true);
        var after = await RunAsync(reviseAfterFirst: false);

        revised.Should().BeTrue();
        during.Runs.Select(run => Describe(run.Result!)).Should().AllBe(original);
        var current = Describe(await Engine().RunAsync(Request(From, To), new DipBuyer(3)));
        current.Should().NotBe(original);
        after.Runs.Select(run => Describe(run.Result!)).Should().AllBe(current);
    }

    [Fact]
    public async Task ConcurrentRunsWithDifferentParameters_StayIndependent()
    {
        int[] sizes = [1, 2, 3, 4, 5, 6];
        var batch = await Batch().RunBatchAsync(new BatchBacktestRequest
        {
            BaseRequest = Request(From, To),
            ParameterGrid = [.. sizes.Select(size => new Dictionary<string, object> { ["size"] = size })],
            MaxConcurrency = 4,
            StrategyDescriptor = "dip",
            StrategyFactory = parameters => new DipBuyer((int)parameters["size"])
        }, null!, CancellationToken.None);

        for (var index = 0; index < sizes.Length; index++)
        {
            var own = await Engine().RunAsync(Request(From, To), new DipBuyer(sizes[index]));
            Describe(batch.Runs[index].Result!).Should().Be(Describe(own));
        }
    }

    [Fact]
    public async Task WalkForward_TestWindowsMatchStandaloneRuns()
    {
        var report = await new WalkForwardService(NullLogger<WalkForwardService>.Instance, Batch(), _ => Engine()).RunAsync(new WalkForwardRequest
        {
            BaseRequest = Request(From, To),
            ParameterGrid = [new Dictionary<string, object> { ["size"] = 2 }, new Dictionary<string, object> { ["size"] = 5 }],
            StrategyDescriptor = "dip",
            StrategyFactory = parameters => new DipBuyer((int)parameters["size"]),
            TrainingDays = 120,
            TestDays = 60,
            WarmupDays = 30
        });

        report.Windows.Should().HaveCountGreaterThan(2);
        foreach (var window in report.Windows)
        {
            window.ErrorMessage.Should().BeNull();
            var own = await Engine().RunAsync(window.TestResult!.Request, new DipBuyer((int)window.SelectedParameters!["size"]));
            Describe(window.TestResult).Should().Be(Describe(own));
        }
    }

    [Theory]
    [InlineData("sweep")]
    [InlineData("walk-forward")]
    [InlineData("walk-forward with progress")]
    [InlineData("cost")]
    [InlineData("provider")]
    [InlineData("single")]
    public async Task BuilderStudy_ReadsTheBarsOnce(string study)
    {
        var request = new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.MeanReversionDip(), From, To,
            CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);
        static string Json<T>(T response) => JsonSerializer.Serialize(response, new JsonSerializerOptions
        {
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        });
        async Task<string> RunAsync(Func<BacktestEngine> engine)
        {
            var backtests = new StrategyBuilderBacktestService(_ => engine(), _root);
            var research = new StrategyBuilderResearchService(backtests);
            StrategyBuilderParameterRange[] ranges = [new("entry_z", [1, 2])];
            return study switch
            {
                "sweep" => Json(await research.SweepAsync(new StrategyBuilderSweepRequest(request, ranges))),
                "walk-forward" => Json(await research.WalkForwardAsync(
                    new StrategyBuilderWalkForwardRequest(request, ranges, TrainingDays: 150, TestDays: 60))),
                "walk-forward with progress" => Json(await research.WalkForwardAsync(
                    new StrategyBuilderWalkForwardRequest(request, ranges, TrainingDays: 150, TestDays: 60),
                    new Progress<StrategyBuilderStudyProgress>(), CancellationToken.None)),
                "cost" => Json(await research.CostSensitivityAsync(new StrategyBuilderCostSensitivityRequest(request))),
                "provider" => Json(await research.ProviderSensitivityAsync(new StrategyBuilderProviderSensitivityRequest(request))),
                _ => Json(await backtests.RunAsync(request))
            };
        }

        var undisturbed = await RunAsync(Engine);
        var folder = Path.Combine(_root, "SPY");
        var opened = 0;
        var disturbed = await RunAsync(() =>
        {
            // Bars the study still needed from its files would now fail the run that asked for them.
            if (Interlocked.Increment(ref opened) == FirstUnsharedRun(study))
                File.WriteAllText(Path.Combine(folder, "HistoricalBar", "bad.jsonl"), "{}\n");
            return Engine();
        });

        opened.Should().BeGreaterThanOrEqualTo(2);
        undisturbed.Should().Contain("\"Summary\":{");
        WithoutReadTimes(disturbed).Should().Be(WithoutReadTimes(undisturbed));
    }

    [Fact]
    public async Task SealedPartitions_AreSharedOnlyForTheSameContent()
    {
        var store = new FileResearchWorkingSetStore(new StorageOptions { RootPath = _root });
        async Task<IReadOnlyList<ResearchWorkingSetEntry>> SealAsync() =>
            (await store.SealAsync(new ResearchWorkingSetRequest("SPY", ["SPY"], From, To), "researcher-1")).Entries;
        var inputs = new StudyReplayInputs(From, To);

        var first = await SealAsync();
        var original = (await inputs.FindAsync(_root, Spy, From, To, first, CancellationToken.None)).Bars;
        WriteBars("SPY", offset: 1m);
        var revised = (await inputs.FindAsync(_root, Spy, From, To, await SealAsync(), CancellationToken.None)).Bars;

        original!.Read(From, To).Should().NotEqual(revised!.Read(From, To));
        (await inputs.FindAsync(_root, Spy, From, To, first, CancellationToken.None)).Bars.Should().BeSameAs(original);
    }

    [Fact]
    public async Task StoredTicks_AreReadByEachRun_WithTheSameResult()
    {
        var at = new DateTimeOffset(2024, 6, 3, 15, 0, 0, TimeSpan.Zero);
        var directory = Directory.CreateDirectory(Path.Combine(_root, "SPY", "Trade")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, "2024-06-03.jsonl"), JsonSerializer.Serialize(
            MarketEvent.Trade(at, "SPY", new Trade(at, "SPY", 91m, 10, AggressorSide.Buy, 1), "stooq"),
            MarketDataJsonContext.HighPerformanceOptions) + "\n");
        var inputs = new StudyReplayInputs(From, To);

        var own = await Engine().RunAsync(Request(From, To), new DipBuyer(3));
        for (var run = 0; run < 2; run++)
            Describe(await Engine().RunAsync(Request(From, To), new DipBuyer(3), null, inputs, CancellationToken.None)).Should().Be(Describe(own));

        inputs.CaptureAttempts.Should().Be(2, "a folder that cannot be shared is tried once, not once per run");
    }

    [Fact]
    public async Task OnceTheBarLimitIsMet_NoFurtherFolderIsTried_AndResultsDoNotChange()
    {
        var inputs = new StudyReplayInputs(From, To, maxBars: 10);

        var shared = await Engine().RunAsync(Request(From, To), new DipBuyer(3), null, inputs, CancellationToken.None);

        Describe(shared).Should().Be(Describe(await Engine().RunAsync(Request(From, To), new DipBuyer(3))));
        inputs.CaptureAttempts.Should().Be(1);
    }

    [Fact]
    public async Task WindowOutsideTheStudy_IsNotShared()
    {
        var inputs = new StudyReplayInputs(From.AddMonths(1), To);
        var root = Path.Combine(_root, "SPY");

        (await inputs.FindAsync(root, Spy, From, To, null, CancellationToken.None)).Bars.Should().BeNull();
        (await inputs.FindAsync(root, Spy, From.AddMonths(1), To, null, CancellationToken.None)).Bars.Should().NotBeNull();
    }

    [Fact]
    public async Task FailedOrCancelledRead_IsNotRemembered()
    {
        var inputs = new StudyReplayInputs(From, To);
        var root = Path.Combine(_root, "SPY");
        var bad = Path.Combine(root, "HistoricalBar", "bad.jsonl");
        await File.WriteAllTextAsync(bad, "{}\n");
        var read = () => inputs.FindAsync(root, Spy, From, To, null, CancellationToken.None).AsTask();
        await read.Should().ThrowAsync<InvalidDataException>();
        File.Delete(bad);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var stopped = () => inputs.FindAsync(root, Spy, From, To, null, cancelled.Token).AsTask();
        await stopped.Should().ThrowAsync<OperationCanceledException>();

        (await read()).Bars.Should().NotBeNull();
    }

    [Fact]
    public async Task SealedRun_WhoseDataChangedDuringTheStudy_IsStillRefused()
    {
        var store = new FileResearchWorkingSetStore(new StorageOptions { RootPath = _root });
        var manifest = await store.SealAsync(new ResearchWorkingSetRequest("SPY", ["SPY"], From, To), "researcher-1");
        var backtests = new StrategyBuilderBacktestService(_ => Engine(), _root);
        var request = new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.MeanReversionDip(), From, To,
            CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly)
        { WorkingSetId = manifest.WorkingSetId };
        var inputs = StrategyBuilderBacktestService.ShareStoredBars(request);

        var intact = await backtests.RunAsync(request, inputs, CancellationToken.None);
        WriteBars("SPY", offset: 1m);
        var changed = await backtests.RunAsync(request, inputs, CancellationToken.None);

        intact.Error.Should().BeNull();
        intact.Summary.Should().NotBeNull();
        changed.Summary.Should().BeNull();
        changed.Error.Should().Contain("no longer matches");
    }

    [Fact]
    public async Task ReplacingDaysWithIdenticalBars_ChangesNothingAndReadsNoMoreFiles()
    {
        WriteBars("SPY", offset: 0m, source: "copy");
        var request = Request(From, To) with { BarSources = ["stooq"] };
        var inputs = new StudyReplayInputs(From, To);

        var plain = await Engine().RunAsync(request, new DipBuyer(3), null, inputs, CancellationToken.None);
        var reads = inputs.CaptureAttempts;
        var view = inputs.Substituting(Replace("COPY", Enumerable.Range(0, 60).Select(From.AddDays)));
        var replaced = await Engine().RunAsync(request, new DipBuyer(3), null, view, CancellationToken.None);

        plain.Fills.Should().NotBeEmpty();
        Numbers(replaced).Should().Be(Numbers(plain));
        replaced.EngineMetadata!.InputCoverage!.SourceMix.Should().ContainSingle(row => row.Symbol == "SPY" && row.Source == "COPY" && row.Bars == 44);
        view.CaptureAttempts.Should().Be(reads);
        Describe(await Engine().RunAsync(request, new DipBuyer(3), null, inputs, CancellationToken.None)).Should().Be(Describe(plain));
    }

    [Fact]
    public async Task ReplacingADay_WithoutARestrictionToOneSource_IsRefused()
    {
        var view = new StudyReplayInputs(From, To).Substituting(Replace("COPY", [new DateOnly(2024, 3, 1)]));

        var run = () => Engine().RunAsync(Request(From, To), new DipBuyer(3), null, view, CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*restricted to one source*");
    }

    private static BarSourceSubstitution Replace(string source, IEnumerable<DateOnly> days) =>
        new(source, days.Select(day => ("SPY", day)).ToHashSet());

    // Studies start up to four runs together, and any of them may be the one that reads the files.
    // The fifth engine is opened only after one of those has finished, so the bars are held by then.
    // A provider study and a single backtest start with one run on its own.
    private static int FirstUnsharedRun(string study) => study is "single" or "provider" ? 2 : study == "sweep" ? 3 : 5;

    private BacktestEngine Engine() =>
        new(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions { RootPath = _root }));

    private BatchBacktestService Batch() => new(NullLogger<BatchBacktestService>.Instance, _ => Engine());

    private BacktestRequest Request(DateOnly from, DateOnly to) =>
        new(from, to, Symbols: ["SPY", "TLT"], DataRoot: _root, AdjustForCorporateActions: false);

    private void WriteBars(string symbol, decimal offset, string source = "stooq")
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, symbol, "HistoricalBar")).FullName;
        var lines = new List<string>();
        for (var date = From; date <= To; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            var close = 100m + offset + (date.DayNumber % 11) * 0.25m - (date.DayNumber % 13 == 0 ? 15m : 0m);
            var bar = new HistoricalBar(symbol, date, close, close + 1m, close - 1m, close, 1_000_000, source, date.DayNumber, PriceBasis: HistoricalPriceBasis.Raw);
            lines.Add(JsonSerializer.Serialize(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, source, bar.SequenceNumber), MarketDataJsonContext.HighPerformanceOptions));
        }

        File.WriteAllLines(Path.Combine(directory, source == "stooq" ? "bar_daily_2024.jsonl" : $"bar_daily_2024_{source}.jsonl"), lines);
    }

    /// <summary>Everything a run reports that does not depend on when it ran or on random identifiers.</summary>
    private static string WithoutReadTimes(string json) =>
        System.Text.RegularExpressions.Regex.Replace(json, "\"DataReceivedThroughUtc\":\"[^\"]*\"", "\"DataReceivedThroughUtc\":null");

    private static string Describe(BacktestResult result) => JsonSerializer.Serialize(new
    {
        result.TotalEventsProcessed,
        Universe = result.Universe.Order(StringComparer.Ordinal),
        Fills = result.Fills.Select(fill => new { fill.Symbol, fill.FilledQuantity, fill.FillPrice, fill.Commission, fill.FilledAt }),
        Equity = result.Snapshots.Select(day => new { day.Date, day.Cash, day.TotalEquity, day.DailyReturn }),
        // When a run read its data is not part of what it computed.
        Coverage = result.EngineMetadata?.InputCoverage is { } coverage ? coverage with { DataReceivedThroughUtc = null } : null,
        Warnings = result.EngineMetadata?.CoverageWarnings,
        Disclosures = result.BiasDisclosure?.Items,
        Journals = result.Ledger.Journal.Select(entry => entry.Lines.Select(line => new { line.Account.Name, line.Debit, line.Credit })),
        result.Metrics.FinalEquity,
        result.Metrics.TotalCommissions
    });

    /// <summary>What a run did, without the record of which source it read.</summary>
    private static string Numbers(BacktestResult result) => JsonSerializer.Serialize(new
    {
        Fills = result.Fills.Select(fill => new { fill.Symbol, fill.FilledQuantity, fill.FillPrice, fill.Commission, fill.FilledAt }),
        Equity = result.Snapshots.Select(day => new { day.Date, day.Cash, day.TotalEquity, day.DailyReturn }),
        result.Metrics.NetPnl
    });

    private sealed class DipBuyer(int size) : IBacktestStrategy
    {
        public string Name => "dip-buyer";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }

        public void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            var held = ctx.Positions.TryGetValue(bar.Symbol, out var position) ? position.Quantity : 0;
            if (bar.SessionDate.DayNumber % 13 == 0)
                ctx.PlaceMarketOrder(bar.Symbol, size);
            else if (held > 0 && bar.SessionDate.DayNumber % 5 == 0)
                ctx.PlaceMarketOrder(bar.Symbol, -held);
        }
    }
}
