using FluentAssertions;
using Meridian.Backtesting.Interop;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The promotion evaluation shows whether a run's behaviour reproduces in another engine, read
/// from the latest cross-engine reconciliation retained for the run. It is evidence only.
/// </summary>
public sealed partial class PromotionServiceTests
{
    private static readonly EngineIdentity NativeEngine = new(ExternalComponentCatalog.MeridianNative.Id, "1.0.0", null);
    private static readonly EngineIdentity NautilusEngine = new(ExternalComponentCatalog.NautilusTrader.Id, "1.220.0", "2");

    [Fact]
    public async Task EvaluateAsync_WithNoRetainedReconciliation_ShowsTheRunAsNotChecked()
    {
        var root = CreateTempRoot();
        var (service, _, store) = CrossEngineService(root);
        var run = await RecordPromotableBacktestAsync(store, BuildPassingResult());

        var evaluation = await service.EvaluateAsync(run.RunId);

        evaluation.CrossEngineReproduction.Should().NotBeNull();
        evaluation.CrossEngineReproduction!.Status.Should().Be(CrossEngineReproductionStatuses.NotChecked);
        evaluation.CrossEngineReproduction.Statement.Should().StartWith("Not checked");
        evaluation.CrossEngineReproduction.Engine.Should().BeNull();
    }

    [Fact]
    public async Task EvaluateAsync_WhenTheLatestReconciliationAgrees_SaysItReproducesWithinToleranceAndGatesNothing()
    {
        var root = CreateTempRoot();
        var (service, reproductions, store) = CrossEngineService(root);
        var plain = new PromotionService(store, new BacktestToLivePromoter(),
            new JsonlPromotionRecordStore(Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance),
            NullLogger<PromotionService>.Instance);
        var run = await RecordPromotableBacktestAsync(store, BuildPassingResult());
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        await CrossEngineReproductionRecords.RetainAsync(reproductions, run.RunId, Reconciliation(disagree: true), clock,
            scenario: SyntheticEngineScenarios.RoundTrip());
        clock.Now = clock.Now.AddHours(1);
        var agreed = await CrossEngineReproductionRecords.RetainAsync(reproductions, run.RunId,
            Reconciliation(disagree: false) with { PriceTolerance = 0.01m, CashTolerance = 0.05m }, clock,
            scenario: SyntheticEngineScenarios.RoundTrip());
        await CrossEngineReproductionRecords.RetainAsync(reproductions, "another-run", Reconciliation(disagree: true), clock);

        var evaluation = await service.EvaluateAsync(run.RunId);
        var unbadged = await plain.EvaluateAsync(run.RunId);

        var badge = evaluation.CrossEngineReproduction!;
        badge.Status.Should().Be(CrossEngineReproductionStatuses.Reproduces, "the later reconciliation of this run agrees");
        badge.Engine.Should().Be("NautilusTrader backtest engine");
        badge.EngineIdentity.Should().Be(NautilusEngine.ToString());
        badge.Statement.Should().Be("Reproduces in NautilusTrader backtest engine within tolerance on synthetic scenario synthetic.round-trip.");
        badge.RecordedAt.Should().Be(clock.Now);
        badge.SyntheticScenario.Should().BeTrue();
        agreed.PriceTolerance.Should().Be(0.01m, "the record states the tolerances the reconciliation was made with");
        agreed.CashTolerance.Should().Be(0.05m);

        unbadged.CrossEngineReproduction!.Status.Should().Be(CrossEngineReproductionStatuses.NotChecked);
        evaluation.IsEligible.Should().Be(unbadged.IsEligible, "a reproduction badge is never a gate");
        evaluation.BlockingReasons.Should().BeEquivalentTo(unbadged.BlockingReasons);
        evaluation.ApprovalBlockers.Should().BeEquivalentTo(unbadged.ApprovalBlockers);
    }

    [Fact]
    public async Task EvaluateAsync_WhenTheReconciliationDiffers_NamesTheDifferencesUnexplainedFirst()
    {
        var root = CreateTempRoot();
        var (service, reproductions, store) = CrossEngineService(root);
        var run = await RecordPromotableBacktestAsync(store, BuildPassingResult());
        await CrossEngineReproductionRecords.RetainAsync(reproductions, run.RunId, Reconciliation(disagree: true), TimeProvider.System);

        var evaluation = await service.EvaluateAsync(run.RunId);

        var badge = evaluation.CrossEngineReproduction!;
        badge.Status.Should().Be(CrossEngineReproductionStatuses.Differs);
        badge.DifferenceCount.Should().Be(2);
        badge.Differences!.Select(difference => difference.Category).Should().Equal("FillPrice", "AssumptionMismatch");
        badge.Statement.Should().Be(
            "Differs from NautilusTrader backtest engine: FillPrice order at bar 2 (sell); assumption fill_convention.");
        evaluation.Ready.Should().BeTrue("a difference between engines is shown, never enforced");
    }

    [Fact]
    public async Task EvaluateAsync_WhenTheReproductionStoreCannotBeRead_ShowsNotCheckedAndStillEvaluates()
    {
        var root = CreateTempRoot();
        var store = new StrategyRunStore();
        var service = new PromotionService(store, new BacktestToLivePromoter(),
            new JsonlPromotionRecordStore(Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance),
            NullLogger<PromotionService>.Instance, crossEngineReproductions: new ThrowingReproductionStore());
        var run = await RecordPromotableBacktestAsync(store, BuildPassingResult());

        var evaluation = await service.EvaluateAsync(run.RunId);

        evaluation.Found.Should().BeTrue();
        evaluation.CrossEngineReproduction!.Status.Should().Be(CrossEngineReproductionStatuses.NotChecked);
        evaluation.CrossEngineReproduction.Statement.Should().Contain("could not be read");
    }

