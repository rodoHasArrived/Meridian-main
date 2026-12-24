using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Operations;
using Meridian.Storage.Policies;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A sealed working set's identity is part of the input hash of the run that reads it, and every
/// other backtest is reported as reading mutable data.
/// </summary>
public sealed class StrategyRunDatasetIdentityTests : IDisposable
{
    private static readonly string FirstDataset = new('a', 64);
    private static readonly string SecondDataset = new('b', 64);
    private static readonly string ArtifactId = "sa1-" + new string('c', 64);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-dataset-identity-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void InputHash_ChangesWithTheSealedDatasetAndLeavesUnsealedRunsAlone()
    {
        var run = Run();
        var first = run.WithDatasetIdentity(FirstDataset);

        first.InputHashSha256.Should().NotBe(run.InputHashSha256);
        first.InputHashSha256.Should().NotBe(run.WithDatasetIdentity(SecondDataset).InputHashSha256);
        StrategyRunEntry.ComputeBoundInputHash(run).Should().Be(StrategyRunEntry.ComputeRealismBoundInputHash(run));
        JsonSerializer.Serialize(run).Should().NotContain("DatasetIdentity");
    }

    [Fact]
    public void InputHash_BindsArtifactAndDatasetInEitherOrder()
    {
        var run = Run();
        var both = run.WithStrategyArtifact(ArtifactId).WithDatasetIdentity(FirstDataset);

        both.InputHashSha256.Should().Be(run.WithDatasetIdentity(FirstDataset).WithStrategyArtifact(ArtifactId).InputHashSha256);
        both.InputHashSha256.Should().NotBe(run.WithDatasetIdentity(FirstDataset).InputHashSha256);
        both.InputHashSha256.Should().NotBe(run.WithStrategyArtifact(ArtifactId).InputHashSha256);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    public void InputHash_RefusesAMalformedIdentity(string identity)
    {
        var bind = () => Run().WithDatasetIdentity(identity);

        bind.Should().Throw<ArgumentException>().WithMessage("*sealed dataset identity*");
    }

    [Fact]
    public async Task DurableStore_KeepsTheIdentityAndRefusesToReplaceOrDropIt()
    {
        var started = Run().WithDatasetIdentity(FirstDataset);
        await DurableStore().RecordRunAsync(started);

        var store = DurableStore();
        var retained = (await store.GetRunByIdAsync(started.RunId))!;
        retained.DatasetIdentity.Should().Be(FirstDataset);
        retained.InputHashSha256.Should().Be(started.InputHashSha256);

        var replaced = () => store.RecordRunAsync(retained.WithDatasetIdentity(SecondDataset).Complete(null));
        await replaced.Should().ThrowAsync<InvalidOperationException>().WithMessage("*immutable*");
        var dropped = () => store.RecordRunAsync(
            (retained with { DatasetIdentity = null, InputHashSha256 = null }).Complete(null));
        await dropped.Should().ThrowAsync<InvalidOperationException>().WithMessage("*immutable*");

        await store.RecordRunAsync(retained.Complete(null));
        (await DurableStore().GetRunByIdAsync(started.RunId))!.DatasetIdentity.Should().Be(FirstDataset);
    }

    [Fact]
    public async Task Store_RefusesAHashThatDoesNotCoverTheSealedDataset()
    {
        var run = Run();
        var unbound = run with
        {
            DatasetIdentity = FirstDataset,
            InputHashSha256 = StrategyRunEntry.ComputeRealismBoundInputHash(run)
        };

        var record = () => DurableStore().RecordRunAsync(unbound);

        await record.Should().ThrowAsync<ArgumentException>().WithMessage("*sealed dataset*");
    }

    [Theory]
    [InlineData(true, StrategyRunReproducibility.Sealed)]
    [InlineData(false, StrategyRunReproducibility.Mutable)]
    public async Task ResearchRecorder_BindsOnlyADatasetTheEngineVerified(bool isSealed, string expected)
    {
        var store = new StrategyRunStore();
        var recorder = new StrategyRunResearchRecorder(store, NullLogger<StrategyRunResearchRecorder>.Instance);
        var result = Result(new BacktestRequest(new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 5), ["SPY"]));
        if (isSealed)
            result = result with { ResearchWorkingSet = Evidence(FirstDataset) };

        var runId = await recorder.RecordAsync(new ResearchRunDescriptor("research", "Research"), result);

        runId.Should().NotBeNull();
        (await store.GetRunByIdAsync(runId!))!.DatasetIdentity.Should().Be(isSealed ? FirstDataset : null);
        var summary = (await ReadService(store).GetRunsAsync()).Should().ContainSingle().Subject;
        summary.Reproducibility.Should().Be(expected);
        summary.DatasetIdentity.Should().Be(isSealed ? FirstDataset : null);
    }

