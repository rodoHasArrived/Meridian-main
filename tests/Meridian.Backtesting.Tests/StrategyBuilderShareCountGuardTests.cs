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
    private const int WindowDay = 35;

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
    public async Task SplitDuringTheWarmup_RefusesARunWhoseSeriesWouldMixPrices()
    {
        await ImportAsync(split: true);

        var response = await Service(StoredSplit()).RunAsync(WarmedUpRequest(StrategyDefinitionExamples.MeanReversionDip("XYZ")));

        response.Summary.Should().BeNull("the 20-day series would open the window mixing pre- and post-split closes");
        response.Error.Should().Contain("inside the warm-up").And.Contain($"XYZ on {_sessions[SplitDay]:yyyy-MM-dd}").And.Contain("adjusted prices");
    }

    [Fact]
    public async Task SplitBeforeTheFirstReplayedWarmupDay_IsNotRefused()
    {
        await ImportAsync(split: false);
        var beforeTheData = new StubAssetEventSource(Split(_sessions[0].AddDays(-10)));

        var response = await Service(beforeTheData).RunAsync(
            WarmedUpRequest(StrategyDefinitionExamples.MeanReversionDip("XYZ")) with { WarmupFrom = _sessions[0].AddDays(-30) });

        response.Error.Should().BeNull("every price the rules read is from after the split");
        response.Summary.Should().NotBeNull();
    }

    [Fact]
    public async Task SplitDuringTheWarmup_BaseAllocationOnly_StillRuns()
    {
        await ImportAsync(split: true);

        var response = await Service(StoredSplit()).RunAsync(WarmedUpRequest(HoldOnly()));

        response.Error.Should().BeNull();
        response.Summary.Should().NotBeNull();
        (response.BiasWarnings ?? []).Should().NotContain(item => item.Code == "possible-missing-split", "the stored split explains the move");
    }

    [Fact]
    public async Task UnrecordedSplitDuringTheWarmup_IsDisclosedLikeOneInTheWindow()
    {
        await ImportAsync(split: true);

        var response = await Service(source: null).RunAsync(WarmedUpRequest(StrategyDefinitionExamples.MeanReversionDip("XYZ")));

        response.Error.Should().BeNull();
        response.BiasWarnings.Should().Contain(item => item.Code == "possible-missing-split")
            .Which.Detail.Should().Contain($"XYZ {_sessions[SplitDay]:yyyy-MM-dd}");
    }

    [Fact]
    public async Task UnreadableWarmupActions_RefuseOnlyADefinitionThatReadsPrices()
    {
        await ImportAsync(split: false);
        var windowFrom = _sessions[WindowDay];
        var source = new StubAssetEventSource { FailBefore = windowFrom };

        var rules = await Service(source).RunAsync(WarmedUpRequest(StrategyDefinitionExamples.MeanReversionDip("XYZ")));
        var hold = await Service(source).RunAsync(WarmedUpRequest(HoldOnly()));

        rules.Summary.Should().BeNull();
        rules.Error.Should().Contain("Corporate actions during the warm-up could not be read").And.Contain("unsupported action");
        hold.Error.Should().BeNull();
    }

    [Fact]
    public async Task StoredSplitDuringTheWarmup_IsDisclosedByARunOutsideTheBuilder()
    {
        await ImportAsync(split: true);

        var result = await RunEngineAsync(StoredSplit());

        var item = result.BiasDisclosure!.Items.Should().ContainSingle(entry => entry.Code == "warm-up-split").Which;
        item.Severity.Should().Be(BiasSeverity.Warning);
        item.Detail.Should().Contain($"XYZ {_sessions[SplitDay]:yyyy-MM-dd} (2 new share(s) per old share)");
    }

    [Fact]
    public async Task UnreadableWarmupActions_AreDisclosedByARunOutsideTheBuilder()
    {
        await ImportAsync(split: false);

        var result = await RunEngineAsync(new StubAssetEventSource { FailBefore = _sessions[WindowDay] });

        var item = result.BiasDisclosure!.Items.Should().ContainSingle(entry => entry.Code == "warm-up-split").Which;
        item.Severity.Should().Be(BiasSeverity.Caution);
        item.Detail.Should().Contain("unsupported action");
    }

    [Fact]
    public async Task WarmupWithoutASplit_AddsNoSplitDisclosure()
    {
        await ImportAsync(split: false);

        var result = await RunEngineAsync(new StubAssetEventSource());

        result.BiasDisclosure!.Items.Should().NotContain(entry => entry.Code == "warm-up-split");
    }

    [Fact]
    public async Task SplitBothStoredAndSupplied_ExplainsTheMoveOnce()
    {
        await ImportAsync(split: true);

        var result = await RunEngineAsync(StoredSplit(), request => request with { AssetEvents = [Split(_sessions[SplitDay])] });

        result.BiasDisclosure!.Items.Should().NotContain(entry => entry.Code == "possible-missing-split");
        result.WarmupShareCountChanges.Should().ContainSingle();
    }

    [Fact]
    public async Task SplitBeforeASymbolsOwnFirstBar_IsNotReported_WhenAnotherSymbolStartsEarlier()
    {
        await ImportAsync(split: false);
        await ImportAsync(split: true, symbol: "LATE", firstSession: SplitDay + 2);

        var result = await RunEngineAsync(
            new StubAssetEventSource(Split(_sessions[SplitDay], "LATE")), request => request with { Symbols = ["XYZ", "LATE"] });

        result.WarmupShareCountChanges.Should().BeEmpty("every LATE price the strategy saw is from after its split");
        result.BiasDisclosure!.Items.Should().NotContain(entry => entry.Code == "warm-up-split");
    }

    [Fact]
    public async Task WarmupBars_AreNotReportedAsRepeatedSessions()
    {
        await ImportAsync(split: false);

        var response = await Service(source: null).RunAsync(WarmedUpRequest(StrategyDefinitionExamples.MeanReversionDip("XYZ")));

        response.Error.Should().BeNull();
        response.RepeatedSessions.Should().BeFalse("each stored session was read once");
        response.Warnings.Should().NotContain(warning => warning.Contains("replayed more than once"));
        response.DataSources!.Sum(row => row.Bars).Should().Be(_sessions.Count, "the source mix still counts the warm-up bars that were read");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task WarmupThatDoesNotPrecedeTheWindow_IsRefusedWithTheReason(int daysAfterFrom)
    {
        await ImportAsync(split: false);
        var request = Request(StrategyDefinitionExamples.MeanReversionDip("XYZ"));

        var response = await Service(source: null).RunAsync(request with { WarmupFrom = request.From.AddDays(daysAfterFrom) });

        response.Error.Should().Be(
            $"The warm-up start {request.From.AddDays(daysAfterFrom):yyyy-MM-dd} must be earlier than the backtest start {request.From:yyyy-MM-dd}.");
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

        var response = await Service(StoredSplit()).RunAsync(Request(HoldOnly()));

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

    /// <summary>Opens after the split, with the earlier sessions replayed as warm-up.</summary>
    private StrategyBuilderBacktestRequest WarmedUpRequest(StrategyDefinition definition) =>
        Request(definition) with { From = _sessions[WindowDay], WarmupFrom = _sessions[0] };

    private static StrategyDefinition HoldOnly() => new()
    {
        Name = "Hold XYZ",
        Instruments = [new() { Alias = "X", Symbol = "XYZ" }],
        BaseAllocations = [new() { Instrument = "X", Weight = 0.5m }]
    };

    private StrategyBuilderBacktestService Service(IBacktestAssetEventSource? source) =>
        new(_ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()))
        {
            AssetEventSource = source
        }, _dataRoot);

    private Task<BacktestResult> RunEngineAsync(IBacktestAssetEventSource source, Func<BacktestRequest, BacktestRequest>? adjust = null)
    {
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()))
        {
            AssetEventSource = source
        };
        var request = new BacktestRequest(_sessions[WindowDay], _sessions[^1], Symbols: ["XYZ"], DataRoot: _dataRoot) { WarmupFrom = _sessions[0] };
        return engine.RunAsync(adjust?.Invoke(request) ?? request, new IdleStrategy());
    }

    private StubAssetEventSource StoredSplit() => new(Split(_sessions[SplitDay]));

    private static AssetEvent Split(DateOnly date, string symbol = "XYZ") => new(
        new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
        symbol,
        AssetEventType.Split,
        PositionFactor: 2m);

    /// <summary>
    /// Around 100 until a dip to 90 opens a trade, then a recovery to about 95. With
    /// <paramref name="split"/> the stored closes halve from the split day on, as raw prices do.
    /// </summary>
    private async Task ImportAsync(bool split, string symbol = "XYZ", int firstSession = 0)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = firstSession; i < _sessions.Count; i++)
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

        var path = Path.Combine(_dataRoot, $"{symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, symbol, priceBasis: HistoricalPriceBasis.Raw);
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

    private sealed class IdleStrategy : IBacktestStrategy
    {
        public string Name => "Idle";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }

    private sealed class StubAssetEventSource(params AssetEvent[] events) : IBacktestAssetEventSource
    {
        /// <summary>Reading any day before this one fails, as an action the engine cannot apply does.</summary>
        public DateOnly? FailBefore { get; init; }

        public Task<IReadOnlyList<AssetEvent>> GetAssetEventsAsync(
            IReadOnlyCollection<string> symbols, DateOnly from, DateOnly to, CancellationToken ct = default) =>
            from < FailBefore
            ? Task.FromException<IReadOnlyList<AssetEvent>>(new InvalidOperationException("unsupported action."))
            : Task.FromResult<IReadOnlyList<AssetEvent>>([.. events.Where(assetEvent =>
                symbols.Contains(assetEvent.Symbol, StringComparer.OrdinalIgnoreCase)
                && DateOnly.FromDateTime(assetEvent.EffectiveAt.UtcDateTime) is var date && date >= from && date <= to)]);
    }
}
