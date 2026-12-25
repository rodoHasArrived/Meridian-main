using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Operations;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live.Strategies;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Run governance on a live grant: revocation and pause when the run's authority drifts, and
/// retirement withdrawing the run's authority for good.
/// </summary>
public sealed partial class LiveTradingEngineTests
{
    private static readonly StrategyRunReadScope LegacyScope = new(null, null);

    [Fact]
    public void PromotionRecord_WithARemovedRunBudgetOrLossLimit_StillReads_AndIsRewrittenWithoutThem()
    {
        // A promotion record written while the live grant carried a run capital budget and loss
        // limit. Those fields no longer exist: the record still reads, and the grant keeps its
        // per-order ceiling and scope.
        const string retained = """
            {"promotionId":"p-budgeted","strategyId":"s","strategyName":"S","sourceRunType":"Paper","targetRunType":"Live",
            "sourceRunId":"paper-1","targetRunId":"live-1","qualifyingSharpe":1.2,"qualifyingMaxDrawdownPercent":0.1,
            "qualifyingTotalReturn":0.05,"decision":"Approved","promotedAt":"2026-11-30T12:00:00+00:00",
            "liveAuthorization":{"fundAccountId":"bec00700-f1a1-4000-8000-000000000002","gatewayId":"alpaca",
            "brokerScope":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","allowedSymbols":["AAPL"],
            "maxOrderNotional":1200,"maxGrossExposure":25000,"maxRunLoss":800,"currency":"USD",
            "expiresAt":"2026-12-31T00:00:00+00:00"}}
            """;

        var record = System.Text.Json.JsonSerializer.Deserialize(retained,
            Meridian.Strategies.Serialization.PromotionRecordJsonContext.Default.StrategyPromotionRecord)!;

        record.LiveAuthorization.Should().NotBeNull();
        record.LiveAuthorization!.MaxOrderNotional.Should().Be(1_200m);
        record.LiveAuthorization.AllowedSymbols.Should().Equal("AAPL");
        var rewritten = System.Text.Json.JsonSerializer.Serialize(record,
            Meridian.Strategies.Serialization.PromotionRecordJsonContext.Default.StrategyPromotionRecord);
        rewritten.Should().NotContainEquivalentOf("maxGrossExposure").And.NotContainEquivalentOf("maxRunLoss");
    }

