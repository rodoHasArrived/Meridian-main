using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// backtesting-009: by default orders share at most 10% of a bar's traded volume, a bar with no
/// traded volume fills nothing even when the cap is removed, and the bias disclosure says how much
/// of each bar's volume the run took.
/// </summary>
public sealed class BarParticipationDefaultTests : IDisposable
{
    private static readonly DateOnly SignalDay = new(2024, 1, 2);
    private static readonly DateOnly FillDay = new(2024, 1, 3);

    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;

    public BarParticipationDefaultTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-participation-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));

        // The order is placed on the signal day and, with next-bar timing, fills on the fill day.
        WriteBars("LIQ", (SignalDay, 1_000), (FillDay, 1_000));
        WriteBars("DRY", (SignalDay, 1_000), (FillDay, 0));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task DefaultRun_FillsTenPercentOfTheBarAndNothingOnAZeroVolumeBar()
    {
        var result = await _engine.RunAsync(Request(), new BuyOnFirstBarStrategy(500, "LIQ", "DRY"));

        Filled(result, "LIQ").Should().Be(100, "the default cap allows 10% of the 1,000-share bar");
        Filled(result, "DRY").Should().Be(0, "a bar that traded nothing cannot fill an order");

        var liquidity = result.BiasDisclosure!.Items.Single(static item => item.Code == "liquidity");
        liquidity.Severity.Should().Be(BiasSeverity.Info);
        liquidity.Title.Should().Be("Fills limited by bar volume");
        liquidity.Detail.Should().Contain("at most 10")
            .And.Contain("0 of 1 traded bar(s) had more than 10")
            .And.Contain("the largest share was 10.0")
            .And.Contain("LIQ at 2024-01-03");
    }

    [Fact]
    public async Task UncappedRun_FillsTheWholeOrderButStillNothingOnAZeroVolumeBar_AndWarns()
    {
        var result = await _engine.RunAsync(Request() with { MaxParticipationRate = 0m }, new BuyOnFirstBarStrategy(500, "LIQ", "DRY"));

        Filled(result, "LIQ").Should().Be(500, "an explicit zero rate restores the uncapped model");
        Filled(result, "DRY").Should().Be(0, "removing the cap does not let a bar with no volume trade");

        var liquidity = result.BiasDisclosure!.Items.Single(static item => item.Code == "liquidity");
        liquidity.Severity.Should().Be(BiasSeverity.Warning);
        liquidity.Title.Should().Be("Fills took a large share of bar volume");
        liquidity.Detail.Should().Contain("not limited to a share of each bar's traded volume")
            .And.Contain("1 of 1 traded bar(s) had more than 10")
            .And.Contain("the largest share was 50.0");
    }

    [Fact]
    public async Task UncappedRun_WithSmallOrders_IsACautionNotAWarning()
    {
        var result = await _engine.RunAsync(Request() with { MaxParticipationRate = 0m }, new BuyOnFirstBarStrategy(50, "LIQ"));

        Filled(result, "LIQ").Should().Be(50);
        var liquidity = result.BiasDisclosure!.Items.Single(static item => item.Code == "liquidity");
        liquidity.Severity.Should().Be(BiasSeverity.Caution);
        liquidity.Title.Should().Be("Fills not limited by bar volume");
        liquidity.Detail.Should().Contain("0 of 1 traded bar(s)").And.Contain("the largest share was 5.0");
    }

    [Fact]
    public async Task RunWithoutFills_SaysNothingFilledAgainstBarVolume()
    {
        var result = await _engine.RunAsync(Request(), new BuyOnFirstBarStrategy(500));

        result.BiasDisclosure!.Items.Single(static item => item.Code == "liquidity").Detail
            .Should().EndWith("No order filled against bar volume.");
    }

    private BacktestRequest Request() => new(SignalDay, FillDay, Symbols: ["LIQ", "DRY"], DataRoot: _dataRoot,
        SlippageBasisPoints: 0m, CommissionKind: BacktestCommissionKind.Free, AdjustForCorporateActions: false);

    private static long Filled(BacktestResult result, string symbol) => result.Fills
        .Where(fill => fill.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
        .Sum(static fill => fill.FilledQuantity);

    private void WriteBars(string symbol, params (DateOnly Date, long Volume)[] bars)
    {
        var directory = Path.Combine(_dataRoot, symbol);
        Directory.CreateDirectory(directory);
        using var writer = new StreamWriter(Path.Combine(directory, $"{symbol}_bars_{bars[0].Date:yyyy-MM-dd}.jsonl"));
        var sequence = 1L;
        foreach (var (date, volume) in bars)
        {
            var bar = new HistoricalBar(symbol, date, 10m, 10m, 10m, 10m, volume, "test", sequence++, PriceBasis: HistoricalPriceBasis.Raw);
            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", sequence);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }
}

file sealed class BuyOnFirstBarStrategy(long quantity, params string[] symbols) : IBacktestStrategy
{
    private readonly HashSet<string> _pending = new(symbols, StringComparer.OrdinalIgnoreCase);

    public string Name => "BuyOnFirstBar";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (!_pending.Remove(bar.Symbol))
            return;

        ctx.PlaceOrder(new OrderRequest(bar.Symbol, quantity, OrderType.Market,
            TimeInForce: TimeInForce.GoodTilCancelled, AllowPartialFills: true));
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}
