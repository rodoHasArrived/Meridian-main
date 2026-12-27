using System.Globalization;
using System.Text;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;
using Meridian.Contracts.Domain.Models;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Runs <see cref="PreferredPairRotationStrategy"/> through the real engine over CSV-imported
/// bars for hyphenated preferred tickers, covering the whole path a user follows: import the
/// history, replay it, rotate on a spread dislocation, and collect coupons.
/// </summary>
public sealed class PreferredPairRotationEngineTests : IDisposable
{
    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-pref-rotation-{Guid.NewGuid():N}");

    public PreferredPairRotationEngineTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task RunAsync_SpreadDislocation_RotatesIntoCheapLegThenUnwinds()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
        const int dislocation = 50;
        await ImportAsync("PCG-PA", sessions, i => i == dislocation ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", sessions, _ => 23m);

        var strategy = new PreferredPairRotationStrategy();
        var result = await RunAsync(strategy, sessions);

        result.Universe.Should().BeEquivalentTo(["PCG-PA", "PCG-PB"]);
        strategy.Journal.Should().HaveCount(sessions.Count, "one journal row is written per trading day and none for weekends");

        var entry = strategy.Journal.Single(row => row.Action == PairRotationAction.Enter);
        entry.Date.Should().Be(sessions[dislocation]);
        entry.Direction.Should().Be(PairRotationDirection.IntoA, "leg A's price fell, so its yield is abnormally high");
        entry.ZScore.Should().BeGreaterThan(2.0);
        entry.RotationNotional.Should().BeGreaterThan(0m);

        var exit = strategy.Journal.Single(row => row.Action == PairRotationAction.Exit);
        exit.Date.Should().BeAfter(entry.Date);
        exit.Reason.Should().Be("z_reverted");

        result.Fills.Should().Contain(fill => fill.Symbol == "PCG-PB" && fill.FilledQuantity < 0 && DateOnly.FromDateTime(fill.FilledAt.UtcDateTime) > entry.Date);
        result.Fills.GroupBy(fill => fill.Symbol)
            .Should().OnlyContain(group => group.Sum(fill => fill.FilledQuantity) >= 0, "the strategy is long-only");
        result.Fills.Where(fill => fill.FilledQuantity != 0).GroupBy(fill => (fill.Symbol, Date: DateOnly.FromDateTime(fill.FilledAt.UtcDateTime)))
            .Should().OnlyContain(group => Math.Abs(group.Sum(fill => fill.FilledQuantity)) <= 500, "fills are capped at 10% of the 5,000-share daily volume");
        result.CashFlows.OfType<AssetEventCashFlow>()
            .Should().Contain(flow => flow.EventType == AssetEventType.Dividend && flow.Amount > 0m,
                "the February coupon date falls inside the run and both legs are held by then");
    }

    [Fact]
    public async Task RunAsync_DefinitionLoadedFromJson_FillsExactlyLikeTheHandWrittenStrategy()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
        await ImportAsync("PCG-PA", sessions, i => i == 50 ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", sessions, _ => 23m);
        var json = StrategyDefinitionJson.Serialize(StrategyDefinitionExamples.PreferredPairRotation());
        var composed = new ComposedStrategy(StrategyDefinitionJson.Parse(json));

        var expected = await RunAsync(new PreferredPairRotationStrategy(), sessions);
        var actual = await RunAsync(composed, sessions);

        actual.Fills.Select(fill => (fill.Symbol, fill.FilledQuantity, fill.FillPrice, fill.FilledAt))
            .Should().Equal(expected.Fills.Select(fill => (fill.Symbol, fill.FilledQuantity, fill.FillPrice, fill.FilledAt)));
        actual.Fills.Should().NotBeEmpty();
        actual.Metrics.FinalEquity.Should().Be(expected.Metrics.FinalEquity);
        composed.Journal.SelectMany(row => row.Events).Select(e => e.Action)
            .Should().ContainInOrder(ComposedStrategyAction.EstablishBase, ComposedStrategyAction.Enter, ComposedStrategyAction.Exit);
    }

    [Fact]
    public async Task RunAsync_CancellingAWorkingOrder_StopsItFillingOnLaterBars()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 10);
        await ImportAsync("PCG-PA", sessions, _ => 25m);
        await ImportAsync("PCG-PB", sessions, _ => 23m);

        // 2,000 shares against 5,000 a day at 10% participation needs four bars. The strategy
        // cancels after the first partial fill, so the other 1,500 must never trade.
        var result = await RunAsync(new CancelAfterFirstFillStrategy(), sessions);

        result.Fills.Should().ContainSingle().Which.FilledQuantity.Should().Be(500);
    }

    private sealed class CancelAfterFirstFillStrategy : BacktestStrategyBase
    {
        private Guid? _orderId;
        private bool _filled;

        public override string Name => "cancel-after-first-fill";

        public override void OnOrderFill(FillEvent fill, IBacktestContext ctx) => _filled = true;

        public override void OnDayEnd(DateOnly date, IBacktestContext ctx)
        {
            if (_orderId is null)
            {
                _orderId = ctx.PlaceOrder(new OrderRequest(
                    "PCG-PA", 2_000, OrderType.Market, TimeInForce: TimeInForce.GoodTilCancelled));
            }
            else if (_filled)
            {
                ctx.CancelOrder(_orderId.Value);
            }
        }
    }

    private async Task<BacktestResult> RunAsync(IBacktestStrategy strategy, IReadOnlyList<DateOnly> sessions)
    {
        var request = new BacktestRequest(
            From: sessions[0],
            To: sessions[^1],
            Symbols: ["PCG-PA", "PCG-PB"],
            InitialCash: 25_000m,
            DataRoot: _dataRoot,
            AssetEvents:
            [
                .. PreferredDividendSchedule.Create("PCG-PA", 1.50m, sessions[0], sessions[^1]),
                .. PreferredDividendSchedule.Create("PCG-PB", 1.375m, sessions[0], sessions[^1])
            ],
            AdjustForCorporateActions: false,
            MaxParticipationRate: 0.10m,
            DelistingPolicy: DelistingPolicy.Hold);

        var catalog = new StorageCatalogService(_dataRoot, new StorageOptions());
        return await new BacktestEngine(NullLogger<BacktestEngine>.Instance, catalog).RunAsync(request, strategy);
    }

    private async Task ImportAsync(string symbol, IReadOnlyList<DateOnly> sessions, Func<int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < sessions.Count; i++)
        {
            var price = Math.Round(close(i), 2);
            csv.Append(CultureInfo.InvariantCulture,
                $"{sessions[i]:yyyy-MM-dd},{price},{price + 0.10m},{price - 0.10m},{price},5000\n");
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
}
