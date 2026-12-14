using System.Globalization;
using System.Text;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A builder run refuses a window in which a split changes the share count of an instrument it
/// trades. On unadjusted prices a definition's trade records and series still read pre-split
/// quantities and closes, so a 2:1 split during an open mean-reversion trade reads as a 50% loss:
/// the stop fires, the exit sells half the position and the trade ledger books a loss on a gain.
/// </summary>
public sealed class StrategyBuilderShareCountGuardTests : IDisposable
{
    private const int DipDay = 25;
    private const int SplitDay = 28;

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-builder-split-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2020, 1, 6), 45);

    public StrategyBuilderShareCountGuardTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task SplitDuringTheWindow_RefusesARunWithTradeRules()
    {
        await ImportAsync(split: true);

        var response = await Service(StoredSplit()).RunAsync(Request(StrategyDefinitionExamples.MeanReversionDip("XYZ")));

        response.Summary.Should().BeNull("a run whose trades misread the split must not report a result");
        response.Trades.Should().BeNull();
        response.Error.Should().Contain($"XYZ on {_sessions[SplitDay]:yyyy-MM-dd}").And.Contain("adjusted prices");
    }

    [Fact]
    public async Task SameRunWithoutTheSplit_Runs()
    {
        await ImportAsync(split: false);

        var response = await Service(source: null).RunAsync(Request(StrategyDefinitionExamples.MeanReversionDip("XYZ")));

        response.Error.Should().BeNull();
        response.Summary.Should().NotBeNull();
        response.TradeStatistics!.ClosedTrades.Should().Be(1, "the dip opens one trade that the time exit closes");
    }

    [Fact]
    public async Task BaseAllocationOnly_StillRunsAcrossTheSplit()
    {
        await ImportAsync(split: true);
        var holdOnly = new StrategyDefinition
        {
            Name = "Hold XYZ",
            Instruments = [new() { Alias = "X", Symbol = "XYZ" }],
            BaseAllocations = [new() { Instrument = "X", Weight = 0.5m }]
        };

        var response = await Service(StoredSplit()).RunAsync(Request(holdOnly));

        response.Error.Should().BeNull("nothing in a base allocation reads pre-split quantities or closes");
        response.Summary.Should().NotBeNull();
    }

    [Fact]
    public async Task AdjustedPrices_IsNotRefused_BecauseNoStoredActionIsApplied()
    {
        await ImportAsync(split: false); // back-adjusted bars carry no split discontinuity

        var response = await Service(StoredSplit()).RunAsync(
            Request(StrategyDefinitionExamples.MeanReversionDip("XYZ")) with { CorporateActions = StrategyBuilderCorporateActionSource.AdjustedPrices });

        response.Error.Should().BeNull();
        response.Summary.Should().NotBeNull();
    }

    [Fact]
    public async Task Sweep_ReportsTheRefusalOnEveryRun_AndPicksNoBest()
    {
        await ImportAsync(split: true);
        var research = new StrategyBuilderResearchService(Service(StoredSplit()));

        var sweep = await research.SweepAsync(new StrategyBuilderSweepRequest(
            Request(StrategyDefinitionExamples.MeanReversionDip("XYZ")),
            [new StrategyBuilderParameterRange("stop_loss", [0.05, 0.10])],
            StrategyBuilderObjective.WinRate));

        sweep.Runs.Should().HaveCount(2).And.OnlyContain(run => run.Objective == null && run.Error!.Contains("share-count change"));
        sweep.BestRun.Should().BeNull();
    }

    private StrategyBuilderBacktestRequest Request(StrategyDefinition definition) =>
        new(definition, _sessions[0], _sessions[^1], CommissionPerShare: 0m, CommissionMinimum: 0m, SlippageBasisPoints: 0m);

    private StrategyBuilderBacktestService Service(IBacktestAssetEventSource? source) =>
        new(_ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()))
        {
            AssetEventSource = source
        }, _dataRoot);

    private StubAssetEventSource StoredSplit() => new(new AssetEvent(
        new DateTimeOffset(_sessions[SplitDay].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
        "XYZ",
        AssetEventType.Split,
        PositionFactor: 2m));

    /// <summary>
    /// Around 100 until a dip to 90 opens a trade, then a recovery to about 95. With
    /// <paramref name="split"/> the stored closes halve from the split day on, as raw prices do.
    /// </summary>
    private async Task ImportAsync(bool split)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            var economic = i switch
            {
                DipDay => 90m,
                DipDay + 1 => 91m,
                DipDay + 2 => 92m,
                > DipDay + 2 => 95m + 0.5m * (decimal)Math.Sin(i * 1.3),
                _ => 100m + 1.0m * (decimal)Math.Sin(i * 1.3)
            };
            var price = Math.Round(split && i >= SplitDay ? economic / 2m : economic, 2);
            csv.Append(CultureInfo.InvariantCulture,
                $"{_sessions[i]:yyyy-MM-dd},{price},{price + 0.05m},{price - 0.05m},{price},1000000\n");
        }

        var path = Path.Combine(_dataRoot, "XYZ.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, "XYZ", priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
    }

    private static List<DateOnly> Weekdays(DateOnly start, int count)
    {
        var days = new List<DateOnly>(count);
        for (var date = start; days.Count < count; date = date.AddDays(1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                days.Add(date);
        }

        return days;
    }

    private sealed class StubAssetEventSource(params AssetEvent[] events) : IBacktestAssetEventSource
    {
        public Task<IReadOnlyList<AssetEvent>> GetAssetEventsAsync(
            IReadOnlyCollection<string> symbols, DateOnly from, DateOnly to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AssetEvent>>([.. events.Where(assetEvent =>
                symbols.Contains(assetEvent.Symbol, StringComparer.OrdinalIgnoreCase)
                && DateOnly.FromDateTime(assetEvent.EffectiveAt.UtcDateTime) is var date && date >= from && date <= to)]);
    }
}
