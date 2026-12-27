using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Storage.Operations;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Covers recording of research-originated backtests into the shared strategy-run store.
/// </summary>
/// <remarks>
/// Backtests run from a script previously left no trace in the run store, so Quant Lab research was
/// invisible to the promotion path and could not be compared against Studio runs. These tests pin
/// the lineage that fixes it, and the fail-open/fail-closed split that keeps a recording problem
/// from either destroying a researcher's work or manufacturing promotion evidence.
/// </remarks>
public sealed class StrategyRunResearchRecorderTests
{
    [Fact]
    public async Task WorkerReceiptProjectionAndRetainedResearchExcludeUnclassifiedStrings()
    {
        const string secret = "test-secret-123";
        var result = Result();
        var request = result.Request with { DataRoot = $"/local/{secret}", Symbols = ["SPY", "DU12345678", "sk-test-value"] };
        var ended = DateTimeOffset.UtcNow;
        var workerReceipt = ResearchProviderProvenance.Create(request, ended.AddSeconds(-1), ended,
            new Dictionary<string, long> { ["alpaca"] = 5 }, preflightEnabled: true) with
        {
            ReproductionUnavailableReason = secret
        };
        workerReceipt = workerReceipt with { Providers = [workerReceipt.Providers[0] with { ConnectionId = secret, FeedLabel = secret }] };
        result = result with { Request = request, ProviderProvenance = workerReceipt };
        var receipt = ResearchProviderProvenance.FromWorkerResult(result, ended);
        var recorder = CreateRecorder(out var store);
        var runId = await recorder.RecordAsync(new ResearchRunDescriptor("receipt-test", "Receipt test"),
            result with { ProviderProvenance = receipt });
        var retained = (await store.GetRunByIdAsync(runId!))!.ProviderProvenance!;

        retained.ReceiptId.Should().Be(receipt.ReceiptId);
        retained.Providers.Should().ContainSingle().Which.ProviderId.Should().Be("alpaca");
        retained.Request.Symbols.Should().Equal("SPY");
        retained.Request.WithheldSymbolCount.Should().Be(2);
        retained.ReproductionUnavailableReason.Should().Be(ResearchProviderProvenance.UnpinnedDataRevision);
        System.Text.Json.JsonSerializer.Serialize(retained).Should().NotContain(secret).And.NotContain("DU12345678");
    }

    private static StrategyRunResearchRecorder CreateRecorder(out StrategyRunStore store)
    {
        store = new StrategyRunStore();
        return new StrategyRunResearchRecorder(store, NullLogger<StrategyRunResearchRecorder>.Instance);
    }

    private static BacktestResult Result()
    {
        var metrics = new BacktestMetrics(
            InitialCapital: 100_000m, FinalEquity: 110_000m, GrossPnl: 10_500m, NetPnl: 10_000m,
            TotalReturn: 0.10m, AnnualizedReturn: 0.21m, SharpeRatio: 1.4, SortinoRatio: 1.8,
            CalmarRatio: 1.1, MaxDrawdown: 2_000m, MaxDrawdownPercent: 0.02m, MaxDrawdownRecoveryDays: 9,
            ProfitFactor: 2.1, WinRate: 0.6, TotalTrades: 20, WinningTrades: 12, LosingTrades: 8,
            TotalCommissions: 50m, TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: 0.2,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());

        return new BacktestResult(
            Request: new BacktestRequest(
                From: new DateOnly(2026, 1, 1),
                To: new DateOnly(2026, 6, 30),
                Symbols: ["SPY"],
                InitialCash: 100_000m),
            Universe: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SPY" },
            Snapshots: [],
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: new Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.FromSeconds(1),
            TotalEventsProcessed: 100);
    }

    private static ExecutionRealismDescriptor Realism(
        FillConservatism conservatism = FillConservatism.Conservative) => new(
            ExecutionModel.Auto,
            FillTiming.NextBar,
            conservatism,
            DelistingPolicy.LiquidateAtLastPrice,
            0m,
            5,
            BacktestCommissionKind.PerShare,
            0.005m,
            1.00m,
            decimal.MaxValue,
            5m,
            0m,
            0.1m,
            0m,
            true,
            0.04);

