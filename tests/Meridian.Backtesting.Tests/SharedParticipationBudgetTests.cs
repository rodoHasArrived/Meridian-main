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

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Several resting orders in one symbol share a single per-bar participation cap, drawn in
/// price-time priority, and a nominated lot travels from the order to its fills.
/// </summary>
public sealed class SharedParticipationBudgetTests : IDisposable
{
    private const string Symbol = "PCG-PA";
    private static readonly DateOnly Day1 = new(2024, 1, 2);
    private static readonly DateOnly Day2 = new(2024, 1, 3);
    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;

    public SharedParticipationBudgetTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-participation-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));
        WriteBars(volume: 1_000L);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task FourExecutableRungs_UnderTwoPercentCap_FillTwentySharesInTotal()
    {
        var strategy = new LadderStrategy(20.10m, 20.40m, 20.20m, 20.30m);

        var result = await _engine.RunAsync(Request(maxParticipationRate: 0.02m), strategy);

        var day2Fills = result.Fills.Where(f => DateOnly.FromDateTime(f.FilledAt.UtcDateTime) == Day2).ToList();
        day2Fills.Sum(f => f.FilledQuantity).Should().Be(20, "1,000 shares at 2% allow 20 shares across all rungs");
        day2Fills.Should().OnlyContain(f => f.OrderId == strategy.OrderFor(20.40m),
            "the highest-priced buy has price priority for the shared volume");
    }

    [Fact]
    public async Task WithoutACap_EachRungFillsInFull()
    {
        var strategy = new LadderStrategy(20.10m, 20.40m, 20.20m, 20.30m);

        var result = await _engine.RunAsync(Request(maxParticipationRate: 0m), strategy);

        result.Fills.Sum(f => f.FilledQuantity).Should().Be(200);
    }

    [Fact]
    public void PriorityOrder_PutsMarketOrdersFirst_ThenBuysByHighestLimit_ThenSellsByLowestLimit()
    {
        var at = DateTimeOffset.UnixEpoch;
        var orders = new List<Order>
        {
            new(Guid.NewGuid(), Symbol, OrderType.Limit, -5, 21.00m, null, at),
            new(Guid.NewGuid(), Symbol, OrderType.Limit, 5, 20.10m, null, at),
            new(Guid.NewGuid(), "OTHER", OrderType.Market, 5, null, null, at),
            new(Guid.NewGuid(), Symbol, OrderType.Limit, -5, 20.90m, null, at),
            new(Guid.NewGuid(), Symbol, OrderType.Market, 5, null, null, at.AddSeconds(1)),
            new(Guid.NewGuid(), Symbol, OrderType.Limit, 5, 20.30m, null, at),
        };

        ParticipationBudget.PriorityOrder(orders, Symbol).Should().Equal(4, 5, 1, 3, 0);
    }

    [Fact]
    public void Budget_IsAbsentForNonBarEventsAndUncappedRuns()
    {
        var evt = BarEvent(Day1, 1_000L);
        ParticipationBudget.ForEvent(evt, 0m).Should().BeNull();
        ParticipationBudget.ForEvent(evt, 0.02m)!.Remaining.Should().Be(20);
    }

    [Fact]
    public void FractionalVolume_FloorsOnlyTheFinalCapacity_AndRetainsTheActualParticipation()
    {
        var original = BarEvent(Day1, 1);
        var bar = ((HistoricalBar)original.Payload) with { ExactVolume = 1.75m };
        var observation = original with { Payload = bar };
        ParticipationBudget.ForEvent(observation, 0.6m)!.Remaining.Should().Be(1);
        var tally = new BarParticipationTally();
        tally.Record(bar, observation.Timestamp, 1);
        var summary = tally.Summarize(0.6m);
        summary.BarsAboveThreshold.Should().Be(0);
        summary.LargestParticipation.Should().Be(1m / 1.75m);
    }

    [Fact]
    public async Task NominatedLot_IsStampedOnEveryFillOfTheOrder()
    {
        var strategy = new NominatingStrategy();

        var result = await _engine.RunAsync(Request(maxParticipationRate: 0m, to: new DateOnly(2024, 1, 5)), strategy);

        var exitFill = result.Fills.Single(f => f.FilledQuantity < 0);
        exitFill.TargetLotId.Should().Be(strategy.NominatedLot);
    }

    private BacktestRequest Request(decimal maxParticipationRate, DateOnly? to = null) =>
        new(Day1, to ?? Day2, Symbols: [Symbol], DataRoot: _dataRoot,
            CommissionKind: BacktestCommissionKind.Free, MaxParticipationRate: maxParticipationRate,
            AdjustForCorporateActions: false)
        {
            ApplyStoredCorporateActions = false
        };

    private static MarketEvent BarEvent(DateOnly date, long volume)
    {
        var bar = new HistoricalBar(Symbol, date, 20m, 20.5m, 19.5m, 20m, volume, "test", PriceBasis: HistoricalPriceBasis.Raw);
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), Symbol, bar, "test", 1);
    }

    private void WriteBars(long volume)
    {
        var symbolDir = Path.Combine(_dataRoot, Symbol.ToUpperInvariant());
        Directory.CreateDirectory(symbolDir);
        using var writer = new StreamWriter(Path.Combine(symbolDir, $"{Symbol}_bars_{Day1:yyyy-MM-dd}.jsonl"));
        var seq = 1L;
        for (var date = Day1; date <= new DateOnly(2024, 1, 5); date = date.AddDays(1))
        {
            var bar = new HistoricalBar(Symbol, date, 20m, 20.5m, 19.5m, 20m, volume, "test", SequenceNumber: seq++, PriceBasis: HistoricalPriceBasis.Raw);
            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), Symbol, bar, "test", seq);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }

    private sealed class LadderStrategy(params decimal[] limits) : BacktestStrategyBase
    {
        private readonly Dictionary<decimal, Guid> _orders = [];

        public override string Name => "test-ladder";

        public Guid OrderFor(decimal limit) => _orders[limit];

        public override void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            if (_orders.Count > 0)
                return;
            foreach (var limit in limits)
                _orders[limit] = ctx.PlaceOrder(new OrderRequest(Symbol, 50, OrderType.Limit, LimitPrice: limit,
                    TimeInForce: TimeInForce.GoodTilCancelled));
        }
    }

    private sealed class NominatingStrategy : BacktestStrategyBase
    {
        public Guid? NominatedLot { get; private set; }

        public override string Name => "test-nominating";

        public override void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            if (bar.SessionDate == Day1)
            {
                ctx.PlaceMarketOrder(Symbol, 10);
                return;
            }

            if (NominatedLot is null && ctx.Accounts.Values.SelectMany(a => a.OpenLots ?? []).FirstOrDefault() is { } lot)
            {
                NominatedLot = lot.LotId;
                ctx.PlaceOrder(new OrderRequest(Symbol, -4, OrderType.Market) { TargetLotId = lot.LotId });
            }
        }
    }
}
