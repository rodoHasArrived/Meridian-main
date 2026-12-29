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
/// backtesting-005: a backtest's fills carry the price its strategy acted on, and its TCA report
/// measures what they cost from it, the same way the execution journal measures paper orders.
/// Under next-bar timing that includes the move to the fill bar, which flat slippage leaves out.
/// </summary>
public sealed class DecisionShortfallTests : IDisposable
{
    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;

    public DecisionShortfallTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-shortfall-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task NextBarGapUpOnePercent_CostsAboutOneHundredBasisPointsPlusSlippage()
    {
        // Decided at the 100.00 close; the next bar opens and trades at 101.00 (a 1% gap). With 5 bp
        // slippage on a zero-range bar the buy fills at 101.00 x 1.0005 = 101.0505: 1.0505 on 100,
        // or 105.05 bp from the decision, against a flat assumption of 5 bp.
        WriteBars("GAP", (new DateOnly(2024, 1, 2), 100m), (new DateOnly(2024, 1, 3), 101m));
        var request = new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), Symbols: ["GAP"], DataRoot: _dataRoot,
            SlippageBasisPoints: 5m, CommissionKind: BacktestCommissionKind.Free, AdjustForCorporateActions: false);

        var result = await _engine.RunAsync(request, new BuyOnceStrategy("GAP", 100));

        var fill = result.Fills.Should().ContainSingle().Subject;
        fill.DecisionPrice.Should().Be(100m);
        fill.FillPrice.Should().Be(101.0505m);
        result.TcaReport!.DecisionShortfall.Should().Be(new TcaDecisionShortfall(
            MeasuredFills: 1, UnmeasuredFills: 0, DecisionValue: 10_000m, Shortfall: 105.05m, ShortfallBasisPoints: 105.05m));
    }

    private void WriteBars(string symbol, params (DateOnly Date, decimal Price)[] bars)
    {
        var directory = Path.Combine(_dataRoot, symbol);
        Directory.CreateDirectory(directory);
        using var writer = new StreamWriter(Path.Combine(directory, $"{symbol}_bars_{bars[0].Date:yyyy-MM-dd}.jsonl"));
        var sequence = 1L;
        foreach (var (date, price) in bars)
        {
            var bar = new HistoricalBar(symbol, date, price, price, price, price, 1_000_000, "test", sequence++, PriceBasis: HistoricalPriceBasis.Raw);
            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", sequence);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }
}

file sealed class BuyOnceStrategy(string symbol, long quantity) : IBacktestStrategy
{
    private bool _placed;

    public string Name => "BuyOnce";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (_placed || !bar.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            return;
        ctx.PlaceMarketOrder(symbol, quantity);
        _placed = true;
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}
