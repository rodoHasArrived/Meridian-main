using System.Globalization;
using System.Text;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Meridian.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Runs composed strategies through the Strategy Builder's own services over stored synthetic bars:
/// real engine, real fills, saved revisions, and parameter sweeps.
/// </summary>
public sealed class StrategyBuilderCompositionStudyTests : IDisposable
{
    private static readonly DateOnly Start = new(2016, 1, 4);

    private readonly string _dataRoot = Directory.CreateTempSubdirectory("strategy-builder-composition").FullName;

    public void Dispose() => Directory.Delete(_dataRoot, recursive: true);

    [Fact]
    public async Task SectorRotation_FollowsLeadershipAndExplainsEveryDecision()
    {
        // S1 leads for the first half and S2 for the second; S3 always falls; the market rises.
        await StoreAsync("MKT", i => 100m + 0.1m * i);
        await StoreAsync("ONE", i => i % 2 + (i < 120 ? 50m + 0.3m * i : 86m - 0.2m * (i - 120)));
        await StoreAsync("TWO", i => i % 2 + (i < 120 ? 50m + 0.05m * i : 56m + 0.4m * (i - 120)));
        await StoreAsync("THR", i => 80m - 0.1m * i);
        var definition = Rotation();

        var response = await Service().RunAsync(Request(definition, 240));

        response.Error.Should().BeNull();
        var decisions = response.Journal!.SelectMany(day => day.Events.Select(e => (day.Date, Event: e))).Where(row => row.Event.Action == ComposedStrategyAction.Select).ToArray();
        decisions.Should().NotBeEmpty();
        decisions.Should().OnlyContain(row => row.Event.Members!.Count > 0);
        decisions[0].Event.Members!.Single(member => member.Rank == 1).Instrument.Should().Be("S1");
        decisions[^1].Event.Members!.Single(member => member.Rank == 1).Instrument.Should().Be("S2");
        decisions.SelectMany(row => row.Event.Members!).Should().NotContain(member => member.Instrument == "S3", "its momentum is never positive");
        response.Fills.Should().NotContain(fill => fill.Symbol == "THR");
        response.Fills!.Select(fill => fill.Symbol).Distinct().Should().BeEquivalentTo("ONE", "TWO");
        response.SeriesNames.Should().Contain(["market_up", "S1__momentum", "S3__volatility", "breadth"]);
        response.Summary!.NetPnl.Should().BePositive();

        // Replaying the same definition over the same bars gives the same result, fill for fill.
        var again = await Service().RunAsync(Request(StrategyDefinitionJson.Parse(StrategyDefinitionJson.Serialize(definition)), 240));
        again.Fills.Should().BeEquivalentTo(response.Fills, options => options.WithStrictOrdering());
        again.Summary.Should().Be(response.Summary);
    }

    [Fact]
    public async Task StagedBreakout_BuildsReducesAndExitsThroughTheEngine()
    {
        // Flat, then a climb of 1% a day, then a fall.
        await StoreAsync("XYZ", i => i < 40 ? 50m + 0.1m * (i % 2) : i < 75 ? 50m * Growth(1.01, i - 39) : Math.Max(20m, 50m * Growth(1.01, 35) - 1.5m * (i - 74)));
        var definition = StrategyDefinitionExamples.StagedBreakout("XYZ") with
        {
            Parameters = new Dictionary<string, double>(StrategyDefinitionExamples.StagedBreakout().Parameters) { ["breakout_days"] = 20, ["exit_days"] = 10 }
        };

        var response = await Service().RunAsync(Request(definition, 100));

        response.Error.Should().BeNull();
        response.Journal!.SelectMany(day => day.Events).Select(e => e.Action).Where(action => action != ComposedStrategyAction.Blocked).Should().StartWith(
        [
            ComposedStrategyAction.Enter, ComposedStrategyAction.ScaleIn, ComposedStrategyAction.ScaleIn, ComposedStrategyAction.ScaleOut, ComposedStrategyAction.Exit
        ]);
        var trade = response.Trades![0];
        trade.Status.Should().Be(ComposedTradeStatus.Closed);
        trade.Legs[0].ExitQuantity.Should().Be(trade.Legs[0].EntryQuantity, "three purchases are closed by two sales");
        response.Fills!.Sum(fill => -fill.Quantity * fill.Price - fill.Commission).Should().Be(response.Trades.Sum(closed => closed.RelativePnl!.Value));
    }

