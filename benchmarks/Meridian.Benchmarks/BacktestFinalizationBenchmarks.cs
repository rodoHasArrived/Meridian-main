using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Metrics;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Benchmarks;

/// <summary>
/// Measures native post-replay metrics with deterministic, fee-bearing partial exits.
/// Setup constructs retained evidence outside the measured invocation.
/// </summary>
[MemoryDiagnoser]
public class BacktestFinalizationBenchmarks
{
    private PortfolioSnapshot[] _snapshots = null!;
    private CashFlowEntry[] _cashFlows = null!;
    private FillEvent[] _fills = null!;
    private BacktestRequest _request = null!;

    [Params(30, 30_000, 300_000)]
    public int FillCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        const decimal initialCash = 1_000_000m;
        const decimal entry = 100m;
        const decimal fee = 0.25m;
        const int accountCount = 8;
        var start = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        var end = start.AddDays(365);
        var firstDay = DateOnly.FromDateTime(start.UtcDateTime);
        var lastDay = DateOnly.FromDateTime(end.UtcDateTime);
        var symbols = Enumerable.Range(0, 128).Select(index => $"SYN{index:D3}").ToArray();
        var accounts = Enumerable.Range(0, accountCount).Select(index =>
            FinancialAccount.CreateDefaultBrokerage(initialCash / accountCount, 0d, 0d) with
            { AccountId = $"broker-{index}" }).ToArray();
        var positions = new Dictionary<string, Position>();
        var closures = accounts.Select(_ => new List<ClosedLot>()).ToArray();
        var accountEquities = accounts.Select(_ => initialCash / accountCount).ToArray();

        _request = new BacktestRequest(firstDay, lastDay, Symbols: symbols, InitialCash: initialCash,
            Accounts: accounts, DefaultBrokerageAccountId: accounts[0].AccountId);
        _fills = new FillEvent[FillCount];
        _cashFlows = new CashFlowEntry[FillCount];

        for (var offset = 0; offset < FillCount; offset += 3)
        {
            var order = offset / 3;
            var accountIndex = order % accountCount;
            var account = accounts[accountIndex].AccountId;
            var symbol = symbols[(order / accountCount) % symbols.Length];
            var openedAt = start.AddMinutes(order);
            var closedAt = openedAt.AddSeconds(30);
            var exit = order % 2 == 0 ? 102m : 99m;
            var openFillId = Id(offset, 1);
            var lotId = Id(order, 2);
            var exitOrderId = Id(order, 3);

            _fills[offset] = new FillEvent(openFillId, lotId, symbol, 2, entry, fee, openedAt, account);
            _cashFlows[offset] = new CommissionCashFlow(openedAt, -fee, symbol, lotId, account);
            for (var slice = 1; slice <= 2; slice++)
            {
                var fillId = Id(offset + slice, 1);
                _fills[offset + slice] = new FillEvent(fillId, exitOrderId, symbol, -1, exit, fee, closedAt, account);
                _cashFlows[offset + slice] = new CommissionCashFlow(closedAt, -fee, symbol, exitOrderId, account);
                closures[accountIndex].Add(new ClosedLot(lotId, symbol, 1m, entry, openedAt,
                    openFillId, exit, closedAt, fillId, account)
                {
                    UnitKind = SecurityLotUnitKind.Shares,
                    Multiplier = 1m,
                    CostBasis = entry,
                    EntryCommission = fee / 2,
                    ExitCommission = fee,
                });
            }

            accountEquities[accountIndex] += 2 * (exit - entry) - 3 * fee;
        }

        var finalAccounts = accounts.Select((account, index) =>
            new FinancialAccountSnapshot(account.AccountId, account.DisplayName, account.Kind, account.Institution,
                accountEquities[index], 0m, 0m, 0m, accountEquities[index], positions, account.Rules!,
                ClosedLots: closures[index])).ToDictionary(account => account.AccountId);
        var final = accountEquities.Sum();
        _snapshots =
        [
            new(start, firstDay, initialCash, 0m, 0m, 0m, initialCash, 0m, positions,
                new Dictionary<string, FinancialAccountSnapshot>(), []),
            new(end, lastDay, final, 0m, 0m, 0m, final, (final - initialCash) / initialCash,
                positions, finalAccounts, []),
        ];
    }

    [Benchmark]
    public BacktestMetrics FinalizeMetrics() => BacktestMetricsEngine.Compute(_snapshots, _cashFlows, _fills, _request);

    private static Guid Id(int index, short kind) => new(index, kind, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}