    [Fact]
    public async Task ReproductionStore_KeepsRecordsAcrossInstancesAndSkipsUnreadableLines()
    {
        var root = CreateTempRoot();
        var record = CrossEngineReproductionRecords.Create("run-1", Reconciliation(disagree: true), DateTimeOffset.UnixEpoch);
        await new JsonlCrossEngineReproductionStore(root).AppendAsync(record);
        await File.AppendAllLinesAsync(Path.Combine(root, "strategies", "cross-engine", "reproductions.jsonl"),
            ["{not json", "{\"recordId\":\"x\"}"]);

        var load = await new JsonlCrossEngineReproductionStore(root).LoadAsync();

        load.Records.Should().ContainSingle().Which.Should().BeEquivalentTo(record);
        load.UnreadableLines.Should().Be(2);
        (await new JsonlCrossEngineReproductionStore(CreateTempRoot()).LoadAsync()).Records.Should().BeEmpty();
    }

    [Fact]
    public async Task ReproductionStore_RefusesARecordWithoutARunOrWithTooManyDifferences()
    {
        var store = new JsonlCrossEngineReproductionStore(CreateTempRoot());
        var record = CrossEngineReproductionRecords.Create("run-1", Reconciliation(disagree: false), DateTimeOffset.UnixEpoch);

        await FluentActions.Awaiting(() => store.AppendAsync(record with { RunId = "" }))
            .Should().ThrowAsync<ArgumentException>();
        var tooMany = Enumerable.Range(0, StrategyRunCrossEngineReproduction.MaxRetainedDifferences + 1)
            .Select(index => new CrossEngineNamedDifference("FillPrice", $"order {index}", null, null, null))
            .ToArray();
        await FluentActions.Awaiting(() => store.AppendAsync(record with { Differences = tooMany }))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void ReproductionRecord_KeepsAtMostTheRetainedLimitButCountsEveryDifference()
    {
        var discrepancies = Enumerable.Range(0, StrategyRunCrossEngineReproduction.MaxRetainedDifferences + 5)
            .Select(index => new EngineDiscrepancy(EngineDiscrepancyCategory.FillPrice, $"order at bar {index} (buy)", "1", "2", 1m, null))
            .ToArray();
        var reconciliation = new CrossEngineReconciliation(NativeEngine, NautilusEngine, true, true, discrepancies);

        var record = CrossEngineReproductionRecords.Create("run-1", reconciliation, DateTimeOffset.UnixEpoch);
        var badge = PromotionCrossEngineReproduction.From(record);

        record.Differences.Should().HaveCount(StrategyRunCrossEngineReproduction.MaxRetainedDifferences);
        record.DifferenceCount.Should().Be(StrategyRunCrossEngineReproduction.MaxRetainedDifferences + 5);
        badge.Statement.Should().EndWith($"; {StrategyRunCrossEngineReproduction.MaxRetainedDifferences + 5 - PromotionCrossEngineReproduction.MaxNamedDifferences} more.");
    }

    [Fact]
    public void ReproductionRecord_RefusesAReconciliationWithANegativeTolerance()
    {
        var reconciliation = Reconciliation(disagree: false) with { CashTolerance = -0.01m };

        FluentActions.Invoking(() => CrossEngineReproductionRecords.Create("run-1", reconciliation, DateTimeOffset.UnixEpoch))
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ReproductionBadge_NamesAnEngineRunThatDidNotComplete()
    {
        var reconciliation = new CrossEngineReconciliation(NativeEngine, NautilusEngine, false, true, []);

        var badge = PromotionCrossEngineReproduction.From(
            CrossEngineReproductionRecords.Create("run-1", reconciliation, DateTimeOffset.UnixEpoch));

        badge.Status.Should().Be(CrossEngineReproductionStatuses.Differs);
        badge.Statement.Should().Be("Differs from NautilusTrader backtest engine: the NautilusTrader backtest engine run did not complete.");
    }

    private static (PromotionService Service, ICrossEngineReproductionStore Reproductions, StrategyRunStore Store) CrossEngineService(string root)
    {
        var store = new StrategyRunStore();
        var reproductions = new JsonlCrossEngineReproductionStore(root);
        var service = new PromotionService(store, new BacktestToLivePromoter(),
            new JsonlPromotionRecordStore(Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance),
            NullLogger<PromotionService>.Instance, crossEngineReproductions: reproductions);
        return (service, reproductions, store);
    }

    private static CrossEngineReconciliation Reconciliation(bool disagree) => new(
        NativeEngine,
        NautilusEngine,
        BothCompleted: true,
        AssumptionsComparable: !disagree,
        disagree
            ?
            [
                new EngineDiscrepancy(EngineDiscrepancyCategory.AssumptionMismatch, "fill_convention", "next-bar-midpoint", "submission-close", null, "fill_convention"),
                new EngineDiscrepancy(EngineDiscrepancyCategory.FillPrice, "order at bar 2 (sell)", "102.4", "101.7", -0.7m, null)
            ]
            : []);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ThrowingReproductionStore : ICrossEngineReproductionStore
    {
        public Task<CrossEngineReproductionLoad> LoadAsync(CancellationToken ct = default) =>
            throw new IOException("The reproduction history is locked.");

        public Task AppendAsync(StrategyRunCrossEngineReproduction record, CancellationToken ct = default) =>
            throw new IOException("The reproduction history is locked.");
    }
}
