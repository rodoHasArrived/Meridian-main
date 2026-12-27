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
/// backtesting-011: under the hold policy a symbol recorded as delisted is still liquidated when
/// its data ends, and any position kept open after its data ended is named in the bias disclosure.
/// </summary>
public sealed class DelistedSymbolsTests : IDisposable
{
    private static readonly DateOnly From = new(2024, 1, 1);
    private static readonly DateOnly To = new(2024, 1, 31);
    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;

    public DelistedSymbolsTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-delisted-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));
        WriteWeekdayBars("LIVE", From, To);
        WriteWeekdayBars("GONE", From, new DateOnly(2024, 1, 5));
        WriteWeekdayBars("THIN", From, new DateOnly(2024, 1, 5));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task HoldPolicy_LiquidatesARecordedDelisting_AndNamesTheOtherStalePosition()
    {
        var request = Request() with { DelistedSymbols = ["gone"] };

        var result = await _engine.RunAsync(request, new BuyAllOnFirstBar(10));

        var liquidation = result.Fills.Should().ContainSingle(fill => fill.OrderId == Guid.Empty).Subject;
        liquidation.Symbol.Should().Be("GONE");
        liquidation.FilledQuantity.Should().Be(-10);
        result.Snapshots[^1].Positions.Should().ContainKey("THIN").And.NotContainKey("GONE");

        var held = result.BiasDisclosure!.Items.Single(static item => item.Code == "delisting-held");
        held.Detail.Should().Contain("THIN").And.NotContain("GONE").And.NotContain("LIVE");
        result.BiasDisclosure.Items.Single(static item => item.Code == "delisting-policy").Detail
            .Should().Contain("Symbols recorded as delisted are liquidated instead: gone.");
        request.ToRealismDescriptor().ToCanonicalString().Should().Contain("DelistedSymbols=GONE");
    }

    [Fact]
    public async Task HoldPolicy_WithoutRecordedDelistings_KeepsEveryPosition_AndTheFingerprintIsUnchanged()
    {
        var result = await _engine.RunAsync(Request(), new BuyAllOnFirstBar(10));

        result.Fills.Should().NotContain(fill => fill.OrderId == Guid.Empty);
        result.BiasDisclosure!.Items.Single(static item => item.Code == "delisting-held").Detail
            .Should().Contain("GONE, THIN");
        Request().ToRealismDescriptor().ToCanonicalString().Should().NotContain("DelistedSymbols");
    }

    [Fact]
    public async Task RecordedDelisting_WithAGapMidHistory_IsHeldThroughIt_AndLiquidatedOnceItsDataEnds()
    {
        // Two weeks without data, then a week at a new price before the data really ends.
        WriteWeekdayBars("GAPS", From, new DateOnly(2024, 1, 3));
        WriteWeekdayBars("GAPS", new DateOnly(2024, 1, 15), new DateOnly(2024, 1, 17), price: 60m);
        var strategy = new BuyAllOnFirstBar(10);

        var result = await _engine.RunAsync(Request() with { Symbols = ["LIVE", "GAPS"], DelistedSymbols = ["GAPS"] }, strategy);

        var liquidation = result.Fills.Should().ContainSingle(fill => fill.OrderId == Guid.Empty).Subject;
        liquidation.Symbol.Should().Be("GAPS");
        DateOnly.FromDateTime(liquidation.FilledAt.UtcDateTime).Should().Be(new DateOnly(2024, 1, 25), "six sessions after the last bar");
        result.BiasDisclosure!.DelistingLiquidations.Should().ContainSingle().Which.LastDataDate.Should().Be(new DateOnly(2024, 1, 17));

        // Knowing that data resumes keeps the position; it must not show the strategy the later price.
        strategy.DayEndPrices["GAPS"].Where(static day => day.Date > new DateOnly(2024, 1, 3) && day.Date < new DateOnly(2024, 1, 15))
            .Should().NotBeEmpty().And.OnlyContain(static day => day.Price == 50m);
    }

    private BacktestRequest Request() => new(From, To, Symbols: ["LIVE", "GONE", "THIN"], DataRoot: _dataRoot,
        SlippageBasisPoints: 0m, CommissionKind: BacktestCommissionKind.Free, AdjustForCorporateActions: false,
        DelistingPolicy: DelistingPolicy.Hold);

    private void WriteWeekdayBars(string symbol, DateOnly from, DateOnly through, decimal price = 50m)
    {
        var directory = Path.Combine(_dataRoot, symbol);
        Directory.CreateDirectory(directory);
        using var writer = new StreamWriter(Path.Combine(directory, $"{symbol}_bars_{from:yyyy-MM-dd}.jsonl"));
        var sequence = 1L;
        for (var date = from; date <= through; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            var bar = new HistoricalBar(symbol, date, price, price, price, price, 1_000_000, "test", sequence++, PriceBasis: HistoricalPriceBasis.Raw);
            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", sequence);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }
}

file sealed class BuyAllOnFirstBar(long quantity) : IBacktestStrategy
{
    private readonly HashSet<string> _bought = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, List<(DateOnly Date, decimal? Price)>> DayEndPrices { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string Name => "BuyAllOnFirstBar";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (_bought.Add(bar.Symbol))
            ctx.PlaceMarketOrder(bar.Symbol, quantity);
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }

    public void OnDayEnd(DateOnly date, IBacktestContext ctx)
    {
        foreach (var symbol in _bought)
        {
            if (!DayEndPrices.TryGetValue(symbol, out var prices))
                DayEndPrices.Add(symbol, prices = []);
            prices.Add((date, ctx.GetLastPrice(symbol)));
        }
    }

    public void OnFinished(IBacktestContext ctx) { }
}
