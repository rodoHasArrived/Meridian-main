using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Operations;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Live.Strategies;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Serialization;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A live grant's optional capital budget limits one run's own gross exposure, so two promoted
/// runs on one account cannot both spend the same buying power.
/// </summary>
public sealed class StrategyRunCapitalBudgetTests
{
    private static readonly Func<string, decimal?> Marks = symbol => symbol switch
    {
        "AAPL" => 100m,
        "MSFT" => 200m,
        _ => null
    };

    private static StrategyRunExposureSnapshot Exposure(
        IReadOnlyList<StrategyRunHolding>? holdings = null, IReadOnlyList<StrategyRunWorkingOrder>? working = null) =>
        new(holdings ?? [], working ?? []);

    [Fact]
    public void OpeningOrder_WithinBudget_IsAllowed()
    {
        // Held 20 AAPL at 100 = 2,000; working buy 5 MSFT at 200 = 1,000; new buy 10 AAPL = 1,000. 4,000 <= 4,000.
        var exposure = Exposure([new("AAPL", 20m, 1m)], [new("w-1", "MSFT", 5m, null)]);

        StrategyRunCapitalBudget.Evaluate(4_000m, exposure, "AAPL", OrderSide.Buy, 10m, "new", 1_000m, Marks)
            .Should().BeNull();
    }

