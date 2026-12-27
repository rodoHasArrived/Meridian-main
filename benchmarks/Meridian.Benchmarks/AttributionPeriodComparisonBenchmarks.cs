using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;

namespace Meridian.Benchmarks;

/// <summary>
/// Month-over-month symbol attribution (<see cref="StrategyRunReadService.GetAttributionPeriodComparisonAsync(string, DateOnly?, CancellationToken)"/>)
/// for a rotating long-only book. Each symbol is held for ten trading days and flat for ten, so about
/// half the symbols are flat at every month end and each round trip leaves one closed lot. A symbol
/// that is flat at a boundary reads its realized result from the closed lots.
/// </summary>
[MemoryDiagnoser]
public class AttributionPeriodComparisonBenchmarks
{
    private const int TradingDays = 400;
    private StrategyRunReadService _service = null!;

    [Params(250, 1_000)]
    public int Symbols;

    [GlobalSetup]
    public async Task Setup()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(AttributionPeriodComparisonWorkload.BuildRun("attribution-bench", Symbols, TradingDays)).ConfigureAwait(false);
        _service = new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService());
        // Guard the workload: every symbol trades in both months, so every symbol has a line.
        var comparison = await MonthOverMonth().ConfigureAwait(false);
        if (comparison?.Status != PeriodComparisonStatus.Ready || comparison.Lines.Count(static l => l.Key.StartsWith("symbol:", StringComparison.Ordinal)) != Symbols)
            throw new InvalidOperationException("The attribution workload must produce one line per symbol.");
    }

    [Benchmark]
    public Task<PeriodComparisonDto?> MonthOverMonth() =>
        _service.GetAttributionPeriodComparisonAsync("attribution-bench", periodEnd: null);
}

/// <summary>Deterministic rotating book shared by the benchmark and its probe.</summary>
public static class AttributionPeriodComparisonWorkload
{
    public static StrategyRunEntry BuildRun(string runId, int symbolCount, int tradingDays)
    {
        var symbols = Enumerable.Range(0, symbolCount).Select(static i => $"SYM{i:D4}").ToArray();
        var start = new DateOnly(2025, 1, 2);
        var realized = new decimal[symbolCount];
        var closedLots = new List<ClosedLot>(symbolCount * tradingDays / 20 + 1);
        var snapshots = new List<PortfolioSnapshot>(tradingDays);
        var day = start;
        for (var d = 0; d < tradingDays; d++)
        {
            while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                day = day.AddDays(1);
            var closeAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(20, 0)), TimeSpan.Zero);
            var positions = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase);
            var equity = 1_000_000m;
            for (var i = 0; i < symbolCount; i++)
            {
                var phase = (d + i) % 20;
                if (phase < 10)
                {
                    var unrealized = ((i * 7 + d * 3) % 41 - 20) * 1.25m;
                    positions[symbols[i]] = new Position(symbols[i], 10, 100m, UnrealizedPnl: unrealized, RealizedPnl: realized[i]);
                    equity += unrealized + realized[i];
                }
                else if (phase == 10 && d > 0)
                {
                    // Closed during the day: realize the last mark into a closed lot.
                    var entry = 100m + i % 13;
                    var exit = entry + ((i * 5 + d) % 17 - 8) * 0.5m;
                    var lot = new ClosedLot(Guid.NewGuid(), symbols[i], 10m, entry, closeAt.AddDays(-14), Guid.NewGuid(), exit,
                        closeAt.AddHours(-4), Guid.NewGuid(), "main")
                    { UnitKind = SecurityLotUnitKind.Shares, Multiplier = 1m };
                    closedLots.Add(lot);
                    realized[i] += lot.RealizedPnl;
                }
                if (phase >= 10)
                    equity += realized[i];
            }

            snapshots.Add(new PortfolioSnapshot(closeAt, day, 1_000_000m, 0m, 0m, 0m, equity, 0m, positions,
                new Dictionary<string, FinancialAccountSnapshot>(), []));
            day = day.AddDays(1);
        }

        var last = snapshots[^1];
        snapshots[^1] = last with
        {
            Accounts = new Dictionary<string, FinancialAccountSnapshot>
            {
                ["main"] = new("main", "Main", FinancialAccountKind.Brokerage, null, 1_000_000m, 0m, 0m, 0m, 1_000_000m,
                    new Dictionary<string, Position>(), new FinancialAccountRules(), ClosedLots: closedLots)
            }
        };

        var metrics = new BacktestMetrics(
            InitialCapital: 1_000_000m, FinalEquity: last.TotalEquity, GrossPnl: 0m, NetPnl: 0m, TotalReturn: 0m, AnnualizedReturn: 0m,
            SharpeRatio: 0, SortinoRatio: 0, CalmarRatio: 0, MaxDrawdown: 0m, MaxDrawdownPercent: 0m, MaxDrawdownRecoveryDays: 0,
            ProfitFactor: 0, WinRate: 0, TotalTrades: 0, WinningTrades: 0, LosingTrades: 0, TotalCommissions: 0m,
            TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: 0, SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(
            Request: new BacktestRequest(From: start, To: last.Date, Symbols: symbols, InitialCash: 1_000_000m),
            Universe: new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase),
            Snapshots: snapshots,
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: new Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.FromSeconds(1),
            TotalEventsProcessed: tradingDays);
        var startedAt = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return new StrategyRunEntry(runId, "attribution-bench", "Rotation", RunType.Backtest, startedAt, startedAt.AddDays(1), Metrics: result);
    }
}
