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
/// backtesting-012: bar fills scale the stated slippage with the bar's range. The scaling is a
/// request setting, the average charged is reported, and the default leaves results and hashes alone.
/// </summary>
public sealed class SlippageScalingTests : IDisposable
{
    private static readonly DateOnly SignalDay = new(2024, 1, 2);
    private static readonly DateOnly FillDay = new(2024, 1, 3);

    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;

    public SlippageScalingTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-slippage-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));

        // Both fill bars have a midpoint of 100. WIDE has a 2% range; FLAT has none.
        WriteBars("WIDE", high: 101m, low: 99m);
        WriteBars("FLAT", high: 100m, low: 100m);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task DefaultMultiplier_ChargesTenBasisPointsOnATwoPercentBar_AndDisclosesIt()
    {
        var result = await _engine.RunAsync(Request("WIDE"), new MarketOrderStrategy(("WIDE", 100)));

        // 5 bp x (1 + 0.02 x 50) = 10 bp on 100.00.
        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be(100.10m);
        result.TcaReport!.EffectiveSlippage.Should().Be(new TcaEffectiveSlippage(5m, 50m, 10m, MarketFills: 1, OtherFills: 0));
        var item = Disclosure(result);
        item.Severity.Should().Be(BiasSeverity.Info);
        item.Title.Should().Be("Slippage scaled by bar range");
        item.Detail.Should().Contain("states 5 bp").And.Contain("a 2% range is charged 10 bp")
            .And.Contain("1 market fill(s) were charged 10 bp on average");
    }

    [Theory]
    [InlineData(100, 100.05)]
    [InlineData(-100, 99.95)]
    public async Task ZeroMultiplier_ChargesExactlyTheStatedBasisPoints(int quantity, double expectedPrice)
    {
        var result = await _engine.RunAsync(Request("WIDE") with { SlippageVolatilityMultiplier = 0m },
            new MarketOrderStrategy(("WIDE", quantity)));

        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be((decimal)expectedPrice);
        result.TcaReport!.EffectiveSlippage.Should().Be(new TcaEffectiveSlippage(5m, 0m, 5m, MarketFills: 1, OtherFills: 0));
        Disclosure(result).Title.Should().Be("Slippage charged as stated");
        Disclosure(result).Detail.Should().Contain("charged 5 bp on average");
    }

    [Fact]
    public async Task Average_IsWeightedByTradedValue()
    {
        var result = await _engine.RunAsync(Request("WIDE", "FLAT"), new MarketOrderStrategy(("WIDE", 100), ("FLAT", 300)));

        // 100 x 100.10 = 10,010 at 10 bp and 300 x 100.05 = 30,015 at 5 bp: 6.25 bp, not the 7.5 bp mean.
        result.TcaReport!.EffectiveSlippage.Should().Be(new TcaEffectiveSlippage(5m, 50m, 6.25m, MarketFills: 2, OtherFills: 0));
    }

    [Fact]
    public async Task LimitFills_CarryNoSlippageAndAreNotAveraged()
    {
        var result = await _engine.RunAsync(Request("WIDE"), new MarketOrderStrategy(("WIDE", 100)) { LimitPrice = 100m });

        result.Fills.Should().ContainSingle();
        result.TcaReport!.EffectiveSlippage.Should().Be(new TcaEffectiveSlippage(5m, 50m, null, MarketFills: 0, OtherFills: 1));
        Disclosure(result).Detail.Should().Contain("No fill was charged slippage").And.Contain("1 other fill(s)");
    }

    [Fact]
    public async Task MarketImpactFills_AreChargedTheStatedFigureWhateverTheMultiplier()
    {
        var result = await _engine.RunAsync(Request("WIDE") with { DefaultExecutionModel = ExecutionModel.MarketImpact },
            new MarketOrderStrategy(("WIDE", 100)));

        result.Fills.Should().NotBeEmpty();
        result.TcaReport!.EffectiveSlippage!.AverageBasisPoints.Should().Be(5m);
    }

    [Fact]
    public async Task NegativeMultiplier_RefusesTheRunInsteadOfFillingNothing()
    {
        var act = () => _engine.RunAsync(Request("WIDE") with { SlippageVolatilityMultiplier = -1m },
            new MarketOrderStrategy(("WIDE", 100)));

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*multiplier cannot be negative*");
    }

    [Fact]
    public void DefaultMultiplier_LeavesTheFingerprintAndSerializedRequestUnchanged()
    {
        var request = Request("WIDE");
        var explicitDefault = request with { SlippageVolatilityMultiplier = 50.0m };

        explicitDefault.Should().Be(request);
        request.SlippageVolatilityMultiplier.Should().Be(50m);
        // The neighbouring fields stay adjacent, so nothing was added between them.
        request.ToRealismDescriptor().ToCanonicalString().Should().Contain("|SlippageBasisPoints=5|MaxParticipationRate=0.1|")
            .And.NotContain("Multiplier");
        JsonSerializer.Serialize(request.ToRealismDescriptor()).Should().NotContain("Multiplier");
        SweepJson(explicitDefault).Should().Be(SweepJson(request)).And.NotContain("Multiplier");
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(25, "25")]
    public void OtherMultiplier_IsPartOfTheFingerprintAndRoundTrips(int multiplier, string canonical)
    {
        var request = Request("WIDE") with { SlippageVolatilityMultiplier = multiplier };

        request.ToRealismDescriptor().ToCanonicalString().Should()
            .Contain($"|SlippageBasisPoints=5|SlippageVolatilityMultiplier={canonical}|MaxParticipationRate=0.1|");
        var json = SweepJson(request);
        json.Should().Contain($"\"SlippageVolatilityMultiplier\":{canonical}");
        JsonSerializer.Deserialize(json, BacktestSweepFingerprintJsonContext.Default.BacktestRequest)!
            .SlippageVolatilityMultiplier.Should().Be(multiplier);
    }

    [Fact]
    public void SweepParameter_SetsTheMultiplier() =>
        BatchBacktestService.ApplyParameters(Request("WIDE"), new Dictionary<string, object> { ["SlippageVolatilityMultiplier"] = 0m })
            .SlippageVolatilityMultiplier.Should().Be(0m);

    private static string SweepJson(BacktestRequest request) =>
        JsonSerializer.Serialize(request, BacktestSweepFingerprintJsonContext.Default.BacktestRequest);

    private static BiasDisclosureItem Disclosure(BacktestResult result) =>
        result.BiasDisclosure!.Items.Single(static item => item.Code == "slippage");

    private BacktestRequest Request(params string[] symbols) => new(SignalDay, FillDay, Symbols: symbols, DataRoot: _dataRoot,
        CommissionKind: BacktestCommissionKind.Free, AdjustForCorporateActions: false);

    private void WriteBars(string symbol, decimal high, decimal low)
    {
        var directory = Path.Combine(_dataRoot, symbol);
        Directory.CreateDirectory(directory);
        using var writer = new StreamWriter(Path.Combine(directory, $"{symbol}_bars_{SignalDay:yyyy-MM-dd}.jsonl"));
        var sequence = 1L;
        foreach (var date in new[] { SignalDay, FillDay })
        {
            var bar = new HistoricalBar(symbol, date, 100m, high, low, 100m, 1_000_000, "test", sequence++, PriceBasis: HistoricalPriceBasis.Raw);
            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", sequence);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }
}

file sealed class MarketOrderStrategy(params (string Symbol, long Quantity)[] orders) : IBacktestStrategy
{
    private readonly Dictionary<string, long> _pending = orders.ToDictionary(static order => order.Symbol, static order => order.Quantity);

    public decimal? LimitPrice { get; init; }
    public string Name => "MarketOrder";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (_pending.Remove(bar.Symbol, out var quantity))
            ctx.PlaceOrder(new OrderRequest(bar.Symbol, quantity, LimitPrice is null ? OrderType.Market : OrderType.Limit,
                LimitPrice: LimitPrice, TimeInForce: TimeInForce.GoodTilCancelled));
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}
