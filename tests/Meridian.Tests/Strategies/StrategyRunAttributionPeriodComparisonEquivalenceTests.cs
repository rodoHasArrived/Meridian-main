using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Grouping closed lots by symbol in <see cref="StrategyRunReadService.BuildAttributionPeriodComparison"/>
/// (2026-12-15) is a performance change only. These cases hold it to the previous implementation,
/// kept verbatim as <see cref="LegacyAttributionPeriodComparison"/>, over seeded runs with symbols that
/// go flat and reopen, case-variant lot symbols, lots closed on month-end boundaries and before the
/// first snapshot, symbols opened and closed between snapshots, lots in several accounts, cash flows
/// and fills, at every month end of the run.
/// </summary>
public sealed class StrategyRunAttributionPeriodComparisonEquivalenceTests
{
    private static readonly DateTimeOffset GeneratedAt = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, 8, 120)]
    [InlineData(2, 25, 200)]
    [InlineData(3, 60, 260)]
    [InlineData(4, 3, 45)]
    public void MatchesPreviousImplementationAtEveryPeriodEnd(int seed, int symbols, int days)
    {
        var run = BuildRun(seed, symbols, days);
        var snapshotDays = run.Metrics!.Snapshots.Select(static s => s.Date).ToArray();
        var periodEnds = new List<DateOnly?> { null, snapshotDays[0].AddDays(-5), snapshotDays[^1].AddDays(30) };
        periodEnds.AddRange(snapshotDays.Where((_, i) => i % 7 == 0).Select(static d => (DateOnly?)d));
        periodEnds.AddRange(snapshotDays.Select(static d => new DateOnly(d.Year, d.Month, 1).AddMonths(1).AddDays(-1)).Distinct().Select(static d => (DateOnly?)d));
        var ready = 0;

        foreach (var periodEnd in periodEnds)
        {
            var expected = LegacyAttributionPeriodComparison.BuildAttributionPeriodComparison(run, periodEnd, GeneratedAt);
            var actual = StrategyRunReadService.BuildAttributionPeriodComparison(run, periodEnd, GeneratedAt);

            actual.Lines.Should().Equal(expected.Lines, $"period end {periodEnd}");
            actual.Notes.Should().Equal(expected.Notes);
            (actual with { Lines = [], Notes = [] }).Should().Be(expected with { Lines = [], Notes = [] });
            if (actual.Status == PeriodComparisonStatus.Ready)
                ready++;
        }

        ready.Should().BeGreaterThan(0);
    }

    private static StrategyRunEntry BuildRun(int seed, int symbolCount, int tradingDays)
    {
        var random = new Random(seed);
        var symbols = Enumerable.Range(0, symbolCount).Select(static i => $"SYM{i:D3}").ToArray();
        var start = new DateOnly(2025, 3, 3);
        var realized = new decimal[symbolCount];
        var open = new bool[symbolCount];
        var lots = new List<ClosedLot>[] { [], [] };
        var snapshots = new List<PortfolioSnapshot>(tradingDays);
        var fills = new List<FillEvent>();
        var equity = 100_000m;

        ClosedLot Lot(string symbol, DateTimeOffset closedAt, int account)
        {
            var entry = 50m + random.Next(100);
            var exit = entry + random.Next(-200, 201) / 8m;
            var lot = new ClosedLot(Guid.NewGuid(), symbol, 1m + random.Next(20), entry, closedAt.AddDays(-random.Next(1, 30)), Guid.NewGuid(),
                exit, closedAt, Guid.NewGuid(), account == 0 ? "main" : "second")
            { UnitKind = SecurityLotUnitKind.Shares, Multiplier = 1m };
            lots[account].Add(lot);
            return lot;
        }

        // A lot closed before the first snapshot and one for a symbol that never appears in a snapshot.
        Lot(symbols[0].ToLowerInvariant(), new DateTimeOffset(start.AddDays(-3).ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero), 0);

        var day = start;
        for (var d = 0; d < tradingDays; d++)
        {
            while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                day = day.AddDays(1);
            var close = new DateTimeOffset(day.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero);
            var positions = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < symbolCount; i++)
            {
                var roll = random.Next(100);
                if (open[i] && roll < 12)
                {
                    // Closed today; sometimes with a case-variant symbol, sometimes on the last minute of the day.
                    var spelling = roll % 3 == 0 ? symbols[i].ToLowerInvariant() : symbols[i];
                    var closedAt = roll % 4 == 0 ? new DateTimeOffset(day.ToDateTime(new TimeOnly(23, 59)), TimeSpan.Zero) : close.AddHours(-3);
                    realized[i] += Lot(spelling, closedAt, roll % 2).RealizedPnl;
                    open[i] = false;
                }
                else if (!open[i] && roll < 20)
                {
                    open[i] = true;
                }
                else if (!open[i] && roll < 22)
                {
                    // Opened and closed between two snapshots.
                    realized[i] += Lot(symbols[i], close.AddHours(-2), 1).RealizedPnl;
                }

                if (open[i])
                {
                    positions[symbols[i]] = new Position(symbols[i], 10, 100m,
                        UnrealizedPnl: random.Next(-400, 401) / 4m, RealizedPnl: realized[i]);
                }
            }

            if (random.Next(4) == 0)
                fills.Add(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), symbols[random.Next(symbolCount)], 10, 100m, random.Next(1, 20) / 4m, close.AddHours(-5)));
            equity += random.Next(-5_000, 5_001) / 4m;
            CashFlowEntry[] flows = random.Next(10) == 0
                ? [new CommissionCashFlow(close, -1.25m, "SYM000", Guid.NewGuid()), new MarginInterestCashFlow(close, -0.5m, 1_000m, 0.05)]
                : [];
            snapshots.Add(new PortfolioSnapshot(close, day, 50_000m, 0m, 0m, 0m, equity, 0m, positions,
                new Dictionary<string, FinancialAccountSnapshot>(), flows));
            day = day.AddDays(1);
        }

        // A symbol that only ever traded intraday.
        Lot("INTRADAY", snapshots[^1].Timestamp.AddHours(-1), 1);

        snapshots[^1] = snapshots[^1] with
        {
            Accounts = new Dictionary<string, FinancialAccountSnapshot>
            {
                ["main"] = new("main", "Main", FinancialAccountKind.Brokerage, null, 50_000m, 0m, 0m, 0m, 50_000m,
                    new Dictionary<string, Position>(), new FinancialAccountRules(), ClosedLots: lots[0]),
                ["second"] = new("second", "Second", FinancialAccountKind.Brokerage, null, 0m, 0m, 0m, 0m, 0m,
                    new Dictionary<string, Position>(), new FinancialAccountRules(), ClosedLots: lots[1])
            }
        };

        var metrics = new BacktestMetrics(
            InitialCapital: 100_000m, FinalEquity: equity, GrossPnl: 0m, NetPnl: 0m, TotalReturn: 0m, AnnualizedReturn: 0m,
            SharpeRatio: 0, SortinoRatio: 0, CalmarRatio: 0, MaxDrawdown: 0m, MaxDrawdownPercent: 0m, MaxDrawdownRecoveryDays: 0,
            ProfitFactor: 0, WinRate: 0, TotalTrades: 0, WinningTrades: 0, LosingTrades: 0, TotalCommissions: 0m,
            TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: 0, SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(
            Request: new BacktestRequest(From: start, To: snapshots[^1].Date, Symbols: symbols, InitialCash: 100_000m),
            Universe: new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase),
            Snapshots: snapshots,
            CashFlows: [],
            Fills: seed % 2 == 0 ? fills : [],
            Metrics: metrics,
            Ledger: new Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.FromSeconds(1),
            TotalEventsProcessed: tradingDays);
        var startedAt = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return new StrategyRunEntry($"attr-equivalence-{seed}", "attr", "Attribution", RunType.Backtest, startedAt, startedAt.AddDays(1), Metrics: result);
    }
}