    [Fact]
    public void OpeningOrder_BeyondBudget_IsRefusedWithTheExceededCode()
    {
        var exposure = Exposure([new("AAPL", 20m, 1m)], [new("w-1", "MSFT", 5m, null)]);

        var refusal = StrategyRunCapitalBudget.Evaluate(3_999.99m, exposure, "AAPL", OrderSide.Buy, 10m, "new", 1_000m, Marks);

        refusal.Should().NotBeNull();
        refusal!.Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Exceeded);
        refusal.Value.Reason.Should().Contain("4000").And.Contain("3999.99");
    }

    [Fact]
    public void Reduction_IsAlwaysAllowed_EvenWhenTheRunIsAlreadyOverItsBudget()
    {
        var exposure = Exposure([new("AAPL", 100m, 1m)]);

        StrategyRunCapitalBudget.Evaluate(1m, exposure, "AAPL", OrderSide.Sell, 100m, "exit", 10_000m, Marks)
            .Should().BeNull("selling what the run holds only lowers its exposure");
        StrategyRunCapitalBudget.Evaluate(1m, exposure, "AAPL", OrderSide.Sell, 100m, "exit", 10_000m, static _ => null)
            .Should().BeNull("a pure reduction needs no marks");
    }

    [Fact]
    public void Reversal_CountsOnlyTheOpeningPart()
    {
        // Long 10 AAPL (1,000); selling 30 closes 10 and opens 20 short (2,000 of the 3,000 notional).
        var exposure = Exposure([new("AAPL", 10m, 1m)]);

        StrategyRunCapitalBudget.Evaluate(3_000m, exposure, "AAPL", OrderSide.Sell, 30m, "flip", 3_000m, Marks)
            .Should().BeNull("1,000 held + 2,000 opening = 3,000");
        StrategyRunCapitalBudget.Evaluate(2_999m, exposure, "AAPL", OrderSide.Sell, 30m, "flip", 3_000m, Marks)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Exceeded);
    }

    [Fact]
    public void Reduction_AlreadyClaimedByAnotherWorkingExit_OpensExposure()
    {
        // Long 10 AAPL with a working sell of 10: a second sell of 10 would open a short.
        var exposure = Exposure([new("AAPL", 10m, 1m)], [new("exit-1", "AAPL", -10m, null)]);

        StrategyRunCapitalBudget.Evaluate(1_500m, exposure, "AAPL", OrderSide.Sell, 10m, "exit-2", 1_000m, Marks)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Exceeded, "1,000 held + 1,000 opening short > 1,500");
    }

    [Fact]
    public void StackedWorkingExits_ShareTheHoldingOnce_SoEachFurtherExitOpensExposure()
    {
        // Long 100 AAPL (10,000) with working sells S1 and S2 of 100 each. S1 closes the holding;
        // S2 would open a 100-share short (10,000). Current = 20,000, so a third sell of 100 takes
        // the run to 30,000. Valuing each working sell against the whole holding would count both
        // S1 and S2 as zero and let every further sell through.
        var exposure = Exposure([new("AAPL", 100m, 1m)], [new("S1", "AAPL", -100m, null), new("S2", "AAPL", -100m, null)]);

        var refusal = StrategyRunCapitalBudget.Evaluate(20_000m, exposure, "AAPL", OrderSide.Sell, 100m, "S3", 10_000m, Marks);

        refusal.Should().NotBeNull();
        refusal!.Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Exceeded);
        refusal.Value.Reason.Should().Contain("30000");
        StrategyRunCapitalBudget.Evaluate(30_000m, exposure, "AAPL", OrderSide.Sell, 100m, "S3", 10_000m, Marks)
            .Should().BeNull("30,000 fits a 30,000 budget");
    }

    [Fact]
    public void WorkingExits_SmallerThanTheHolding_LeaveTheRestReducible()
    {
        // Long 100 AAPL with working sells of 30 and 50: 20 shares remain to close, so a sell of 20
        // is a pure reduction and a sell of 25 opens only 5 (500).
        var exposure = Exposure([new("AAPL", 100m, 1m)], [new("S1", "AAPL", -30m, null), new("S2", "AAPL", -50m, null)]);

        StrategyRunCapitalBudget.Evaluate(1m, exposure, "AAPL", OrderSide.Sell, 20m, "S3", 2_000m, Marks)
            .Should().BeNull("the last 20 shares of the holding are still the run's to close");
        StrategyRunCapitalBudget.Evaluate(10_500m, exposure, "AAPL", OrderSide.Sell, 25m, "S3", 2_500m, Marks)
            .Should().BeNull("10,000 held + 500 opening = 10,500");
        StrategyRunCapitalBudget.Evaluate(10_499m, exposure, "AAPL", OrderSide.Sell, 25m, "S3", 2_500m, Marks)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Exceeded);
    }

    [Fact]
    public void TheOrderBeingAuthorized_IsNotCountedTwice()
    {
        // The run tracks the order it is placing as working; it must not count against itself.
        var exposure = Exposure([], [new("new", "AAPL", 10m, null)]);

        StrategyRunCapitalBudget.Evaluate(1_000m, exposure, "AAPL", OrderSide.Buy, 10m, "new", 1_000m, Marks)
            .Should().BeNull();
    }

    [Fact]
    public void WorkingLimitOrder_IsValuedAtTheDearerOfMarkAndLimit()
    {
        var exposure = Exposure([], [new("w-1", "AAPL", 10m, 150m)]);

        StrategyRunCapitalBudget.Evaluate(1_499m, exposure, "MSFT", OrderSide.Buy, 1m, "new", 0.01m, Marks)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Exceeded, "10 x 150 = 1,500 working");
    }

    [Fact]
    public void UnmeasurableExposure_RefusesAnOpeningOrder()
    {
        StrategyRunCapitalBudget.Evaluate(1_000_000m, null, "AAPL", OrderSide.Buy, 1m, "new", 100m, Marks)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Unmeasurable, "no run-scoped book is available");
        StrategyRunCapitalBudget.Evaluate(1_000_000m, Exposure(), "AAPL", null, 1m, "new", 100m, Marks)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Unmeasurable, "the caller gave no order terms");
        StrategyRunCapitalBudget.Evaluate(1_000_000m, Exposure([new("TSLA", 1m, 1m)]), "AAPL", OrderSide.Buy, 1m, "new", 100m, Marks)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Unmeasurable, "a held symbol has no fresh mark");
    }

    [Fact]
    public void WithoutARunBook_AReductionOfTheObservedHoldingFits_AndAnythingElseIsUnmeasurable()
    {
        // A recovered run keeps no book of its own; it observes 90 shares and has a 40-share exit working.
        var observed = Exposure([new("AAPL", 90m, 1m)], [new("w-exit", "AAPL", -40m, null)]);

        StrategyRunCapitalBudget.Evaluate(1m, null, "AAPL", OrderSide.Sell, 50m, "new", 5_000m, Marks, observed)
            .Should().BeNull("50 more of the 90 observed shares only reduces the holding");
        StrategyRunCapitalBudget.Evaluate(1_000_000m, null, "AAPL", OrderSide.Sell, 51m, "new", 5_100m, Marks, observed)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Unmeasurable, "one share beyond the holding opens a short");
        StrategyRunCapitalBudget.Evaluate(1_000_000m, null, "AAPL", OrderSide.Buy, 1m, "new", 100m, Marks, observed)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Unmeasurable, "the run's own exposure is unknown");
        StrategyRunCapitalBudget.Evaluate(1_000_000m, null, "AAPL", OrderSide.Sell, 1m, "new", 100m, Marks)!
            .Value.Code.Should().Be(StrategyRunCapitalBudgetCodes.Unmeasurable, "without observed holdings nothing is a reduction");
    }

    [Fact]
    public void RecordRetainedBeforeTheBudgetExisted_ReadsAsUnbudgeted_AndIsRewrittenUnchanged()
    {
        // A promotion record as written before the capital budget field existed.
        const string retained = """
            {"promotionId":"p-legacy","strategyId":"s","strategyName":"S","sourceRunType":"Paper","targetRunType":"Live",
            "sourceRunId":"paper-1","targetRunId":"live-1","qualifyingSharpe":1.2,"qualifyingMaxDrawdownPercent":0.1,
            "qualifyingTotalReturn":0.05,"decision":"Approved","promotedAt":"2026-11-30T12:00:00+00:00",
            "liveAuthorization":{"fundAccountId":"bec00700-f1a1-4000-8000-000000000002","gatewayId":"alpaca",
            "brokerScope":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","allowedSymbols":["AAPL"],
            "maxOrderNotional":1200,"currency":"USD","expiresAt":"2026-12-31T00:00:00+00:00"}}
            """;

        var record = JsonSerializer.Deserialize(retained, PromotionRecordJsonContext.Default.StrategyPromotionRecord)!;

        record.LiveAuthorization.Should().NotBeNull();
        record.LiveAuthorization!.MaxGrossExposure.Should().BeNull("a retained grant had no capital budget");
        record.LiveAuthorization.MaxOrderNotional.Should().Be(1_200m);
        record.LiveAuthorization.AllowedSymbols.Should().Equal("AAPL");
        JsonSerializer.Serialize(record, PromotionRecordJsonContext.Default.StrategyPromotionRecord)
            .Should().NotContain("maxGrossExposure", "rewriting the record adds no budget");
    }

    [Fact]
    public void GrantWithoutBudget_KeepsItsRetainedJsonShape_AndOldRecordsReadAsUnbudgeted()
    {
        var grant = new StrategyLiveAuthorization(Guid.Parse("bec00700-f1a1-4000-8000-000000000002"), "alpaca",
            new string('a', 64), ["AAPL"], 1_200m, "USD", DateTimeOffset.Parse("2026-12-31T00:00:00Z"));
        var record = new StrategyPromotionRecord("p-1", "s", "S", RunType.Paper, RunType.Live, "paper-1", "live-1",
            1d, 0.1m, 0.1m, PromotionDecisionKinds.Approved, DateTimeOffset.Parse("2026-12-01T00:00:00Z"))
        { LiveAuthorization = grant };

        var unbudgeted = JsonSerializer.Serialize(record, PromotionRecordJsonContext.Default.StrategyPromotionRecord);
        unbudgeted.Should().NotContain("maxGrossExposure", "an unbudgeted grant is written exactly as before");
        JsonSerializer.Deserialize(unbudgeted, PromotionRecordJsonContext.Default.StrategyPromotionRecord)!
            .LiveAuthorization!.MaxGrossExposure.Should().BeNull();

        var budgeted = record with { LiveAuthorization = grant with { MaxGrossExposure = 25_000m } };
        var json = JsonSerializer.Serialize(budgeted, PromotionRecordJsonContext.Default.StrategyPromotionRecord);
        json.Should().Contain("\"maxGrossExposure\":25000");
        JsonSerializer.Deserialize(json, PromotionRecordJsonContext.Default.StrategyPromotionRecord)!
            .LiveAuthorization!.MaxGrossExposure.Should().Be(25_000m);
    }
}