    // ── Lineage ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task RecordAsync_PersistsARetrievableRun()
    {
        var recorder = CreateRecorder(out var store);

        var runId = await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-1", "Momentum"),
            Result());

        runId.Should().NotBeNullOrWhiteSpace();
        var stored = await store.GetRunByIdAsync(runId!);
        stored.Should().NotBeNull();
        stored!.StrategyId.Should().Be("strat-1");
        stored.RunType.Should().Be(RunType.Backtest);
    }

    [Fact]
    public async Task RecordAsync_PreservesTheCorrelationBackToTheSourceArtifact()
    {
        // This is the whole point of recording: a run must be traceable to the notebook cell that
        // produced it, otherwise it is just another anonymous row.
        var recorder = CreateRecorder(out var store);

        var runId = await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-1", "Momentum", CorrelationId: "notebook:abc#cell:3"),
            Result());

        var stored = await store.GetRunByIdAsync(runId!);
        stored!.CorrelationId.Should().Be("notebook:abc#cell:3");
    }

    [Fact]
    public async Task RecordAsync_MarksTheRunCompletedWithItsMetrics()
    {
        var recorder = CreateRecorder(out var store);
        var result = Result();

        var runId = await recorder.RecordAsync(new ResearchRunDescriptor("strat-1", "Momentum"), result);

        var stored = await store.GetRunByIdAsync(runId!);
        stored!.EndedAt.Should().NotBeNull();
        stored.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
        stored.Metrics.Should().BeSameAs(result);
    }

    [Fact]
    public async Task RecordAsync_FallsBackToTheStrategyIdWhenNoNameIsGiven()
    {
        var recorder = CreateRecorder(out var store);

        var runId = await recorder.RecordAsync(new ResearchRunDescriptor("strat-1", "strat-1"), Result());

        (await store.GetRunByIdAsync(runId!))!.StrategyName.Should().Be("strat-1");
    }

    // ── Realism participates in recorded identity ────────────────────────────

    [Fact]
    public async Task RecordAsync_RealismChangesTheRecordedInputHash()
    {
        var recorder = CreateRecorder(out var store);

        var conservative = await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-1", "Momentum", ExecutionRealism: Realism()),
            Result());
        var optimistic = await recorder.RecordAsync(
            new ResearchRunDescriptor(
                "strat-1",
                "Momentum",
                ExecutionRealism: Realism(FillConservatism.Optimistic)),
            Result());

        var a = await store.GetRunByIdAsync(conservative!);
        var b = await store.GetRunByIdAsync(optimistic!);

        a!.InputHashSha256.Should().NotBeNullOrWhiteSpace();
        b!.InputHashSha256.Should().NotBe(a.InputHashSha256);
    }

    [Fact]
    public async Task RecordAsync_IdenticalInputsProduceTheSameInputHash()
    {
        var recorder = CreateRecorder(out var store);

        var first = await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-1", "Momentum", ExecutionRealism: Realism()), Result());
        var second = await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-1", "Momentum", ExecutionRealism: Realism()), Result());

        var a = await store.GetRunByIdAsync(first!);
        var b = await store.GetRunByIdAsync(second!);

        b!.InputHashSha256.Should().Be(a!.InputHashSha256);
        b.RunId.Should().NotBe(a.RunId, "each execution is its own run even when the inputs match");
    }

    [Fact]
    public async Task RecordAsync_RetainsSourceMixAndDistinguishesProviderDifferencesAfterReload()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "meridian-research-recorder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataRoot);
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var recorder = new StrategyRunResearchRecorder(store, NullLogger<StrategyRunResearchRecorder>.Instance);
            var descriptor = new ResearchRunDescriptor("strat-1", "Momentum", ExecutionRealism: Realism());

            var firstRunId = await recorder.RecordAsync(descriptor, ResultWithSource("ALPACA"));
            var secondRunId = await recorder.RecordAsync(descriptor, ResultWithSource("POLYGON"));
            var legacyRunId = await recorder.RecordAsync(descriptor, Result());
            firstRunId.Should().NotBeNull();
            secondRunId.Should().NotBeNull();
            legacyRunId.Should().NotBeNull();

            var reloaded = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var first = (await reloaded.GetRunByIdAsync(firstRunId!))!;
            var second = (await reloaded.GetRunByIdAsync(secondRunId!))!;
            first.InputHashSha256.Should().NotBe(second.InputHashSha256);
            first.ExecutionRealism!.SourceMixHash.Should().Be(first.Metrics!.EngineMetadata!.InputCoverage!.SourceMixHash);

            var service = new StrategyRunReadService(reloaded, new PortfolioReadService(), new LedgerReadService());
            var detail = (await service.GetRunDetailAsync(first.RunId))!;
            detail.ReplayProvenance!.SourceMix.Should().Equal(new StrategyRunReplaySourceCountDto("SPY", "ALPACA", 100));
            detail.ReplayProvenance.CompletedInputHashSha256.Should().Be(first.InputHashSha256);
            var comparisons = new StrategyRunComparisonService(service);
            var diff = await comparisons.BuildDiffAsync(new RunDiffRequest(first.RunId, second.RunId));
            diff!.CompatibilityWarnings.Should().Contain("These backtests replayed different provider mixes.");
            var rows = await comparisons.CompareRunsAsync(new RunComparisonRequest([first.RunId, legacyRunId!]));
            rows.Should().OnlyContain(row => row.CompatibilityWarnings!.Contains("Replay provider mix is unavailable for at least one backtest."));
        }
        finally
        {
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CompletedReplayFingerprint_PreservesTheStartedLifecycleIdentity()
    {
        var store = new StrategyRunStore();
        var started = StrategyRunEntry.Start("strat-1", "Momentum", RunType.Backtest);
        await store.RecordRunAsync(started);
        await store.RecordRunAsync(started.Complete(ResultWithSource("ALPACA")));

        var service = new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService());
        var retained = (await store.GetRunByIdAsync(started.RunId))!;
        var detail = (await service.GetRunDetailAsync(started.RunId))!;
        retained.InputHashSha256.Should().Be(started.InputHashSha256);
        detail.ReplayProvenance!.CompletedInputHashSha256.Should().NotBeNull().And.NotBe(retained.InputHashSha256);
    }

    [Fact]
    public async Task ReplayProjectionProtectsImportedLabelsAndRetainsCountsAndFingerprint()
    {
        const string privateProvider = "sk-test-provider-value";
        const string accountLikeSymbol = "DU12345678";
        var revisionId = Sha256Digest.ComputeUtf8("revision");
        var contentHash = Sha256Digest.ComputeUtf8("content");
        var coverage = new BacktestInputCoverage(1m, [],
            [new BacktestDataRevision(revisionId, contentHash, privateProvider, accountLikeSymbol, "Daily")])
        {
            SourceMix = [new("SPY", "ib", 2), new("SPY", "IBKR", 3), new(accountLikeSymbol, privateProvider, 10)]
        };
        var result = Result() with
        {
            EngineMetadata = new BacktestEngineMetadata("MeridianNative") { InputCoverage = coverage }
        };
        var recorder = CreateRecorder(out var store);
        var runId = await recorder.RecordAsync(new ResearchRunDescriptor("imports", "Imported replay"), result);

        var service = new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService());
        var evidence = (await service.GetRunDetailAsync(runId!))!.ReplayProvenance!;
        evidence.SourceMix.Should().Contain(new StrategyRunReplaySourceCountDto("SPY", "IBKR", 5));
        var unclassified = evidence.SourceMix.Should().ContainSingle(row => row.Symbol == "Unknown symbol").Which;
        unclassified.Bars.Should().Be(10);
        unclassified.Source.Should().StartWith("PROVIDER-");
        evidence.Revisions.Should().ContainSingle().Which.Should().Be(new StrategyRunReplayRevisionDto(
            revisionId, contentHash, unclassified.Source.ToLowerInvariant(), "Unknown symbol", "daily"));
        evidence.SourceMixHash.Should().Be(coverage.SourceMixHash);
        evidence.CompletedInputHashSha256.Should().Be((await store.GetRunByIdAsync(runId!))!.InputHashSha256);
        System.Text.Json.JsonSerializer.Serialize(evidence).Should().NotContain(privateProvider).And.NotContain(accountLikeSymbol);
    }

    private static ReplaySecurityInput ReplayInput(decimal tick)
    {
        var instant = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var id = Guid.Parse("6a9eac6e-960c-4077-b2f3-dc818c454053");
        return new("SPY", instant, instant.AddDays(2).AddTicks(-1), instant.AddDays(1),
            ReplayIdentityLookup.WindowChecked, id, true, id, 8, SecurityStatusDto.Active,
            SecurityLotUnitKind.Shares, 1m, ReplayTickLookup.History, [new(instant, tick, instant)]);
    }

    [Fact]
    public void SecurityInputDigest_IsCanonicalAndCoversEachResolutionDecision()
    {
        static string? Hash(params ReplaySecurityInput[] rows)
            => new BacktestInputCoverage(1m, [], []) { SecurityInputs = rows }.SecurityInputsHash;
        var baseline = ReplayInput(.01m);
        var other = baseline with { Symbol = "AAPL" };
        Hash().Should().BeNull();
        Hash(baseline, other).Should().Be(Hash(other, ReplayInput(.0100m)));
        var values = new[]
        {
            baseline, baseline with { IdentityLookup = ReplayIdentityLookup.PointOnly },
            baseline with { SecurityId = Guid.NewGuid() }, baseline with { StreamVersion = 9 },
            baseline with { WindowOwnerActive = false }, baseline with { LotUnit = SecurityLotUnitKind.FaceValue },
            baseline with { Multiplier = 100m }, baseline with { TickLookup = ReplayTickLookup.Failed },
            baseline with { TickChanges = [] }, baseline with { TickChanges = [baseline.TickChanges[0] with { TickSize = null }] },
            baseline with { TickChanges = [baseline.TickChanges[0] with { EffectiveAt = baseline.From.AddTicks(1) }] },
            ReplayInput(.0123456789123456789m)
        };
        values.Select(row => Hash(row)).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedReplay_DoesNotInheritSecurityEvidenceFromAnotherRun(bool hasPriceEvidence)
    {
        var recorder = CreateRecorder(out var store);
        var reused = Realism() with { SecurityInputsHash = new string('a', 64) };
        var result = hasPriceEvidence ? ResultWithSource("IBKR") : Result();
        var first = await recorder.RecordAsync(new ResearchRunDescriptor("strat-1", "Momentum", ExecutionRealism: reused), result);
        var second = await recorder.RecordAsync(new ResearchRunDescriptor("strat-1", "Momentum", ExecutionRealism: Realism()), result);

        var actual = (await store.GetRunByIdAsync(first!))!;
        actual.ExecutionRealism!.SecurityInputsHash.Should().BeNull();
        actual.InputHashSha256.Should().Be((await store.GetRunByIdAsync(second!))!.InputHashSha256);
        reused.SecurityInputsHash.Should().NotBeNull();
    }

    [Fact]
    public async Task RecordedReplay_PersistsSecurityEvidenceAloneAndExplainsComparisonDifferences()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"security-inputs-{Guid.NewGuid():N}");
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var recorder = new StrategyRunResearchRecorder(store, NullLogger<StrategyRunResearchRecorder>.Instance);
            var descriptor = new ResearchRunDescriptor("strat-1", "Momentum", ExecutionRealism: Realism());
            BacktestResult Run(decimal tick) => Result() with
            {
                EngineMetadata = new BacktestEngineMetadata("MeridianNative")
                {
                    InputCoverage = new BacktestInputCoverage(1m, [], []) { SecurityInputs = [ReplayInput(tick)] }
                }
            };
            var firstId = await recorder.RecordAsync(descriptor, Run(.01m));
            var secondId = await recorder.RecordAsync(descriptor, Run(.05m));
            var legacyId = await recorder.RecordAsync(descriptor, Result());

            var reloaded = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var first = (await reloaded.GetRunByIdAsync(firstId!))!;
            var second = (await reloaded.GetRunByIdAsync(secondId!))!;
            first.InputHashSha256.Should().NotBe(second.InputHashSha256);
            var reader = new StrategyRunReadService(reloaded, new PortfolioReadService(), new LedgerReadService());
            var detail = (await reader.GetRunDetailAsync(first.RunId))!;
            var evidence = detail.ReplayProvenance!;
            evidence.SecurityInputsHash.Should().Be(first.ExecutionRealism!.SecurityInputsHash).And.NotBeNull();
            evidence.CompletedInputHashSha256.Should().Be(first.InputHashSha256);
            evidence.SecurityInputs!.Single().TickChanges.Single().TickSize.Should().Be(.01m);
            var comparisons = new StrategyRunComparisonService(reader);
            var diff = await comparisons.BuildDiffAsync(new RunDiffRequest(first.RunId, second.RunId));
            diff!.CompatibilityWarnings.Should().Contain(w => w.Contains("security inputs differ"));
            var rows = await comparisons.CompareRunsAsync(new RunComparisonRequest([first.RunId, legacyId!]));
            rows.Should().OnlyContain(row => row.CompatibilityWarnings!.Any(w => w.Contains("security evidence is unavailable")));
        }
        finally
        {
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LargeGrid_RetainsFullDigestAndExplicitOmissionAcrossDurableReload()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"large-grid-{Guid.NewGuid():N}");
        try
        {
            var input = ReplayInput(.01m);
            var changes = Enumerable.Range(0, 14_000).Select(i => new ReplayTickChange(input.From.AddSeconds(i),
                i % 2 == 0 ? .01m : .05m, input.From.AddSeconds(i))).ToArray();
            var coverage = new BacktestInputCoverage(1m, [], []) { SecurityInputs = [input with { TickChanges = changes }] };
            var result = Result() with { EngineMetadata = new BacktestEngineMetadata("MeridianNative") { InputCoverage = coverage } };
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var recorder = new StrategyRunResearchRecorder(store, NullLogger<StrategyRunResearchRecorder>.Instance);

            var id = await recorder.RecordAsync(new ResearchRunDescriptor("strat-1", "Momentum", ExecutionRealism: Realism()), result);
            id.Should().NotBeNull();
            var reloaded = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var run = (await reloaded.GetRunByIdAsync(id!))!;
            var read = new StrategyRunReadService(reloaded, new PortfolioReadService(), new LedgerReadService());
            var evidence = (await read.GetRunDetailAsync(id!))!.ReplayProvenance!;

            evidence.SecurityInputs.Should().BeNull();
            evidence.OmittedSecurityInputs.Should().Be(new OmittedReplaySecurityInputs(coverage.SecurityInputsHash!, 1, 14_000));
            evidence.SecurityInputsHash.Should().Be(coverage.SecurityInputsHash);
            evidence.CompletedInputHashSha256.Should().Be(run.InputHashSha256);
            coverage.SecurityInputs!.Single().TickChanges.Should().HaveCount(14_000);
        }
        finally
        {
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }

    private static BacktestResult ResultWithSource(string source) => Result() with
    {
        EngineMetadata = new BacktestEngineMetadata("MeridianNative")
        {
            InputCoverage = new BacktestInputCoverage(1m, [], [])
            {
                SourceMix = [new BacktestSourceCount("SPY", source, 100)]
            }
        }
    };

    // ── Guards ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task RecordAsync_RejectsAMissingStrategyIdentity()
    {
        var recorder = CreateRecorder(out _);

        var act = async () => await recorder.RecordAsync(
            new ResearchRunDescriptor("  ", "Momentum"), Result());

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RecordAsync_RejectsANullResult()
    {
        var recorder = CreateRecorder(out _);

        var act = async () => await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-1", "Momentum"), null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RecordAsync_HonoursCancellation()
    {
        var recorder = CreateRecorder(out _);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-1", "Momentum"), Result(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task RecordAsync_DerivesRunDurationFromElapsedTime()
    {
        var recorder = CreateRecorder(out var store);
        var elapsed = TimeSpan.FromMinutes(7);
        var result = Result() with { ElapsedTime = elapsed };

        var runId = await recorder.RecordAsync(new ResearchRunDescriptor("strat-1", "Momentum"), result);

        runId.Should().NotBeNull();
        var recorded = await store.GetRunByIdAsync(runId!);
        recorded.Should().NotBeNull();

        // Recording happens after the engine finishes, so without deriving the start from the
        // run's own elapsed time a seven-minute backtest is retained as near-instantaneous.
        (recorded!.EndedAt - recorded.StartedAt).Should().BeCloseTo(elapsed, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RecordAsync_ReloadsCorporateActionDecisionAndCutoff()
    {
        var root = Directory.CreateTempSubdirectory("meridian-cutoff-");
        try
        {
            StrategyRunStore OpenStore() => new(new FileOperationalCaseHistoryStore(root.FullName));
            var recorder = new StrategyRunResearchRecorder(OpenStore(), NullLogger<StrategyRunResearchRecorder>.Instance);
            var cutoff = new DateTimeOffset(2026, 6, 20, 12, 0, 0, TimeSpan.Zero);
            var information = new CorporateActionInformation(cutoff);
            var result = Result();
            var request = result.Request with { CorporateActions = information };
            var through = new DateTimeOffset(request.To.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
            var id = Guid.NewGuid();
            var decision = new CorporateActionDecision(information, through, Guid.NewGuid(), id, id, null,
                cutoff.AddDays(-1), request.To, "StockSplit", "Confirmed", 2m, null, "Split");
            var runId = await recorder.RecordAsync(
                new ResearchRunDescriptor("split", "Split", ExecutionRealism: request.ToRealismDescriptor()),
                result with
                {
                    Request = request,
                    CorporateActionPlans = [new("SPY", through, information, "test-version", [decision])]
                });

            runId.Should().NotBeNull();
            var recorded = await OpenStore().GetRunByIdAsync(runId!);
            recorded!.ExecutionRealism!.CorporateActionRecordedThroughUtc.Should().Be(cutoff);
            recorded.Metrics!.CorporateActionPlans.Single().Decisions.Single().Should().Be(decision);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RecordAsync_RetainsLineageForFillDenseResult()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "meridian-research-recorder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataRoot);
        try
        {
            // Durable store, not the in-memory one: the snapshot size cap only exists there, and
            // in-memory-only coverage is what let this class of failure stay invisible.
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var recorder = new StrategyRunResearchRecorder(store, NullLogger<StrategyRunResearchRecorder>.Instance);

            var fills = Enumerable.Range(0, 20_000)
                .Select(i => new FillEvent(
                    Guid.NewGuid(), Guid.NewGuid(), "SPY", i % 2 == 0 ? 10L : -10L,
                    400m + (i % 50), 1m, DateTimeOffset.UtcNow.AddSeconds(i), "acct-1"))
                .ToList();

            var result = Result() with { Fills = fills };

            var runId = await recorder.RecordAsync(new ResearchRunDescriptor("strat-dense", "Dense"), result);

            // A fill-dense run is exactly the kind worth tracking, so it must not be the kind that
            // silently loses lineage to the durable snapshot limit.
            runId.Should().NotBeNull();
            var recorded = await store.GetRunByIdAsync(runId!);
            recorded.Should().NotBeNull();
            recorded!.Metrics.Should().NotBeNull();
            recorded.OutputMetadata.Should().ContainKey("fillCount");
            recorded.OutputMetadata["fillCount"].Should().Be("20000");

            // Consumers read counts through the retained accessor, so a bounded run must still
            // report what its simulation produced rather than the zero its trimmed list shows.
            recorded.Metrics!.Fills.Should().BeEmpty();
            recorded.RetainedFillCount.Should().Be(20_000);
            var reopened = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var receipt = (await reopened.GetRunByIdAsync(runId!))!.ProviderProvenance;
            receipt.Should().NotBeNull();
            receipt!.ReceiptId.Should().Be(recorded.ProviderProvenance!.ReceiptId);
        }
        finally
        {
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RecordAsync_RetainsLineageForJournalDenseResult()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "meridian-research-recorder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataRoot);
        try
        {
            // Durable store again: the ledger's JSON converter writes the complete journal, so a
            // run that posts entries could blow past the snapshot cap even after the fill, cash
            // flow, and snapshot lists were bounded.
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var recorder = new StrategyRunResearchRecorder(store, NullLogger<StrategyRunResearchRecorder>.Instance);

            var ledger = new Meridian.Ledger.Ledger();
            for (var i = 0; i < 10_000; i++)
            {
                ledger.PostLines(
                    DateTimeOffset.UtcNow.AddSeconds(i),
                    $"Trade settlement {i}",
                    [
                        (Meridian.Ledger.LedgerAccounts.CashAccount("acct-1"), 100m, 0m),
                        (Meridian.Ledger.LedgerAccounts.CapitalAccountFor("acct-1"), 0m, 100m),
                    ]);
            }

            var result = Result() with { Ledger = ledger };

            var runId = await recorder.RecordAsync(new ResearchRunDescriptor("strat-journal", "Journal"), result);

            runId.Should().NotBeNull();
            var recorded = await store.GetRunByIdAsync(runId!);
            recorded.Should().NotBeNull();
            recorded!.Metrics!.Ledger.JournalEntryCount.Should().Be(0, "the journal is dropped from the retained snapshot");
            recorded.OutputMetadata.Should().ContainKey("journalEntryCount");
            recorded.OutputMetadata["journalEntryCount"].Should().Be("10000");
            recorded.RetainedJournalEntryCount.Should().Be(10_000);
        }
        finally
        {
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public void RetainedCounts_FallThroughToTheCollectionsWhenNoTrimMetadataExists()
    {
        // A Studio-recorded run keeps its full detail and carries no trimmed-count metadata; the
        // accessors must read the collections themselves.
        var fills = new List<FillEvent>
        {
            new(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 1m, DateTimeOffset.UtcNow, "acct-1")
        };
        var ledger = new Meridian.Ledger.Ledger();
        ledger.PostLines(
            DateTimeOffset.UtcNow,
            "Trade settlement",
            [
                (Meridian.Ledger.LedgerAccounts.CashAccount("acct-1"), 100m, 0m),
                (Meridian.Ledger.LedgerAccounts.CapitalAccountFor("acct-1"), 0m, 100m),
            ]);

        var entry = StrategyRunEntry
            .Start("strat-studio", "Studio", RunType.Backtest)
            .Complete(Result() with { Fills = fills, Ledger = ledger });

        entry.RetainedFillCount.Should().Be(1);
        entry.RetainedJournalEntryCount.Should().Be(1);
    }

    [Fact]
    public async Task RecordAsync_SmallRunStillReportsItsCountsAfterBounding()
    {
        var recorder = CreateRecorder(out var store);
        var fills = new List<FillEvent>
        {
            new(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 1m, DateTimeOffset.UtcNow, "acct-1")
        };
        var ledger = new Meridian.Ledger.Ledger();
        ledger.PostLines(
            DateTimeOffset.UtcNow,
            "Trade settlement",
            [
                (Meridian.Ledger.LedgerAccounts.CashAccount("acct-1"), 100m, 0m),
                (Meridian.Ledger.LedgerAccounts.CapitalAccountFor("acct-1"), 0m, 100m),
            ]);

        var runId = await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-small", "Small"),
            Result() with { Fills = fills, Ledger = ledger });

        var recorded = await store.GetRunByIdAsync(runId!);
        recorded!.RetainedFillCount.Should().Be(1);
        recorded.RetainedJournalEntryCount.Should().Be(1);
    }

    [Fact]
    public async Task ParityReport_ReportsTheTrueFillCountOfATrimmedResearchRun()
    {
        var recorder = CreateRecorder(out var store);
        var fills = Enumerable.Range(0, 3)
            .Select(i => new FillEvent(
                Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m + i, 1m,
                DateTimeOffset.UtcNow.AddSeconds(i), "acct-1"))
            .ToList();
        var runId = await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-parity", "Parity"),
            Result() with { Fills = fills });
        var recorded = (await store.GetRunByIdAsync(runId!))!;
        recorded.Metrics!.Fills.Should().BeEmpty("research retention trims the fill rows");

        // Parity reads account-bound runs; bind the trimmed entry to an account in a fresh store.
        var account = Guid.NewGuid();
        var accountStore = new StrategyRunStore();
        await accountStore.RecordRunAsync(recorded with { FundAccountId = account });

        var report = await new StrategyRunParityService(accountStore).GetAsync(account, runId!);

        report.Should().NotBeNull();
        report!.ObservedFills.Should().Be(3);
        report.BaselineFills.Should().BeNull();
        report.Status.Should().Be("not-comparable", "fill-by-fill parity still needs the retained rows");
    }

    [Fact]
    public async Task GetFills_FlagsTheDroppedRowsOfATrimmedResearchRunInsteadOfReportingZero()
    {
        var recorder = CreateRecorder(out var store);
        var fills = Enumerable.Range(0, 3)
            .Select(i => new FillEvent(
                Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m + i, 1m,
                DateTimeOffset.UtcNow.AddSeconds(i), "acct-1"))
            .ToList();
        var runId = await recorder.RecordAsync(
            new ResearchRunDescriptor("strat-fills", "Fills"),
            Result() with { Fills = fills });

        var summary = await new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService())
            .GetFillsAsync(runId!);

        summary.Should().NotBeNull();
        summary!.Fills.Should().BeEmpty("research retention trims the fill rows");
        summary.FillRowsRetained.Should().BeFalse();
        summary.RetainedFillCount.Should().Be(3);
        summary.TotalFills.Should().Be(3, "the true count survives the trim and must not read as zero");
        summary.TotalCommissions.Should().Be(50m, "the run-level commission total survives in the retained metrics");
    }

    [Fact]
    public async Task GetFills_KeepsRowDerivedTotalsForAnUntrimmedRun()
    {
        var fills = new List<FillEvent>
        {
            new(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 1.25m, DateTimeOffset.UtcNow, "acct-1"),
            new(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10L, 401m, 0.75m, DateTimeOffset.UtcNow.AddSeconds(1), "acct-1")
        };
        var entry = StrategyRunEntry
            .Start("strat-studio", "Studio", RunType.Backtest)
            .Complete(Result() with { Fills = fills });
        var store = new StrategyRunStore();
        await store.RecordRunAsync(entry);

        var summary = await new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService())
            .GetFillsAsync(entry.RunId);

        summary!.FillRowsRetained.Should().BeTrue();
        summary.RetainedFillCount.Should().Be(2);
        summary.TotalFills.Should().Be(2);
        summary.Fills.Should().HaveCount(2);
        summary.TotalCommissions.Should().Be(2m, "untrimmed runs keep summing the retained rows");
    }

    [Fact]
    public async Task ParityReport_KeepsTheCollectionCountForAnUntrimmedRun()
    {
        var fills = new List<FillEvent>
        {
            new(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 1m, DateTimeOffset.UtcNow, "acct-1"),
            new(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10L, 401m, 1m, DateTimeOffset.UtcNow.AddSeconds(1), "acct-1")
        };
        var account = Guid.NewGuid();
        var completed = StrategyRunEntry
            .Start("strat-studio", "Studio", RunType.Backtest)
            .Complete(Result() with { Fills = fills });
        var entry = completed with { FundAccountId = account };
        var store = new StrategyRunStore();
        await store.RecordRunAsync(entry);

        var report = await new StrategyRunParityService(store).GetAsync(account, entry.RunId);

        report!.ObservedFills.Should().Be(2);
    }
}