    [Fact]
    public async Task FinancedIncome_HoldsOnlyWhatClearsItsFinancing()
    {
        await StoreAsync("PFA", _ => 20m); // 7.5% on 1.50
        await StoreAsync("PFB", _ => 25m); // 6%
        await StoreAsync("PFC", _ => 30m); // 5%
        var definition = StrategyDefinitionExamples.FinancedIncomeSelection(("PFA", 1.5), ("PFB", 1.5), ("PFC", 1.5));

        async Task<string[]> Held(double financingRate)
        {
            var financed = definition with { Parameters = new Dictionary<string, double>(definition.Parameters) { ["financing_rate"] = financingRate } };
            var response = await Service().RunAsync(Request(financed, 10));
            response.Error.Should().BeNull();
            return [.. response.Fills!.Select(fill => fill.Symbol).Distinct().Order()];
        }

        // Carry at 1.5x is 1.5 × yield − 0.5 × rate, against a 5.5% hurdle.
        (await Held(0.05)).Should().Equal("PFA", "PFB");
        (await Held(0.08)).Should().Equal("PFA");
        (await Held(0.15)).Should().BeEmpty();
    }

    [Fact]
    public async Task Sweep_ReportsCombinationsTheConstraintsForbidWithoutRankingThem()
    {
        await StoreAsync("XYZ", i => 50m + 0.2m * i);
        var definition = StrategyDefinitionExamples.StagedBreakout("XYZ");
        var research = new StrategyBuilderResearchService(Service());

        var sweep = await research.SweepAsync(new StrategyBuilderSweepRequest(
            Request(definition, 120), [new StrategyBuilderParameterRange("exit_days", [10, 60])], StrategyBuilderObjective.NetPnl));

        sweep.Error.Should().BeNull();
        sweep.Runs![0].Summary.Should().NotBeNull();
        sweep.Runs[1].Summary.Should().BeNull();
        sweep.Runs[1].Error.Should().Contain("the exit channel is shorter than the entry channel");
        sweep.BestRun.Should().Be(0);
    }

    [Fact]
    public async Task SavedComposition_KeepsItsRevisionAndDescribesWhatChanged()
    {
        var store = new StrategyDefinitionStore(_dataRoot);
        var definition = Rotation();

        var (status, saved) = await store.SaveAsync("t", "c", "me", definition, "rotation", null);
        var read = await store.GetAsync("t", "c", "rotation");

        status.Should().Be(StrategyDefinitionSaveStatus.Saved);
        StrategyDefinitionStore.ComputeRevision(read!.Definition).Should().Be(saved!.Revision);
        (await store.ListAsync("t", "c")).Single().RuleCount.Should().Be(1);

        var variant = definition with
        {
            Groups = [definition.Groups![0] with { Members = [.. definition.Groups[0].Members.Skip(1)] }],
            Selections = [definition.Selections![0] with { WeightBy = null }],
            ParameterConstraints = null,
            StrictUnits = false
        };
        StrategyDefinitionChanges.Between(definition, variant).Select(change => change.Detail).Should().Equal(
            "monthly_rotation changed.", "sectors changed.", "volatility is measured inside the momentum look-back removed.", "Strict unit checking changed from on to off.");
        StrategyDefinitionChanges.Between(definition, read.Definition).Should().BeEmpty();
    }

    [Fact]
    public void Validation_ShowsWhatTheShorthandStandsFor()
    {
        var validation = StrategyBuilderValidation.Of(Rotation());

        validation.IsRunnable.Should().BeTrue();
        validation.ExpandedSeries!.Single(series => series.Name == "S2__momentum").Expression.Should().Be("pct_change(S2.close, momentum_days)");
        StrategyBuilderValidation.Of(StrategyDefinitionExamples.TrendAllocation()).ExpandedSeries.Should().BeNull();
    }

    private static StrategyDefinition Rotation()
    {
        var template = StrategyDefinitionExamples.SectorMomentumRotation("MKT", "ONE", "TWO", "THR");
        return template with
        {
            Parameters = new Dictionary<string, double>(template.Parameters) { ["momentum_days"] = 40, ["volatility_days"] = 20, ["trend_days"] = 40, ["held"] = 1 }
        };
    }

    private static decimal Growth(double rate, int days) => (decimal)Math.Pow(rate, days);

    private static StrategyBuilderBacktestRequest Request(StrategyDefinition definition, int sessions) =>
        new(definition, Start, Weekday(sessions - 1), CommissionPerShare: 0m, CommissionMinimum: 0m, SlippageBasisPoints: 0m,
            CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    private StrategyBuilderBacktestService Service() =>
        new(_ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions())), _dataRoot);

    private static DateOnly Weekday(int index) => Start.AddDays(index / 5 * 7 + index % 5);

    private async Task StoreAsync(string symbol, Func<int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < 240; i++)
        {
            var price = Math.Round(close(i), 2);
            csv.Append(CultureInfo.InvariantCulture, $"{Weekday(i):yyyy-MM-dd},{price},{price + 0.05m},{price - 0.05m},{price},1000000\n");
        }

        var path = Path.Combine(_dataRoot, $"{symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, symbol, priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
    }
}