public sealed partial class LiveTradingEngineTests
{
    [Fact]
    public async Task Authorization_CapitalBudget_LimitsTheRunsOwnExposure_AndFailsClosedWhenUnmeasurable()
    {
        await using var fixture = await BudgetGrantFixture.CreateAsync();
        var (gate, promotions, history, request, artifactId, account) =
            (fixture.Gate, fixture.Promotions, fixture.History, fixture.Request, fixture.ArtifactId, fixture.Account);

        var zeroBudget = await promotions.ApproveAsync(request with
        {
            LiveAuthorization = request.LiveAuthorization! with { MaxGrossExposure = 0m }
        });
        zeroBudget.Success.Should().BeFalse();
        zeroBudget.Reason.Should().Contain("capital budget");

        var approval = await promotions.ApproveAsync(request with
        {
            LiveAuthorization = request.LiveAuthorization! with { MaxGrossExposure = 2_500m }
        });
        approval.Success.Should().BeTrue(approval.Reason);
        var retained = (await history.LoadAllAsync()).Should().ContainSingle().Subject;
        retained.LiveAuthorization!.MaxGrossExposure.Should().Be(2_500m, "the approver's budget is retained with the grant");
        var runId = retained.TargetRunId!;
        LiveStrategyOrderTerms Buy(decimal quantity) => new("order-new", OrderSide.Buy, quantity, static _ => 100m);

        // No exposure source attached yet: an opening order cannot be checked and is refused.
        await using (var unmeasured = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default, Buy(10m)))
        {
            unmeasured.Refusal.Should().Contain("capital budget");
            unmeasured.ReasonCode.Should().Be(StrategyRunCapitalBudgetCodes.Unmeasurable);
        }