    [Fact]
    public void Reproducibility_CoversDesignerSnapshotsAndIsNotClaimedForPaperOrLive()
    {
        var designer = Run() with
        {
            DataProvenanceToken = "simulated",
            ParameterSet = new Dictionary<string, string>
            {
                [DesignerStrategyVersion.DataSnapshotKey] = FirstDataset,
                [DesignerStrategyVersion.DataProvenanceKey] = "simulated"
            }
        };

        designer.DescribeReproducibility().Should().Be(StrategyRunReproducibility.Sealed);
        (designer with { DataProvenanceToken = null }).DescribeReproducibility().Should().Be(StrategyRunReproducibility.Mutable);
        Run().DescribeReproducibility().Should().Be(StrategyRunReproducibility.Mutable);
        (designer with { RunType = RunType.Paper }).DescribeReproducibility().Should().BeNull();
        (designer with { RunType = RunType.Live }).DescribeReproducibility().Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Studio_RecordsTheSealedIdentityAtStartAndRequiresTheEngineToConfirmIt(bool confirmed)
    {
        var manifest = await SealAsync();
        var store = new StrategyRunStore();
        var engine = new HeldEngine();
        await using var orchestrator = Studio(store, engine);
        var request = StudioRequest(manifest.WorkingSetId);

        var handle = await orchestrator.StartAsync(request);

        var started = (await store.GetRunByIdAsync(handle.RunId))!;
        started.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        started.InputHashSha256.Should().Be(StrategyRunEntry.ComputeDatasetBoundInputHash(started));

        engine.Result.SetResult(Result(request.NativeRequest) with
        {
            ResearchWorkingSet = confirmed ? Evidence(manifest.DatasetIdentity) : null
        });
        StrategyRunEntry ended;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((ended = (await store.GetRunByIdAsync(handle.RunId))!).EndedAt is null)
            await Task.Delay(20, timeout.Token);

        ended.InputHashSha256.Should().Be(started.InputHashSha256);
        ended.TerminalStatus.Should().Be(confirmed ? null : StrategyRunStatus.Failed);
        (ended.Metrics is not null).Should().Be(confirmed);
        if (!confirmed)
            ended.Reason.Should().Contain("did not confirm the sealed dataset");
    }

    [Fact]
    public async Task Studio_RefusesAnUnknownWorkingSetBeforeTheEngineStarts()
    {
        var store = new StrategyRunStore();
        var engine = new HeldEngine();
        await using var orchestrator = Studio(store, engine);

        var start = () => orchestrator.StartAsync(StudioRequest("ws-" + new string('0', 32)));

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*working set check failed*");
        engine.Started.Should().BeFalse();
        (await store.GetLatestRunAsync("studio")).Should().BeNull();
    }

    private StrategyRunStore DurableStore() => new(new FileOperationalCaseHistoryStore(_root));

    private static StrategyRunReadService ReadService(StrategyRunStore store) =>
        new(store, new PortfolioReadService(), new LedgerReadService());

    private static BacktestStudioRunOrchestrator Studio(StrategyRunStore store, HeldEngine engine) =>
        new(store, [engine], NullLogger<BacktestStudioRunOrchestrator>.Instance);

    private static StrategyRunEntry Run()
    {
        var run = StrategyRunEntry.Start("strategy", "Strategy", RunType.Backtest, "run-1");
        return run with { InputHashSha256 = StrategyRunEntry.ComputeRealismBoundInputHash(run) };
    }

    private async Task<ResearchWorkingSetManifest> SealAsync()
    {
        var day = new DateOnly(2026, 1, 2);
        var at = new DateTimeOffset(2026, 1, 2, 15, 0, 0, TimeSpan.Zero);
        var options = new StorageOptions { RootPath = _root, Compress = false };
        var quote = MarketEvent.BboQuote(at, "SPY", BboQuotePayload.FromUpdate(at, "SPY", 20, 2, 21, 2, 1), "ALPACA");
        var path = new JsonlStoragePolicy(options).GetPath(quote);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{}\n");
        return await new FileResearchWorkingSetStore(options)
            .SealAsync(new("studio-set", ["SPY"], day, day), "researcher");
    }

    private BacktestStudioRunRequest StudioRequest(string workingSetId) => new(
        StrategyId: "studio",
        StrategyName: "Studio",
        Engine: StrategyRunEngine.MeridianNative,
        NativeRequest: new BacktestRequest(new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 2), ["SPY"], DataRoot: _root)
        {
            ResearchWorkingSetId = workingSetId
        },
        OperatorAcceptanceCriteria: ["Reviewed the retained evidence."],
        RetainedEvidenceReferences: ["evidence://strategy-runs/studio"]);

