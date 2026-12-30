using FluentAssertions;
using Meridian.Backtesting.Interop;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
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
    public void ReproductionRecord_RefusesAReconciliationWithANegativeTolerance()
    {
        var reconciliation = Reconciliation(disagree: false) with { CashTolerance = -0.01m };

        FluentActions.Invoking(() => CrossEngineReproductionRecords.Create("run-1", reconciliation, DateTimeOffset.UnixEpoch))
            .Should().Throw<ArgumentOutOfRangeException>();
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
}
