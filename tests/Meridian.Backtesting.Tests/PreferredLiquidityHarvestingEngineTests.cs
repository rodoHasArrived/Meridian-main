using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Research;
using Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;
using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Full-engine runs of <see cref="PreferredLiquidityHarvestingStrategy"/> over a synthetic
/// oscillating PCG-PA series with quarterly cash dividends, a 25 bp commission each side,
/// a 10% participation cap and T+1 settled-cash account rules.
/// </summary>
public sealed class PreferredLiquidityHarvestingEngineTests : IDisposable
{
    private const string Symbol = "PCG-PA";
    private const string ReferenceSymbol = "PCG-PB";
    private const string AccountId = "cash";
    private const long Volume = 400L;
    private static readonly DateOnly From = new(2024, 1, 2);
    private static readonly DateOnly To = new(2024, 6, 28);
    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;
    private readonly Dictionary<DateOnly, decimal> _closes = [];

    public PreferredLiquidityHarvestingEngineTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-ladder-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));
        WriteBars();
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task Run_ReconcilesEquityToPriceResultsAndDividends_AndKeepsTheReserve()
    {
        var strategy = new PreferredLiquidityHarvestingStrategy();

        var result = await _engine.RunAsync(Request(), strategy);

        var lastClose = _closes[_closes.Keys.Max()];
        var attribution = strategy.Attribute(lastClose);
        // Legacy scheduled dividends credit cash on the ex-date as asset-event cash flows.
        var dividends = result.CashFlows.OfType<AssetEventCashFlow>()
            .Where(flow => flow.EventType == AssetEventType.Dividend)
            .Sum(flow => flow.Amount);
        dividends.Should().BeGreaterThan(0m);
        attribution.TradingLotsClosed.Should().BeGreaterThan(0, "the oscillation reaches the exits");
        (result.Metrics.FinalEquity - 10_000m).Should().Be(attribution.PriceResult + dividends,
            "ending equity is starting equity plus price results and income, each counted once");
        result.Snapshots.Should().OnlyContain(snapshot => snapshot.Cash >= 4_000m, "no buy may use the protected reserve");
        strategy.Journal.Count(d => d.Action == LadderAction.RungPlaced).Should().BeGreaterThan(4, "exited rungs are replenished");
    }

    [Fact]
    public async Task Run_NeverSellsCoreLots_AndRespectsTheSharedParticipationCap()
    {
        var strategy = new PreferredLiquidityHarvestingStrategy();

        var result = await _engine.RunAsync(Request(), strategy);

        result.Fills.Where(f => f.FilledQuantity < 0).Should().OnlyContain(f => f.TargetLotId.HasValue
            && !strategy.CoreLots.Contains(f.TargetLotId.Value));
        result.Fills.GroupBy(f => DateOnly.FromDateTime(f.FilledAt.UtcDateTime))
            .Should().OnlyContain(day => day.Sum(f => Math.Abs(f.FilledQuantity)) <= Volume / 10,
                "all orders together, buys and sells, take at most 10% of each bar");
        strategy.Attribute(0m).CoreShares.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Rerun_WithIdenticalInputs_ReproducesFillsAndEquity()
    {
        var first = await _engine.RunAsync(Request(), new PreferredLiquidityHarvestingStrategy());
        var second = await _engine.RunAsync(Request(), new PreferredLiquidityHarvestingStrategy());

        second.Fills.Select(f => (f.FilledAt, f.FilledQuantity, f.FillPrice, f.Commission))
            .Should().Equal(first.Fills.Select(f => (f.FilledAt, f.FilledQuantity, f.FillPrice, f.Commission)));
        second.Metrics.FinalEquity.Should().Be(first.Metrics.FinalEquity);
    }

    [Fact]
    public async Task Study_RunsEveryVariantOnTheSameRequest_AndEachRowReconciles()
    {
        var variants = PreferredLadderStudy.StandardVariants(new PreferredLiquidityHarvestingParameters
        {
            RelativeValueWindowSessions = 20,
            RelativeValueMinimumObservations = 10
        });

        var rows = await PreferredLadderStudy.RunAsync(_engine, Request(includeReference: true), variants);

        rows.Select(row => row.Name).Should().Equal("cash", "core-only", "ladder-prior-close", "ladder-required-yield", "ladder-relative-value");
        rows.Should().OnlyContain(row => row.Reconciles, "every comparison row accounts for each amount exactly once");
        rows.Should().OnlyContain(row => row.StrategyVersion == PreferredLiquidityHarvestingStrategy.Version);

        var cash = rows.Single(row => row.Name == "cash");
        cash.FinalEquity.Should().Be(10_000m);
        cash.Fills.Should().Be(0);

        rows.Single(row => row.Name == "core-only").Attribution.TradingLotsClosed.Should().Be(0);
        rows.Single(row => row.Name == "core-only").DividendIncome.Should().BeGreaterThan(0m);
        rows.Single(row => row.Name == "ladder-relative-value").Attribution.TradingLotsClosed
            .Should().BeGreaterThan(0, "the relative-value ladder trades once its spread window fills");

        var rerun = await PreferredLadderStudy.RunAsync(_engine, Request(includeReference: true), variants);
        rerun.Select(row => (row.Name, row.FinalEquity, row.Fills))
            .Should().Equal(rows.Select(row => (row.Name, row.FinalEquity, row.Fills)));
    }

    private BacktestRequest Request(bool includeReference = false) =>
        new(From, To, Symbols: includeReference ? [Symbol, ReferenceSymbol] : [Symbol],
            Accounts: [new FinancialAccount(AccountId, "Cash", FinancialAccountKind.Brokerage, InitialCash: 10_000m,
                Rules: PreferredLiquidityHarvestingParameters.RequiredAccountRules())],
            DefaultBrokerageAccountId: AccountId,
            DataRoot: _dataRoot,
            AssetEvents: PreferredDividendSchedule.Create(Symbol, 1.50m, From, To),
            SlippageBasisPoints: 0m,
            CommissionKind: BacktestCommissionKind.Percentage,
            CommissionRate: 25m,
            CommissionMinimum: 0m,
            AdjustForCorporateActions: false,
            MaxParticipationRate: 0.10m)
        {
            ApplyStoredCorporateActions = false
        };

    private void WriteBars()
    {
        WriteSeries(Symbol, session => 20.00m + 0.45m * (decimal)Math.Sin(2 * Math.PI * session / 10.0), _closes);
        WriteSeries(ReferenceSymbol, session => 18.40m + 0.30m * (decimal)Math.Sin(2 * Math.PI * session / 13.0), []);
    }

    private void WriteSeries(string symbol, Func<int, decimal> path, Dictionary<DateOnly, decimal> closes)
    {
        var symbolDir = Path.Combine(_dataRoot, symbol.ToUpperInvariant());
        Directory.CreateDirectory(symbolDir);
        using var writer = new StreamWriter(Path.Combine(symbolDir, $"{symbol}_bars_{From:yyyy-MM-dd}.jsonl"));
        var previous = path(0);
        var seq = 1L;
        var session = 0;
        for (var date = From; date <= To; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;

            var close = Math.Round(path(session++), 2);
            var bar = new HistoricalBar(symbol, date, previous, Math.Max(previous, close) + 0.10m,
                Math.Min(previous, close) - 0.10m, close, Volume, "test", SequenceNumber: seq++, PriceBasis: HistoricalPriceBasis.Raw);
            writer.WriteLine(JsonSerializer.Serialize(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", seq),
                MarketDataJsonContext.HighPerformanceOptions));
            closes[date] = close;
            previous = close;
        }
    }
}