    private static ResearchWorkingSetEvidence Evidence(string identity) => new(
        "ws-" + new string('1', 32), "set", identity, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, [], "NotEstablished");

    private static BacktestResult Result(BacktestRequest request) => new(
        Request: request,
        Universe: new HashSet<string> { "SPY" },
        Snapshots: [],
        CashFlows: [],
        Fills: [],
        Metrics: new BacktestMetrics(
            InitialCapital: 100_000m, FinalEquity: 101_000m, GrossPnl: 1_000m, NetPnl: 1_000m,
            TotalReturn: 0.01m, AnnualizedReturn: 0.01m, SharpeRatio: 1, SortinoRatio: 1, CalmarRatio: 1,
            MaxDrawdown: 0m, MaxDrawdownPercent: 0m, MaxDrawdownRecoveryDays: 0, ProfitFactor: 1, WinRate: 1,
            TotalTrades: 0, WinningTrades: 0, LosingTrades: 0, TotalCommissions: 0m, TotalMarginInterest: 0m,
            TotalShortRebates: 0m, Xirr: 0, SymbolAttribution: new Dictionary<string, SymbolAttribution>()),
        Ledger: new Meridian.Ledger.Ledger(),
        ElapsedTime: TimeSpan.FromSeconds(1),
        TotalEventsProcessed: 0);

    private sealed class HeldEngine : IBacktestStudioEngine
    {
        public TaskCompletionSource<BacktestResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Started { get; private set; }
        public StrategyRunEngine Engine => StrategyRunEngine.MeridianNative;

        public Task<BacktestStudioRunHandle> StartAsync(BacktestStudioRunRequest request, CancellationToken ct)
        {
            Started = true;
            return Task.FromResult(new BacktestStudioRunHandle(Guid.NewGuid().ToString("N"), "engine-run", Engine));
        }

        public Task<BacktestStudioRunStatus> GetStatusAsync(string runHandle, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<BacktestResult> GetCanonicalResultAsync(string runHandle, CancellationToken ct) => Result.Task.WaitAsync(ct);

        public Task CancelAsync(string runHandle, CancellationToken ct) => Task.CompletedTask;
    }
}