    [Fact]
    public async Task Authorization_ExpiredOrDriftedArtifact_AsksForAPauseWithTheReason_ButARevocationDoesNot()
    {
        await using var fixture = await LiveGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request)).Success.Should().BeTrue();
        var retained = (await fixture.History.LoadAllAsync()).Should().ContainSingle().Subject;
        // Run records are rewritten in memory: the durable store only accepts real lifecycle progressions.
        var runs = new OverlayRuns(fixture.Runs);
        var gate = fixture.NewGate(runs: runs);
        var (runId, artifactId, account) = (retained.TargetRunId!, fixture.ArtifactId, fixture.Account);
        var drifts = new ConcurrentQueue<(string RunId, string Reason)>();
        gate.AttachAuthorityDriftHandler((run, reason) => drifts.Enqueue((run, reason)));

        await using (var active = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            active.Refusal.Should().BeNull();
        drifts.Should().BeEmpty("an active grant has not drifted");

        // The session runs an artifact the grant did not authorize.
        var otherArtifact = "sa1-" + new string('b', 64);
        await using (var wrongArtifact = await gate.AcquireAsync(runId, otherArtifact, account, "AAPL", () => 1_000m, default))
            wrongArtifact.Refusal.Should().NotBeNull();
        drifts.Should().ContainSingle().Which.Should().Match<(string RunId, string Reason)>(drift =>
            drift.RunId == runId && drift.Reason.Contains(otherArtifact) && drift.Reason.Contains(artifactId));

        // A refusal that is not drift (a symbol outside the grant) asks for nothing.
        drifts.Clear();
        await using (var symbol = await gate.AcquireAsync(runId, artifactId, account, "MSFT", () => 1_000m, default))
            symbol.Refusal.Should().Contain("symbol");
        drifts.Should().BeEmpty();

        // The grant expired.
        var expiresAt = retained.LiveAuthorization!.ExpiresAt;
        fixture.Clock.UtcNow = expiresAt.AddMinutes(1);
        await using (var expired = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            expired.Refusal.Should().Contain("expired");
        drifts.Should().ContainSingle().Which.Reason.Should().Contain("expired").And.Contain($"{expiresAt:u}");

        // A handler that fails never changes the refusal.
        gate.AttachAuthorityDriftHandler((_, _) => throw new InvalidOperationException("pause unavailable"));
        await using (var stillRefused = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            stillRefused.Refusal.Should().Contain("expired");

        // An already paused run is not asked to pause again.
        drifts.Clear();
        gate.AttachAuthorityDriftHandler((run, reason) => drifts.Enqueue((run, reason)));
        var live = (await runs.GetRunByIdAsync(runId))!;
        await runs.RecordRunAsync(live with { TerminalStatus = StrategyRunStatus.Paused });
        await using (var paused = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            paused.Refusal.Should().NotBeNull();
        drifts.Should().BeEmpty();

        // A revoked grant is refused but is an operator decision, not drift.
        await runs.RecordRunAsync(live);
        fixture.Clock.UtcNow = expiresAt.AddHours(-1);
        (await gate.RevokeForRunAsync(live, "synthetic-reviewer", "Revoked by the desk", default)).Should().NotBeNull();
        await using (var revoked = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            revoked.Refusal.Should().Contain("revoked");
        drifts.Should().BeEmpty();
    }

    [Fact]
    public async Task Authorization_RunArtifactDrift_AsksForAPause()
    {
        await using var fixture = await LiveGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request)).Success.Should().BeTrue();
        var runId = (await fixture.History.LoadAllAsync()).Single().TargetRunId!;
        var runs = new OverlayRuns(fixture.Runs);
        var gate = fixture.NewGate(runs: runs);
        var drifts = new ConcurrentQueue<string>();
        gate.AttachAuthorityDriftHandler((_, reason) => drifts.Enqueue(reason));
        var live = (await runs.GetRunByIdAsync(runId))!;
        var otherArtifact = "sa1-" + new string('c', 64);
        await runs.RecordRunAsync(live with { StrategyArtifactId = otherArtifact });

        await using var refused = await gate.AcquireAsync(runId, otherArtifact, fixture.Account, "AAPL", () => 1_000m, default);

        refused.Refusal.Should().Contain("no longer matches");
        drifts.Should().ContainSingle().Which.Should().Contain(otherArtifact).And.Contain(fixture.ArtifactId);
    }

    [Fact]
    public async Task Authorization_RevocationRacingSubmits_NeverAdmitsAnOrderAfterTheRevocationCommits_AndPersists()
    {
        await using var fixture = await LiveGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request)).Success.Should().BeTrue();
        var runId = (await fixture.History.LoadAllAsync()).Single().TargetRunId!;
        var live = (await fixture.Runs.GetRunByIdAsync(runId))!;
        var (gate, artifactId, account) = (fixture.Gate, fixture.ArtifactId, fixture.Account);
        var revocationCommitted = 0;
        var admitted = 0;
        var admittedAfterCommit = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        async Task SubmitAsync()
        {
            for (var attempt = 0; attempt < 15; attempt++)
            {
                await using var lease = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, stop.Token);
                if (lease.Refusal is not null)
                    return;
                Interlocked.Increment(ref admitted);
                // The "dispatch" happens while the lease is held, as the OMS dispatches under it.
                await Task.Yield();
                if (Volatile.Read(ref revocationCommitted) != 0)
                    Interlocked.Increment(ref admittedAfterCommit);
            }
        }

        var submitters = Enumerable.Range(0, 6).Select(_ => Task.Run(SubmitAsync)).ToArray();
        await Task.Delay(20);
        var receipt = await gate.RevokeForRunAsync(live, "synthetic-reviewer", "Stop the run's trading", stop.Token);
        Volatile.Write(ref revocationCommitted, 1);
        await Task.WhenAll(submitters).WaitAsync(stop.Token);

        receipt.Should().NotBeNull();
        receipt!.Reason.Should().Be("Stop the run's trading");
        admittedAfterCommit.Should().Be(0, "no lease is granted once the revocation is written");
        await using (var after = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            after.Refusal.Should().Contain("revoked");
        // After a restart the revocation still stands.
        var restarted = fixture.NewGate();
        await using (var afterRestart = await restarted.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            afterRestart.Refusal.Should().Contain("revoked");
        (await restarted.CheckRunAsync(live, default)).State.Should().Be("Revoked");
    }

    [Fact]
    public async Task Retirement_RevokesTheRunsLiveAuthorization_WithTheReason_AndTheRevocationSurvivesRestart()
    {
        await using var fixture = await LiveGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request)).Success.Should().BeTrue();
        var promotion = (await fixture.History.LoadAllAsync()).Single();
        var runId = promotion.TargetRunId!;
        var store = new JsonlStrategyRetirementStore(fixture.Root);
        var runs = new OverlayRuns(fixture.Runs);
        var stops = 0;
        var retirement = new StrategyRetirementService(runs, store, fixture.History,
            stopRun: async (_, id, ct) =>
            {
                stops++;
                var open = (await runs.GetRunByIdAsync(id, ct))!;
                await runs.RecordRunAsync(open with { EndedAt = DateTimeOffset.UtcNow }, ct);
                return StoppedOutcome();
            },
            timeProvider: fixture.Clock,
            liveAuthorizations: fixture.NewGate(runs: runs));

        var result = await retirement.RetireAsync(runId, new RetireStrategyRunRequest("Decay", "Edge has gone."), LegacyScope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.Ok, string.Join("; ", result.Errors));
        stops.Should().Be(1);
        result.PostMortem!.RevokedLiveAuthorizationId.Should().Be(promotion.PromotionId);
        var restarted = fixture.NewGate(store, runs);
        var run = (await runs.GetRunByIdAsync(runId))!;
        (await restarted.CheckRunAsync(run, default)).State.Should().Be("Revoked");
        // The retained revocation names the retirement.
        var receipt = await restarted.RevokeForRunAsync(run, "someone-else", "A later reason", default);
        receipt!.Reason.Should().Be("Run retired (Decay): Edge has gone.");
        receipt.Actor.Should().Be("ops");
        (await new StrategyRetirementService(runs, store).GetAsync(runId, LegacyScope))!
            .RevokedLiveAuthorizationId.Should().Be(promotion.PromotionId, "the post-mortem records the revocation it made");
    }

    [Fact]
    public async Task Retirement_WhenTheGrantCannotBeRevoked_RetainsNoPostMortem_AndARetryRetires()
    {
        await using var fixture = await LiveGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request)).Success.Should().BeTrue();
        var runId = (await fixture.History.LoadAllAsync()).Single().TargetRunId!;
        var runs = new OverlayRuns(fixture.Runs);
        var live = (await runs.GetRunByIdAsync(runId))!;
        await runs.RecordRunAsync(live with { EndedAt = DateTimeOffset.UtcNow });
        var store = new JsonlStrategyRetirementStore(fixture.Root);
        var retirement = new StrategyRetirementService(runs, store, liveAuthorizations: fixture.NewGate(runs: runs));
        // A directory where the revocation record goes makes the revocation unreadable and unwritable.
        var blocker = Path.Combine(fixture.Root, "strategies", "authorization-revocations", Sha256Digest.ComputeUtf8(runId) + ".json");
        Directory.CreateDirectory(blocker);

        var refused = await retirement.RetireAsync(runId, new RetireStrategyRunRequest("Operator", "Desk closing."), LegacyScope, "ops");

        refused.Outcome.Should().Be(StrategyRetirementOutcome.RevocationFailed);
        refused.Errors.Should().Contain("The revocation record could not be written; see the host logs.");
        refused.Errors.Should().NotContain(error => error.Contains(fixture.Root), "host data paths never reach the caller");
        refused.PostMortem.Should().BeNull();
        (await store.LoadAsync()).PostMortems.Should().BeEmpty("nothing is retired while the grant stands");

        Directory.Delete(blocker);
        var retried = await retirement.RetireAsync(runId, new RetireStrategyRunRequest("Operator", "Desk closing."), LegacyScope, "ops");
        retried.Outcome.Should().Be(StrategyRetirementOutcome.Ok, string.Join("; ", retried.Errors));
        retried.PostMortem!.RevokedLiveAuthorizationId.Should().NotBeNull();
    }

    [Fact]
    public async Task Authorization_ReadsTheRetiredMarker_EvenWhenTheRevocationWasNeverWritten_AndReRetiringRevokes()
    {
        await using var fixture = await LiveGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request)).Success.Should().BeTrue();
        var runId = (await fixture.History.LoadAllAsync()).Single().TargetRunId!;
        var runs = new OverlayRuns(fixture.Runs);
        var live = (await runs.GetRunByIdAsync(runId))!;
        var store = new JsonlStrategyRetirementStore(fixture.Root);
        // A retirement interrupted after its post-mortem was kept and before its revocation.
        await store.AppendAsync(runId, _ => RetiredMarker(live));
        var gate = fixture.NewGate(store, runs);

        await using (var refused = await gate.AcquireAsync(runId, fixture.ArtifactId, fixture.Account, "AAPL", () => 1_000m, default))
            refused.Refusal.Should().Contain("retired");
        (await gate.CheckRunAsync(live, default)).State.Should().Be("Revoked");
        var withoutMarker = fixture.NewGate(runs: runs);
        (await withoutMarker.CheckRunAsync(live, default)).State.Should().Be("Active", "no revocation was written");

        // Retiring it again is a conflict that makes the revocation explicit.
        await runs.RecordRunAsync(live with { EndedAt = DateTimeOffset.UtcNow });
        var again = await new StrategyRetirementService(runs, store, liveAuthorizations: gate)
            .RetireAsync(runId, new RetireStrategyRunRequest("Decay", "Again."), LegacyScope, "ops");
        again.Outcome.Should().Be(StrategyRetirementOutcome.Conflict);
        var ended = (await runs.GetRunByIdAsync(runId))!;
        (await withoutMarker.CheckRunAsync(ended, default)).State.Should().Be("Revoked");
    }

    [Fact]
    public async Task Authorization_WithAnUnreadableRetirementRecord_FailsClosed_UntilTheStoreIsRestored()
    {
        await using var fixture = await LiveGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request)).Success.Should().BeTrue();
        var runId = (await fixture.History.LoadAllAsync()).Single().TargetRunId!;
        var live = (await fixture.Runs.GetRunByIdAsync(runId))!;
        var store = new JsonlStrategyRetirementStore(fixture.Root);
        var gate = fixture.NewGate(store);
        (await gate.CheckRunAsync(live, default)).State.Should().Be("Active");

        // A retirement wrote its post-mortem and was interrupted before its revocation, and the
        // line was then damaged on disk: it can no longer be read as this run's marker.
        var history = Path.Combine(fixture.Root, "strategies", "retirements", "retirements.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(history)!);
        await File.WriteAllTextAsync(history, "{\"postMortemId\":\"pm-1\",\"runId\":\"" + runId + "\",\"reas\n");

        var blocked = await gate.CheckRunAsync(live, default);
        blocked.State.Should().Be("Blocked");
        blocked.Reason.Should().Contain("cannot be ruled out");
        await using (var refused = await gate.AcquireAsync(runId, fixture.ArtifactId, fixture.Account, "AAPL", () => 1_000m, default))
            refused.Refusal.Should().Contain("cannot be ruled out");

        // Restoring the store restores the authorization; a readable marker of the run revokes it.
        File.Delete(history);
        (await gate.CheckRunAsync(live, default)).State.Should().Be("Active");
        await store.AppendAsync(runId, _ => RetiredMarker(live));
        (await gate.CheckRunAsync(live, default)).State.Should().Be("Revoked");
    }

    [Fact]
    public async Task RetirementStore_ReloadsAfterEveryChange_AndOtherwiseReusesItsLoad()
    {
        var root = Path.Combine(Path.GetTempPath(), "strategy-retirement-cache", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonlStrategyRetirementStore(root);
            var run = StrategyRunEntry.Start("s-1", "S", RunType.Paper);
            (await store.LoadAsync()).PostMortems.Should().BeEmpty();

            await store.AppendAsync(run.RunId, _ => RetiredMarker(run));
            var first = await store.LoadAsync();
            first.PostMortems.Should().ContainSingle();
            (await store.LoadAsync()).Should().BeSameAs(first, "an unchanged history is not parsed again");

            // Another writer (a second store, as another process) appends; then the file is damaged.
            var other = StrategyRunEntry.Start("s-2", "S", RunType.Paper);
            await new JsonlStrategyRetirementStore(root).AppendAsync(other.RunId, _ => RetiredMarker(other));
            (await store.LoadAsync()).PostMortems.Select(item => item.RunId).Should().Equal(run.RunId, other.RunId);
            var history = Path.Combine(root, "strategies", "retirements", "retirements.jsonl");
            await File.AppendAllTextAsync(history, "{\"truncated\n");
            (await store.LoadAsync()).UnreadableLines.Should().Be(1);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Retirement_HoldsTheRunAsRetiring_FromBeforeItsStopUntilItsPostMortemIsRetained()
    {
        var root = Path.Combine(Path.GetTempPath(), "strategy-retirement-hold", Guid.NewGuid().ToString("N"));
        try
        {
            var runs = new OverlayRuns(new StrategyRunStore());
            var open = StrategyRunEntry.Start("s-1", "S", RunType.Paper);
            await runs.RecordRunAsync(open);
            var store = new JsonlStrategyRetirementStore(root);
            var events = new List<string>();
            var retirement = new StrategyRetirementService(runs, store,
                stopRun: async (_, id, ct) =>
                {
                    events.Add("stop");
                    await runs.RecordRunAsync(open with { EndedAt = DateTimeOffset.UtcNow }, ct);
                    return StoppedOutcome();
                },
                holdRetiring: id =>
                {
                    events.Add("hold " + id);
                    return new Releaser(() => events.Add(
                        $"release (post-mortem retained: {store.LoadAsync().GetAwaiter().GetResult().PostMortems.Count == 1})"));
                });

            var result = await retirement.RetireAsync(open.RunId, new RetireStrategyRunRequest("Decay", "Edge has gone."), LegacyScope, "ops");

            result.Outcome.Should().Be(StrategyRetirementOutcome.Ok, string.Join("; ", result.Errors));
            events.Should().Equal($"hold {open.RunId}", "stop", "release (post-mortem retained: True)");

            // A refused retirement releases its hold too, so the run can be recovered.
            events.Clear();
            var other = StrategyRunEntry.Start("s-2", "S", RunType.Paper);
            await runs.RecordRunAsync(other);
            var failing = new StrategyRetirementService(runs, store,
                stopRun: (_, _, _) => Task.FromResult<VerifiedOperationOutcome?>(null),
                holdRetiring: id =>
                {
                    events.Add("hold " + id);
                    return new Releaser(() => events.Add("release"));
                });
            (await failing.RetireAsync(other.RunId, new RetireStrategyRunRequest("Decay", "Edge has gone."), LegacyScope, "ops"))
                .Outcome.Should().Be(StrategyRetirementOutcome.Conflict);
            events.Should().Equal($"hold {other.RunId}", "release");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A retained paper run, its artifact, and a promotion service whose live grants the gate enforces.</summary>
    private sealed class LiveGrantFixture : IAsyncDisposable
    {
        private readonly string _root;
        private readonly RehearsalBroker _broker;

        private LiveGrantFixture(string root, RehearsalBroker broker) => (_root, _broker) = (root, broker);

        public Guid Account { get; } = Guid.Parse("bec00700-f1a1-4000-8000-000000000002");
        public string ArtifactId { get; private set; } = "";
        public StrategyLiveAuthorizationService Gate { get; private set; } = null!;
        public PromotionService Promotions { get; private set; } = null!;
        public JsonlPromotionRecordStore History { get; private set; } = null!;
        public PromotionApprovalRequest Request { get; private set; } = null!;
        public string Root => _root;
        public RehearsalClock Clock { get; private set; } = null!;
        public StrategyRunStore Runs { get; private set; } = null!;
        public StrategyArtifactRegistry Registry { get; private set; } = null!;

        /// <summary>A second gate over the same retained state, as after a host restart.</summary>
        public StrategyLiveAuthorizationService NewGate(IStrategyRetirementStore? retirements = null, IStrategyRepository? runs = null) =>
            new(_root, runs ?? Runs, History, Registry, _broker, Clock, (id, _) => Task.FromResult(id == Account), retirements);

        public static async Task<LiveGrantFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "strategy-authorization-governance", Guid.NewGuid().ToString("N"));
            var fixture = new LiveGrantFixture(root, new RehearsalBroker());
            var account = fixture.Account;
            var now = DateTimeOffset.UtcNow;
            var clock = new RehearsalClock(now);
            fixture.Clock = clock;
            var registry = new StrategyArtifactRegistry(root);
            fixture.Registry = registry;
            var strategy = new BuyAndHoldLiveStrategy();
            var parameters = new Dictionary<string, string> { ["symbols"] = "AAPL", ["quantity"] = "10" };
            fixture.ArtifactId = await registry.RetainAsync(StrategyArtifact.FromCode(strategy.StrategyId, strategy, parameters,
                new BacktestRequest(new DateOnly(2025, 1, 6), new DateOnly(2025, 1, 7), Symbols: ["AAPL"])));
            var runs = new StrategyRunStore(new FileOperationalCaseHistoryStore(root));
            fixture.Runs = runs;
            fixture.History = new JsonlPromotionRecordStore(Path.Combine(root, "promotions"), NullLogger<JsonlPromotionRecordStore>.Instance);
            var paper = (StrategyRunEntry.StartForFundAccount(strategy.StrategyId, strategy.Name, RunType.Paper,
                account, parameterSet: parameters).WithStrategyArtifact(fixture.ArtifactId).Complete(BuildPassingResult()) with
            {
                WalkForwardEvidence = new(1.1d, 0.08m, 0.85d, 6, now, "synthetic")
            }).AsTestedRevision();
            await runs.RecordRunAsync(paper);
            var controls = new ExecutionOperatorControlService(new(Path.Combine(root, "controls")),
                NullLogger<ExecutionOperatorControlService>.Instance);
            var allow = await controls.CreateManualOverrideAsync(new(ExecutionManualOverrideKinds.AllowLivePromotion,
                "Synthetic approval", "synthetic-reviewer", StrategyId: paper.StrategyId, RunId: paper.RunId));
            fixture.Gate = new StrategyLiveAuthorizationService(root, runs, fixture.History, registry, fixture._broker, clock,
                (id, _) => Task.FromResult(id == account));
            fixture.Promotions = new PromotionService(runs, new(), fixture.History, NullLogger<PromotionService>.Instance,
                controls, brokerageConfiguration: CreateLiveBrokerageConfiguration(),
                trustEvidenceProvider: new PromotionTrustEvidenceStub(), liveAuthorizations: fixture.Gate,
                walkForwardReports: TestWalkForwardReportStore.Shared);
            fixture.Request = RehearsalApproval(paper.RunId, RunType.Live, allow.OverrideId) with
            {
                LiveAuthorization = new(fixture.ArtifactId, ["AAPL"], 1_200m, "USD", now.AddHours(1))
            };
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            await _broker.DisposeAsync();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    /// <summary>
    /// Run records rewritten in memory over the durable store, which accepts only real lifecycle
    /// progressions; the authorization and retirement read runs only through this seam.
    /// </summary>
    private sealed class OverlayRuns(IStrategyRepository inner) : IStrategyRepository
    {
        private readonly ConcurrentDictionary<string, StrategyRunEntry> _overrides = new(StringComparer.Ordinal);

        public Task RecordRunAsync(StrategyRunEntry entry, CancellationToken ct = default)
        {
            _overrides[entry.RunId] = entry;
            return Task.CompletedTask;
        }

        public IAsyncEnumerable<StrategyRunEntry> GetRunsAsync(string strategyId, CancellationToken ct = default) =>
            inner.GetRunsAsync(strategyId, ct);

        public Task<StrategyRunEntry?> GetLatestRunAsync(string strategyId, CancellationToken ct = default) =>
            inner.GetLatestRunAsync(strategyId, ct);

        public async Task<StrategyRunEntry?> GetRunByIdAsync(string runId, CancellationToken ct = default) =>
            _overrides.TryGetValue(runId, out var entry) ? entry : await inner.GetRunByIdAsync(runId, ct);
    }

    private static StrategyRunPostMortem RetiredMarker(StrategyRunEntry run) => new(
        $"pm-{Guid.NewGuid():N}", run.RunId, run.StrategyId, run.StrategyName, run.RunType.ToString(), run.StrategyArtifactId,
        null, null, StrategyRetirementReasons.Decay, "Edge has gone.", "ops", DateTimeOffset.UtcNow, false, null, [], null,
        new StrategyRunRealizedSummary(run.StartedAt, run.EndedAt, null, null, null, null, null, 0, null));

    private static VerifiedOperationOutcome StoppedOutcome() => new(
        "op-stop", "stop", OperationTerminalState.Succeeded, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, null,
        [], [], [], [], []);
}
