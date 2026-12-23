using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>Coverage for the screen that discloses split-sized moves no applied action explains.</summary>
public sealed class UnexplainedSplitDetectorTests : IDisposable
{
    private const string Code = "possible-missing-split";
    private static readonly DateOnly Before = new(2024, 6, 7);
    private static readonly DateOnly After = new(2024, 6, 10);

    private readonly string _dataRoot = Directory.CreateTempSubdirectory("meridian-split-screen-").FullName;

    public void Dispose() => Directory.Delete(_dataRoot, recursive: true);

    [Theory]
    [InlineData(100, 51, 52, 2)]
    [InlineData(1200, 119, 121, 10)]
    [InlineData(150, 100, 99, 1.5)]
    [InlineData(100, 40, 41, 2.5)]
    [InlineData(1, 10.1, 9.8, 0.1)]
    public void SplitSizedMove_WithNoAction_IsReported(decimal previousClose, decimal open, decimal close, decimal ratio)
    {
        var move = Detect(previousClose, open, close).Should().ContainSingle().Subject;

        move.SplitRatio.Should().BeApproximately(ratio, 0.0001m);
        move.PreviousSession.Should().Be(Before);
        move.Session.Should().Be(After);
        move.ActionApplied.Should().BeFalse();
    }

    [Theory]
    [InlineData(100, 98, 97)]    // ordinary day
    [InlineData(100, 75, 74)]    // a bad day that is not split-sized
    [InlineData(100, 57, 56)]    // large, but not at a split ratio
    [InlineData(100, 50, 98)]    // a bad opening print that recovers
    public void OtherMoves_AreNotReported(decimal previousClose, decimal open, decimal close) =>
        Detect(previousClose, open, close).Should().BeEmpty();

    [Fact]
    public void RecordedSplit_OnANonTradingDay_ExplainsTheNextOpen() =>
        Detect(100m, 50m, 51m, new AssetEvent(At(Before.AddDays(1)), "XYZ", AssetEventType.Split, PositionFactor: 2m))
            .Should().BeEmpty();

    [Fact]
    public void SplitAndDividend_OnTheSameDay_AreBothApplied() =>
        Detect(100m, 40m, 40m,
            new AssetEvent(At(After), "XYZ", AssetEventType.Dividend, CashPerShare: 10m),
            new AssetEvent(At(After), "XYZ", AssetEventType.Split, PositionFactor: 2m))
            .Should().BeEmpty();

    [Fact]
    public void LargeSpecialDividend_ExplainsTheMove() =>
        Detect(100m, 50m, 50m, new AssetEvent(At(After), "XYZ", AssetEventType.Dividend, CashPerShare: 50m))
            .Should().BeEmpty();

    [Fact]
    public void RecordedSplit_OverAlreadyAdjustedPrices_IsReportedAsMisapplied()
    {
        var move = Detect(50m, 50m, 51m, new AssetEvent(At(After), "XYZ", AssetEventType.Split, PositionFactor: 2m))
            .Should().ContainSingle().Subject;

        move.ActionApplied.Should().BeTrue();
        move.ExpectedOpen.Should().Be(25m);
        move.SplitRatio.Should().Be(0.5m);
    }

    [Fact]
    public void SpinOff_IsNotJudged() =>
        Detect(100m, 50m, 50m, new AssetEvent(At(After), "XYZ", AssetEventType.SpinOff)).Should().BeEmpty();

    [Fact]
    public void ActionOutsideTheGap_OrForAnotherSymbol_ExplainsNothing() =>
        Detect(100m, 50m, 50m,
            new AssetEvent(At(Before), "XYZ", AssetEventType.Split, PositionFactor: 2m),
            new AssetEvent(At(After), "ABC", AssetEventType.Split, PositionFactor: 2m))
            .Should().ContainSingle();

    [Fact]
    public void NonShareInstrument_AndLongDataGap_AreNotJudged()
    {
        var option = new UnexplainedSplitDetector([], static _ => false);
        option.Observe("XYZ", Bar(Before, 100m, 100m));
        option.Observe("XYZ", Bar(After, 50m, 50m));
        option.Moves.Should().BeEmpty();

        var gap = new UnexplainedSplitDetector([], static _ => true);
        gap.Observe("XYZ", Bar(Before, 100m, 100m));
        gap.Observe("XYZ", Bar(Before.AddDays(11), 50m, 50m));
        gap.Moves.Should().BeEmpty();
    }

    [Theory]
    [InlineData(BacktestCorporateActionMode.Legacy, "Equity", false, true)]
    [InlineData(BacktestCorporateActionMode.Legacy, "Equity", true, false)]
    [InlineData(BacktestCorporateActionMode.Legacy, "CryptoCurrency", false, false)]
    [InlineData(BacktestCorporateActionMode.RawPricesWithCanonicalEvents, "Equity", false, true)]
    [InlineData(BacktestCorporateActionMode.RawPricesWithCanonicalEvents, "Equity", true, false)]
    public async Task Run_DisclosesASplitMissingFromTheSecurityMaster(
        BacktestCorporateActionMode mode, string assetClass, bool recorded, bool expectWarning)
    {
        WriteBars(Bar(Before, 100m, 100m), Bar(After, 50m, 51m));
        var master = new FakeSecurityMaster();
        var id = master.Add("XYZ", assetClass);
        if (recorded)
            master.WithAction(id, CorporateActionEventTypes.StockSplit, After, splitRatio: 2m);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()), securityMasterQueryService: master);

        var result = await engine.RunAsync(
            new BacktestRequest(Before, After, Symbols: ["XYZ"], DataRoot: _dataRoot) { CorporateActionMode = mode },
            new IdleStrategy());

        var items = result.BiasDisclosure!.Items.Where(item => item.Code == Code).ToArray();
        if (!expectWarning)
        {
            items.Should().BeEmpty();
            return;
        }

        var item = items.Should().ContainSingle().Subject;
        item.Severity.Should().Be(BiasSeverity.Warning);
        item.Detail.Should().Contain("XYZ 2024-06-10 opened at 50 against an expected 100 (like a 2-for-1 split)");
    }

    private static IReadOnlyList<UnexplainedSplitMove> Detect(
        decimal previousClose, decimal open, decimal close, params AssetEvent[] actions)
    {
        var detector = new UnexplainedSplitDetector(actions, static _ => true);
        detector.Observe("XYZ", Bar(Before, previousClose, previousClose));
        detector.Observe("XYZ", Bar(After, open, close));
        return detector.Moves;
    }

    private static DateTimeOffset At(DateOnly date) => new(date, TimeOnly.MinValue, TimeSpan.Zero);

    private static HistoricalBar Bar(DateOnly date, decimal open, decimal close) =>
        new("XYZ", date, open, Math.Max(open, close), Math.Min(open, close), close, 1_000L,
            Source: "test", SequenceNumber: date.DayNumber, PriceBasis: HistoricalPriceBasis.Raw);

    private void WriteBars(params HistoricalBar[] bars)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_dataRoot, "XYZ")).FullName;
        File.WriteAllLines(Path.Combine(directory, $"XYZ_bars_{Before:yyyy-MM-dd}.jsonl"), bars.Select(bar =>
            JsonSerializer.Serialize(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, "test", bar.SequenceNumber),
                MarketDataJsonContext.HighPerformanceOptions)));
    }

    private sealed class IdleStrategy : IBacktestStrategy
    {
        public string Name => "idle";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }
}
