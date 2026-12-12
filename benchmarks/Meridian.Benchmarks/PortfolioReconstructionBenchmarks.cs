using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;

namespace Meridian.Benchmarks;

/// <summary>
/// Vary the last snapshot of one run. Measure the complete summary and the lookup-enabled
/// detail read independently. Only immutable fixture inputs and the in-memory store are reused.
/// </summary>
[MemoryDiagnoser]
[MedianColumn]
public class PortfolioReconstructionBenchmarks
{
    public enum Population { Account, Sparse, Concentrated, FourAccounts, PositionLots, Retained }

    [Params(100, 1_000, 3_000, 10_000)]
    public int Positions { get; set; }

    [ParamsAllValues]
    public Population Shape { get; set; }

    private StrategyRunEntry _entry = null!;
    private PortfolioReadService _portfolio = null!;
    private StrategyRunReadService _runs = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        var securities = new Dictionary<string, WorkstationSecurityReference>(StringComparer.OrdinalIgnoreCase);
        _entry = CreateRun(securities);
        var store = new StrategyRunStore();
        await store.RecordRunAsync(_entry).ConfigureAwait(false);
        _portfolio = new PortfolioReadService(new FixtureLookup(securities));
        _runs = new StrategyRunReadService(store, _portfolio, new LedgerReadService());

        var detail = await ReadDetail().ConfigureAwait(false);
        var summary = detail?.Portfolio ?? throw new InvalidOperationException("Missing portfolio.");
        if (summary.AccountingPositions.Count != Positions || summary.SecurityResolvedCount != Positions ||
            summary.HasRetainedAccountingPositionPopulation != (Shape == Population.Retained))
            throw new InvalidOperationException("Unexpected portfolio population.");
        for (var i = 0; i < Positions; i++)
        {
            var row = summary.AccountingPositions[i];
            var count = LotCount(i);
            if (row.Symbol != Symbol(i) || row.Quantity != 10m * Math.Max(count, 1) ||
                row.MonetaryBasis != (count == 0 ? (decimal?)null : count * 1_012.50m) ||
                row.EvidenceReferences?.Count != count || (row.CoverageFailure is null) != (count > 0))
                throw new InvalidOperationException($"Unexpected accounting evidence for {row.Symbol}.");
        }
    }

    [Benchmark]
    public PortfolioSummary? BuildSummary() => _portfolio.BuildSummary(_entry);

    [Benchmark]
    public Task<StrategyRunDetail?> ReadDetail() => _runs.GetRunDetailAsync(_entry.RunId);

    // Sparse accounts lack evidence for 90% of holdings. Concentrated accounts have the
    // same total as the two-lots-per-symbol case, with just over half in the first holding.
    private int LotCount(int i) => Shape switch
    {
        Population.Sparse => i % 10 == 0 ? 1 : 0,
        Population.Concentrated => i == 0 ? Positions + 1 : 1,
        _ => 2
    };

    private static string Symbol(int i) => $"S{i:D5}";

    private StrategyRunEntry CreateRun(Dictionary<string, WorkstationSecurityReference> securities)
    {
        var time = new DateTimeOffset(2026, 4, 1, 16, 0, 0, TimeSpan.Zero);
        var date = DateOnly.FromDateTime(time.UtcDateTime);
        var positions = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase);
        var accounts = new Dictionary<string, FinancialAccountSnapshot>(StringComparer.OrdinalIgnoreCase);
        List<StrategyPositionAccountingEvidence>? retained = Shape == Population.Retained ? [] : null;
        var accountCount = Shape == Population.FourAccounts ? 4 : 1;
        var lotId = 0;
        for (var a = 0; a < accountCount; a++)
        {
            var accountId = $"broker-{a}";
            var holdings = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase);
            var lots = new List<OpenLot>();
            decimal value = 0m;
            for (var i = a * Positions / accountCount; i < (a + 1) * Positions / accountCount; i++)
            {
                var symbol = Symbol(i);
                var securityId = new Guid(i + 1, 2, 0, new byte[8]);
                securities.Add(symbol, new(securityId, symbol, "Equity", "USD", SecurityStatusDto.Active, symbol));
                var own = new OpenLot[LotCount(i)];
                for (var j = 0; j < own.Length; j++)
                {
                    own[j] = new OpenLot(new Guid(++lotId, 0, 0, new byte[8]), symbol, 10m, 101.25m,
                        time.AddHours(-1), new Guid(lotId, 1, 0, new byte[8]), accountId)
                    {
                        UnitKind = SecurityLotUnitKind.Shares,
                        Multiplier = 1m,
                        FunctionalCurrency = "USD",
                        SecurityId = securityId
                    };
                }
                lots.AddRange(own);
                var quantity = 10L * Math.Max(own.Length, 1);
                var position = new Position(symbol, quantity, 101.25m, 0m, 0m,
                    Shape == Population.PositionLots ? own : null);
                holdings.Add(symbol, position);
                positions.Add(symbol, position);
                value += quantity * 101.25m;
                retained?.Add(new(symbol, accountId, securityId, false, quantity, quantity * 101.25m,
                    "Shares", 1m, "USD", EvidenceReferences: own.Select(lot => $"paper:{lot.LotId:D}").ToArray()));
            }
            accounts.Add(accountId, new FinancialAccountSnapshot(accountId, accountId, FinancialAccountKind.Brokerage,
                null, 0m, 0m, value, 0m, value, holdings, new FinancialAccountRules(), lots.ToArray())
            { FunctionalCurrency = "USD" });
        }

        var total = accounts.Values.Sum(account => account.Equity);
        var snapshot = new PortfolioSnapshot(time, date, 0m, 0m, total, 0m, total, 0m, positions, accounts, [])
        { AccountingPositions = retained, FunctionalCurrency = "USD" };
        var metrics = new BacktestMetrics(total, total, 0m, 0m, 0m, 0m, 0, 0, 0, 0m, 0m, 0, 0, 0,
            0, 0, 0, 0m, 0m, 0m, 0, new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(new BacktestRequest(date, date, [.. positions.Keys], total),
            positions.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), [snapshot], [], [], metrics,
            new Meridian.Ledger.Ledger(), TimeSpan.FromHours(1), 0);
        return new StrategyRunEntry("portfolio-read", "synthetic", "Synthetic portfolio", RunType.Backtest,
            time.AddHours(-1), time, result);
    }

    private sealed class FixtureLookup(Dictionary<string, WorkstationSecurityReference> securities) : ISecurityReferenceLookup
    {
        public Task<WorkstationSecurityReference?> GetBySymbolAsync(string symbol, CancellationToken ct = default)
            => Task.FromResult(securities.GetValueOrDefault(symbol));
    }
}
