using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Run governance on a live grant: the run's own loss limit, revocation and pause when the run's
/// authority drifts, and retirement withdrawing the run's authority for good.
/// </summary>
public sealed partial class LiveTradingEngineTests
{
    private static readonly StrategyRunReadScope LegacyScope = new(null, null);

    [Fact]
    public async Task Authorization_RunLossLimit_RefusesOpeningOrdersAtTheLimit_AndAlwaysAllowsReductions()
    {
        await using var fixture = await BudgetGrantFixture.CreateAsync();
        var (gate, promotions, history, request, artifactId, account) =
            (fixture.Gate, fixture.Promotions, fixture.History, fixture.Request, fixture.ArtifactId, fixture.Account);

        var zeroLimit = await promotions.ApproveAsync(request with
        {
            LiveAuthorization = request.LiveAuthorization! with { MaxRunLoss = 0m }
        });
        zeroLimit.Success.Should().BeFalse();
        zeroLimit.Reason.Should().Contain("run loss limit");

        var approval = await promotions.ApproveAsync(request with
        {
            LiveAuthorization = request.LiveAuthorization! with { MaxRunLoss = 500m }
        });
        approval.Success.Should().BeTrue(approval.Reason);
        var retained = (await history.LoadAllAsync()).Should().ContainSingle().Subject;
        retained.LiveAuthorization!.MaxRunLoss.Should().Be(500m, "the approver's loss limit is retained with the grant");
        retained.LiveAuthorization.MaxGrossExposure.Should().BeNull();
        var runId = retained.TargetRunId!;
        // The run's book started with 10,000 and spent 9,000 (and 1 of commission) on 90 shares.
        var book = new StrategyRunBookBalance(10_000m, 999m);
        IReadOnlyList<StrategyRunHolding> held = [new("AAPL", 90m, 1m)];
        static LiveStrategyOrderTerms Order(string id, OrderSide side, decimal quantity, decimal mark, decimal? bid = null) =>
            new(id, side, quantity, _ => mark)
            {
                MarkUsdPriceForSide = (_, exitSide) => exitSide == OrderSide.Sell ? bid ?? mark : mark
            };

        // No exposure source: the run's result cannot be measured and an order cannot be classified.
        await using (var unmeasured = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-new", OrderSide.Buy, 10m, 100m)))
            unmeasured.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Unmeasurable);

        var source = new FakeExposureSource();
        gate.AttachRunExposureSource(source);
        source.Snapshots[runId] = new(held, []) { Balance = book };
        await using (var flat = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-new", OrderSide.Buy, 10m, 100m)))
            flat.Refusal.Should().BeNull("999 + 90 x 100 - 10,000 = -1 lost, inside 500");
        await using (var nearLimit = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-new", OrderSide.Buy, 10m, 100m, bid: 94.47m)))
            nearLimit.Refusal.Should().BeNull("marked at the 94.47 bid the run has lost 498.70");
        await using (var atLimit = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-new", OrderSide.Buy, 10m, 100m, bid: 94.45m)))
        {
            atLimit.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Reached,
                "a long is marked at what selling it fetches: 999 + 90 x 94.45 - 10,000 = -500.50");
            atLimit.Refusal.Should().Contain("loss limit");
        }

        // At the limit the run may still reduce what it holds, including without a measurable result.
        await using (var exit = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 900m, default,
            Order("order-exit", OrderSide.Sell, 90m, 100m, bid: 50m)))
            exit.Refusal.Should().BeNull("a reduction is always allowed");
        source.Snapshots[runId] = new(held, []);
        await using (var exitWithoutBalance = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 900m, default,
            Order("order-exit", OrderSide.Sell, 90m, 100m)))
            exitWithoutBalance.Refusal.Should().BeNull("a reduction needs no measured result");
        await using (var openWithoutBalance = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-new", OrderSide.Buy, 10m, 100m)))
            openWithoutBalance.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Unmeasurable);

        // Stacked exits share the holding: with a working sell of 90 already closing it, a further
        // sell opens a short and is refused once the limit is reached.
        source.Snapshots[runId] = new(held, [new("order-exit-1", "AAPL", -90m, null)]) { Balance = book };
        await using (var stacked = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 500m, default,
            Order("order-exit-2", OrderSide.Sell, 5m, 100m, bid: 90m)))
            stacked.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Reached);

        // A held symbol without a fresh mark, or an order without terms, cannot be checked.
        source.Snapshots[runId] = new([.. held, new("MSFT", 5m, 1m)], []) { Balance = book };
        await using (var unmarked = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            new LiveStrategyOrderTerms("order-new", OrderSide.Buy, 10m, symbol => symbol == "AAPL" ? 100m : null)))
            unmarked.Refusal.Should().Contain("MSFT");
        await using (var noTerms = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            noTerms.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Unmeasurable);
    }

    [Fact]
    public async Task Authorization_RunLossLimit_ForARunWithoutItsOwnBook_LetsExitsOfItsObservedHoldingThrough()
    {
        await using var fixture = await BudgetGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request with
        {
            LiveAuthorization = fixture.Request.LiveAuthorization! with { MaxRunLoss = 500m, MaxGrossExposure = 2_000m }
        })).Success.Should().BeTrue();
        var runId = (await fixture.History.LoadAllAsync()).Single().TargetRunId!;
        var (gate, artifactId, account) = (fixture.Gate, fixture.ArtifactId, fixture.Account);
        static LiveStrategyOrderTerms Order(string id, OrderSide side, decimal quantity) => new(id, side, quantity, _ => 100m);
        var source = new FakeExposureSource();
        gate.AttachRunExposureSource(source);

        // Restored after a restart: no run book, and nothing observed either. Every order, exits
        // included, is refused, because none can be told apart from an opening order.
        await using (var trapped = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 900m, default,
            Order("order-exit", OrderSide.Sell, 9m)))
            trapped.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Unmeasurable);

        // The restored run observes the 90 shares it trades against, with a 40-share exit working.
        source.ReductionBases[runId] = new([new("AAPL", 90m, 1m)], [new("order-exit-1", "AAPL", -40m, null)]);
        await using (var exit = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-exit-2", OrderSide.Sell, 10m)))
            exit.Refusal.Should().BeNull("the rest of the observed holding may still be sold, under both run limits");
        await using (var replacement = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 900m, default,
            Order("order-exit-1", OrderSide.Sell, 9m)))
            replacement.Refusal.Should().BeNull("replacing the working exit is still a reduction");
        await using (var rest = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-exit-3", OrderSide.Sell, 50m)))
            rest.Refusal.Should().BeNull("40 working + 50 = the whole 90 observed");
        await using (var opensShort = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-exit-3", OrderSide.Sell, 51m)))
            opensShort.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Unmeasurable, "40 working + 51 would sell a share the run does not hold");
        await using (var opening = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 100m, default,
            Order("order-new", OrderSide.Buy, 1m)))
            opening.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Unmeasurable, "the run's own result cannot be measured");

        // A run that keeps its own book is classified from that book, never the observation: flat
        // and 1,000 down, its sell opens a short and is refused at the limit.
        source.Snapshots[runId] = new([], []) { Balance = new(10_000m, 9_000m) };
        await using (var fromBook = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default,
            Order("order-exit-2", OrderSide.Sell, 10m)))
            fromBook.ReasonCode.Should().Be(StrategyRunLossLimitCodes.Reached);
    }

    [Fact]
    public async Task Authorization_WithoutRunLossLimit_RetainsGrantJsonWithoutTheField()
    {
        await using var fixture = await BudgetGrantFixture.CreateAsync();
        (await fixture.Promotions.ApproveAsync(fixture.Request)).Success.Should().BeTrue();
        var retained = (await fixture.History.LoadAllAsync()).Should().ContainSingle().Subject;
        retained.LiveAuthorization!.MaxRunLoss.Should().BeNull();

        var stored = string.Concat(Directory.EnumerateFiles(Path.Combine(fixture.Root, "promotions"), "*", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        stored.Should().Contain("maxOrderNotional", "the grant is retained");
        stored.Should().NotContainEquivalentOf("maxRunLoss", "an unset limit is not written, so older readers see the grant unchanged");
    }

    [Fact]
    public void RunBook_SnapshotBook_ReadsHoldingsWithCashAndStartingCapital()
    {
        var book = new Meridian.Strategies.Live.LiveRunBook(10_000m, "acct", null);
        book.ApplyFill(new Meridian.Backtesting.Sdk.FillEvent(Guid.NewGuid(), Guid.NewGuid(), "AAPL", 10, 100m, 1m,
            DateTimeOffset.UtcNow, "acct"), 1m);
        book.ApplyFinancingCharge(2m);

        var (holdings, balance) = book.SnapshotBook();

        holdings.Should().ContainSingle().Which.Quantity.Should().Be(10m);
        balance.Should().Be(new StrategyRunBookBalance(10_000m, 10_000m - 1_000m - 1m - 2m));
    }

    [Fact]
    public async Task Authorization_ExpiredOrDriftedArtifact_AsksForAPauseWithTheReason_ButARevocationDoesNot()
    {
        await using var fixture = await BudgetGrantFixture.CreateAsync();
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
        await using var fixture = await BudgetGrantFixture.CreateAsync();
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
        await using var fixture = await BudgetGrantFixture.CreateAsync();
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
        await using var fixture = await BudgetGrantFixture.CreateAsync();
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
        await using var fixture = await BudgetGrantFixture.CreateAsync();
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
        await using var fixture = await BudgetGrantFixture.CreateAsync();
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
        await using var fixture = await BudgetGrantFixture.CreateAsync();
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
