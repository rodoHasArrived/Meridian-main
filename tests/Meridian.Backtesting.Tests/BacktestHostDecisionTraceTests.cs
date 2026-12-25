using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Metrics;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.WalkForward;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.RuleEvaluation;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Backtest hosts keep the decisions a tracing strategy recorded: under the run id when the run is
/// recorded in the run store, otherwise on the result they already return, bounded and marked
/// when truncated.
/// </summary>
public sealed class BacktestHostDecisionTraceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-host-traces", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Snapshot_IsNullForAStrategyThatRecordsNoDecisions_AndCopiesTheRecordsOfOneThatDoes()
    {
        StrategyDecisionTraceSnapshot.Capture(new PlainStrategy()).Should().BeNull();
        StrategyDecisionTraceSnapshot.Capture(null).Should().BeNull();

        var strategy = new TracingStrategy(decisions: 2);
        var snapshot = StrategyDecisionTraceSnapshot.Capture(strategy)!;
        snapshot.Decisions.Select(static record => record.SignalId).Should().Equal(strategy.DecisionTraces.Select(static record => record.SignalId));
        snapshot.RecordedDecisions.Should().Be(2);
        snapshot.IsTruncated.Should().BeFalse();
        snapshot.TruncationNote.Should().BeNull();
        snapshot.Decisions.Should().NotBeSameAs(strategy.DecisionTraces, "the snapshot must not change when the strategy records more");
    }

    [Fact]
    public void Snapshot_KeepsTheFirstDecisionsUpToItsCap_AndSaysHowManyWereLeftOut()
    {
        var strategy = new TracingStrategy(decisions: 5);

        var snapshot = StrategyDecisionTraceSnapshot.Capture(strategy, maxDecisions: 3)!;

        snapshot.Decisions.Should().HaveCount(3);
        snapshot.Decisions[0].SignalId.Should().Be(strategy.DecisionTraces[0].SignalId, "the oldest decisions are kept");
        snapshot.RecordedDecisions.Should().Be(5);
        snapshot.IsTruncated.Should().BeTrue();
        snapshot.TruncationNote.Should().Be("Only the first 3 of 5 recorded decisions are kept on this result.");
    }

    [Fact]
    public void Snapshot_OfASourceThatThrows_IsEmptyAndTruncated_InsteadOfFailingTheRun()
    {
        var snapshot = StrategyDecisionTraceSnapshot.Capture(new ThrowingTraceStrategy())!;

        snapshot.Decisions.Should().BeEmpty();
        snapshot.IsTruncated.Should().BeTrue();
        snapshot.TruncationNote.Should().Contain("InvalidOperationException");
    }

    [Fact]
    public async Task BatchRun_CarriesItsStrategysDecisions_IncludingARunThatFailed()
    {
        var service = new BatchBacktestService(
            NullLogger<BatchBacktestService>.Instance,
            _ => null!,
            (_, runRequest, strategy, _) =>
            {
                ((TracingStrategy)strategy).Record();
                return Convert.ToInt32(runRequest.InitialCash) == 2_000
                    ? throw new InvalidOperationException("engine failed")
                    : Task.FromResult(Result(runRequest, dailyReturns: []));
            });

        var summary = await service.RunBatchAsync(new BatchBacktestRequest
        {
            BaseRequest = Request(new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 10)),
            ParameterGrid =
            [
                new Dictionary<string, object> { [nameof(BacktestRequest.InitialCash)] = 1_000m },
                new Dictionary<string, object> { [nameof(BacktestRequest.InitialCash)] = 2_000m }
            ],
            MaxConcurrency = 1,
            StrategyDescriptor = "tracing",
            StrategyFactory = static _ => new TracingStrategy(decisions: 0)
        }, progress: null!, CancellationToken.None);

        summary.Runs[0].Result.Should().NotBeNull();
        summary.Runs[0].DecisionTrace!.Decisions.Should().ContainSingle();
        summary.Runs[1].ErrorMessage.Should().Be("engine failed");
        summary.Runs[1].DecisionTrace!.Decisions.Should().ContainSingle("a failed run keeps the decisions it took before failing");
        summary.Runs[1].DecisionTrace!.IsTruncated.Should().BeFalse();
    }

    [Fact]
    public async Task BatchRun_OfAStrategyThatRecordsNoDecisions_CarriesNoTrace()
    {
        var service = new BatchBacktestService(
            NullLogger<BatchBacktestService>.Instance,
            _ => null!,
            (_, runRequest, _, _) => Task.FromResult(Result(runRequest, dailyReturns: [])));

        var summary = await service.RunBatchAsync(new BatchBacktestRequest
        {
            BaseRequest = Request(new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 10)),
            ParameterGrid = [new Dictionary<string, object>()],
            MaxConcurrency = 1,
            StrategyDescriptor = "plain",
            StrategyFactory = static _ => new PlainStrategy()
        }, progress: null!, CancellationToken.None);

        summary.Runs.Should().ContainSingle().Which.DecisionTrace.Should().BeNull();
    }

    [Fact]
    public async Task WalkForwardWindow_CarriesTheTrainingAndOutOfSampleTraces()
    {
        var batch = new BatchBacktestService(
            NullLogger<BatchBacktestService>.Instance,
            _ => null!,
            (_, runRequest, strategy, _) =>
            {
                ((TracingStrategy)strategy).Record("TRAIN");
                return Task.FromResult(Result(runRequest, dailyReturns: [0.01]));
            });
        var service = new WalkForwardService(
            NullLogger<WalkForwardService>.Instance,
            batch,
            _ => null!,
            (_, runRequest, strategy, _) =>
            {
                ((TracingStrategy)strategy).Record("TEST");
                return Task.FromResult(Result(runRequest, dailyReturns: [0.01]));
            });

        var report = await service.RunAsync(new WalkForwardRequest
        {
            BaseRequest = Request(new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 10)),
            ParameterGrid = [new Dictionary<string, object> { ["Weight"] = 1m }],
            StrategyDescriptor = "tracing",
            StrategyFactory = static _ => new TracingStrategy(decisions: 0),
            TrainingDays = 5,
            TestDays = 5,
            Objective = WalkForwardObjective.NetPnl,
            MaxConcurrency = 1
        });

        var window = report.Windows.Should().ContainSingle().Subject;
        window.TrainDecisionTrace!.Decisions.Should().ContainSingle().Which.Input.SubjectId.Should().Be("TRAIN");
        window.TestDecisionTrace!.Decisions.Should().ContainSingle().Which.Input.SubjectId.Should().Be("TEST");
    }

    [Fact]
    public async Task WalkForwardWindow_WhoseOutOfSampleRunFails_StillCarriesTheDecisionsItTook()
    {
        var batch = new BatchBacktestService(
            NullLogger<BatchBacktestService>.Instance,
            _ => null!,
            (_, runRequest, _, _) => Task.FromResult(Result(runRequest, dailyReturns: [0.01])));
        var service = new WalkForwardService(
            NullLogger<WalkForwardService>.Instance,
            batch,
            _ => null!,
            (_, _, strategy, _) =>
            {
                ((TracingStrategy)strategy).Record("TEST");
                throw new InvalidDataException("bad bars");
            });

        var report = await service.RunAsync(new WalkForwardRequest
        {
            BaseRequest = Request(new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 10)),
            ParameterGrid = [new Dictionary<string, object> { ["Weight"] = 1m }],
            StrategyDescriptor = "tracing",
            StrategyFactory = static _ => new TracingStrategy(decisions: 0),
            TrainingDays = 5,
            TestDays = 5,
            Objective = WalkForwardObjective.NetPnl,
            MaxConcurrency = 1
        });

        var window = report.Windows.Should().ContainSingle().Subject;
        window.TestResult.Should().BeNull();
        window.ErrorMessage.Should().Be("bad bars");
        window.TestDecisionTrace!.Decisions.Should().ContainSingle();
        window.TrainDecisionTrace!.Decisions.Should().BeEmpty("the training run recorded nothing");
    }

    [Fact]
    public async Task NativeStudioRun_RecordedInTheRunStore_RetainsItsTraceUnderTheRunId()
    {
        var dataRoot = Path.Combine(_root, "data");
        WriteBar(dataRoot, "AAPL", new DateOnly(2024, 1, 2), 185m);
        var catalog = new StorageCatalogService(dataRoot, new StorageOptions());
        var native = new MeridianNativeBacktestStudioEngine(
            new BacktestEngine(NullLogger<BacktestEngine>.Instance, catalog),
            NullLogger<MeridianNativeBacktestStudioEngine>.Instance);
        var runs = new Meridian.Strategies.Storage.StrategyRunStore();
        var traces = new JsonlStrategyDecisionTraceStore(Path.Combine(_root, "traces"));
        await using var orchestrator = new BacktestStudioRunOrchestrator(
            runs, [native], NullLogger<BacktestStudioRunOrchestrator>.Instance, decisionTraces: traces);
        var strategy = new BarTracingStrategy();

        var handle = await orchestrator.StartAsync(new BacktestStudioRunRequest(
            StrategyId: "native-traced",
            StrategyName: "Native traced",
            Engine: StrategyRunEngine.MeridianNative,
            NativeRequest: new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), DataRoot: dataRoot),
            Strategy: strategy,
            OperatorAcceptanceCriteria: ["Operator reviewed the retained backtest evidence."],
            RetainedEvidenceReferences: ["evidence://strategy-runs/native-traced"]));

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while ((await runs.GetRunByIdAsync(handle.RunId))?.EndedAt is null && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        (await runs.GetRunByIdAsync(handle.RunId))!.EndedAt.Should().NotBeNull();
        strategy.DecisionTraces.Should().NotBeEmpty("the native engine replayed the bar through the in-process strategy");
        var load = await traces.LoadAsync(handle.RunId);
        load.Decisions.Select(static line => line.Decision!.SignalId)
            .Should().Equal(strategy.DecisionTraces.Select(static record => record.SignalId));
    }

    private static BacktestRequest Request(DateOnly from, DateOnly to) => new(from, to, ["SPY"], 1_000m, DataRoot: "/tmp");

    private static BacktestResult Result(BacktestRequest request, IReadOnlyList<double> dailyReturns)
    {
        var metrics = new BacktestMetrics(
            request.InitialCash, request.InitialCash + 1m, 1m, 1m, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            TotalTrades: 1, WinningTrades: 1, LosingTrades: 0, TotalCommissions: 0m, TotalMarginInterest: 0m,
            TotalShortRebates: 0m, Xirr: 0, SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var snapshots = dailyReturns
            .Select((dailyReturn, index) => new PortfolioSnapshot(
                new DateTimeOffset(request.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(index),
                request.From.AddDays(index),
                Cash: request.InitialCash,
                MarginBalance: 0m,
                LongMarketValue: 0m,
                ShortMarketValue: 0m,
                TotalEquity: request.InitialCash,
                DailyReturn: (decimal)dailyReturn,
                Positions: new Dictionary<string, Position>(),
                Accounts: new Dictionary<string, FinancialAccountSnapshot>(),
                DayCashFlows: []))
            .ToList();
        return new BacktestResult(request, new HashSet<string>(), snapshots, [], [], metrics, new BacktestLedger(), TimeSpan.Zero, 0);
    }

    private static void WriteBar(string dataRoot, string symbol, DateOnly date, decimal price)
    {
        var directory = Path.Combine(dataRoot, symbol);
        Directory.CreateDirectory(directory);
        var bar = new HistoricalBar(symbol, date, Open: price, High: price + 2m, Low: price - 2m, Close: price + 1m, Volume: 1_000);
        var evt = MarketEvent.HistoricalBar(new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), symbol, bar, source: "TEST");
        File.WriteAllText(Path.Combine(directory, "bars.jsonl"), System.Text.Json.JsonSerializer.Serialize(evt) + Environment.NewLine);
    }

    private static StrategyDecisionRecord Decision(string subject)
    {
        var signalId = Guid.NewGuid();
        return new StrategyDecisionRecord(
            signalId,
            new DecisionInput(subject, "symbol", "backtest-host-trace"),
            new DecisionResult<StrategyDecisionOutcome>(
                StrategyDecisionOutcome.Enter,
                [new DecisionReason("gate", 1.0, "ENTRY_GATE_PASSED", "Gate passed")],
                new DecisionTrace("1.0.0", "test-kernel", new DateTimeOffset(2025, 1, 2, 21, 0, 0, TimeSpan.Zero), signalId.ToString("N"))),
            IntendedQuantity: 10,
            ReferencePrice: 100m);
    }

    private sealed class TracingStrategy : BacktestStrategyBase, IStrategyDecisionTraceSource
    {
        private readonly List<StrategyDecisionRecord> _records = [];

        public TracingStrategy(int decisions)
        {
            for (var index = 0; index < decisions; index++)
                Record();
        }

        public override string Name => "Tracing";
        public IReadOnlyList<StrategyDecisionRecord> DecisionTraces => _records;
        public void Record(string subject = "SPY") => _records.Add(Decision(subject));
    }

    private sealed class BarTracingStrategy : BacktestStrategyBase, IStrategyDecisionTraceSource
    {
        private readonly List<StrategyDecisionRecord> _records = [];
        public override string Name => "Bar tracing";
        public IReadOnlyList<StrategyDecisionRecord> DecisionTraces => _records;
        public override void OnBar(HistoricalBar bar, IBacktestContext ctx) => _records.Add(Decision(bar.Symbol));
    }

    private sealed class ThrowingTraceStrategy : BacktestStrategyBase, IStrategyDecisionTraceSource
    {
        public override string Name => "Throwing";
        public IReadOnlyList<StrategyDecisionRecord> DecisionTraces => throw new InvalidOperationException("recorder broken");
    }

    private sealed class PlainStrategy : BacktestStrategyBase
    {
        public override string Name => "Plain";
    }
}