        var source = new FakeExposureSource();
        gate.AttachRunExposureSource(source);
        source.Snapshots[runId] = new([new("AAPL", 10m, 1m)], []);
        await using (var within = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default, Buy(10m)))
            within.Refusal.Should().BeNull("1,000 held + 1,000 opening <= 2,500");
        source.Snapshots[runId] = new([new("AAPL", 14m, 1m)], []);
        await using (var beyond = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_200m, default, Buy(12m)))
        {
            beyond.Refusal.Should().Contain("capital budget");
            beyond.ReasonCode.Should().Be(StrategyRunCapitalBudgetCodes.Exceeded, "1,400 held + 1,200 opening > 2,500");
        }
        await using (var exit = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_200m, default,
            new LiveStrategyOrderTerms("order-exit", OrderSide.Sell, 12m, static _ => 100m)))
            exit.Refusal.Should().BeNull("a reduction is always allowed");
        // Stacked exits share the holding: with one working sell of 14 already closing it, a
        // further sell of 12 opens a 1,200 short on top of 1,400 held, over the 2,500 budget.
        source.Snapshots[runId] = new([new("AAPL", 14m, 1m)], [new("order-exit-1", "AAPL", -14m, null)]);
        await using (var stacked = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_200m, default,
            new LiveStrategyOrderTerms("order-exit-2", OrderSide.Sell, 12m, static _ => 100m)))
            stacked.ReasonCode.Should().Be(StrategyRunCapitalBudgetCodes.Exceeded);
        await using (var noTerms = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_000m, default))
            noTerms.ReasonCode.Should().Be(StrategyRunCapitalBudgetCodes.Unmeasurable, "without terms an order cannot be classified");
        await using (var overOrderCeiling = await gate.AcquireAsync(runId, artifactId, account, "AAPL", () => 1_201m, default, Buy(1m)))
        {
            overOrderCeiling.Refusal.Should().Contain("per-order notional");
            overOrderCeiling.ReasonCode.Should().BeNull("the per-order ceiling keeps its generic code");
        }
    }

    [Fact]
    public async Task Authorization_WithoutCapitalBudget_AdmitsAsBefore_WithNoExposureSourceOrTerms()
    {
        await using var fixture = await BudgetGrantFixture.CreateAsync();
        var approval = await fixture.Promotions.ApproveAsync(fixture.Request);
        approval.Success.Should().BeTrue(approval.Reason);
        var retained = (await fixture.History.LoadAllAsync()).Should().ContainSingle().Subject;
        retained.LiveAuthorization!.MaxGrossExposure.Should().BeNull();
        var runId = retained.TargetRunId!;

        // No exposure source is attached and no terms are given: an unbudgeted grant needs neither.
        await using (var noTerms = await fixture.Gate.AcquireAsync(runId, fixture.ArtifactId, fixture.Account, "AAPL", () => 1_200m, default))
        {
            noTerms.Refusal.Should().BeNull();
            noTerms.ReasonCode.Should().BeNull();
        }
        await using (var opening = await fixture.Gate.AcquireAsync(runId, fixture.ArtifactId, fixture.Account, "AAPL", () => 1_200m, default,
            new LiveStrategyOrderTerms("order-new", OrderSide.Buy, 12m, static _ => null)))
            opening.Refusal.Should().BeNull("without a budget no run exposure or mark is needed");
        await using (var overOrderCeiling = await fixture.Gate.AcquireAsync(runId, fixture.ArtifactId, fixture.Account, "AAPL", () => 1_201m, default))
        {
            overOrderCeiling.Refusal.Should().Contain("per-order notional", "the per-order ceiling still applies");
            overOrderCeiling.ReasonCode.Should().BeNull();
        }
    }

    /// <summary>A retained paper run, its artifact, and a promotion service whose live grants the gate enforces.</summary>
    private sealed class BudgetGrantFixture : IAsyncDisposable
    {
        private readonly string _root;
        private readonly RehearsalBroker _broker;

        private BudgetGrantFixture(string root, RehearsalBroker broker) => (_root, _broker) = (root, broker);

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

        public static async Task<BudgetGrantFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "strategy-authorization-budget", Guid.NewGuid().ToString("N"));
            var fixture = new BudgetGrantFixture(root, new RehearsalBroker());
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

    private sealed class FakeExposureSource : IStrategyRunExposureSource
    {
        public Dictionary<string, StrategyRunExposureSnapshot> Snapshots { get; } = new(StringComparer.Ordinal);

        public StrategyRunExposureSnapshot? CaptureRunExposure(string runId) => Snapshots.GetValueOrDefault(runId);

        /// <summary>The observed holdings of runs without a book of their own.</summary>
        public Dictionary<string, StrategyRunExposureSnapshot> ReductionBases { get; } = new(StringComparer.Ordinal);

        public StrategyRunExposureSnapshot? CaptureRunReductionBasis(string runId) => ReductionBases.GetValueOrDefault(runId);
    }
}
