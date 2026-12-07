using BenchmarkDotNet.Attributes;
using Meridian.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// Benchmarks the per-account ledger reads that statement provenance, run drilldowns and
/// day-end ledger integrity checks issue against a posted journal history.
/// </summary>
/// <remarks>
/// The synthetic book is deterministic (seed 42): <see cref="JournalCount"/> trade journals over
/// <see cref="SymbolCount"/> securities, each followed by a commission journal, so the ledger holds
/// twice <see cref="JournalCount"/> two-line journals. Timestamps advance one minute per journal, with
/// every 50th journal back-dated by a day so out-of-order inserts are exercised.
/// </remarks>
[MemoryDiagnoser]
public class LedgerAccountReadBenchmarks
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 14, 30, 0, TimeSpan.Zero);

    private Meridian.Ledger.Ledger _ledger = null!;
    private LedgerAccount[] _accounts = null!;
    private LedgerAccount _symbolAccount = null!;
    private LedgerReportPackRequest _request = null!;
    private DateTimeOffset _midpoint;

    [Params(10_000, 50_000)]
    public int JournalCount;

    [Params(100)]
    public int SymbolCount;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        var symbols = Enumerable.Range(0, SymbolCount)
            .Select(index => LedgerAccounts.Securities(LedgerSecurityKey.Unresolved($"SYM{index:D3}")))
            .ToArray();
        _ledger = new Meridian.Ledger.Ledger();
        for (var index = 0; index < JournalCount; index++)
        {
            var security = symbols[random.Next(symbols.Length)];
            var notional = Math.Round((decimal)(random.NextDouble() * 9_000 + 1_000), 2);
            var commission = Math.Round(notional * 0.0005m, 2) + 0.01m;
            var timestamp = Start.AddMinutes(index);
            if (index % 50 == 49)
                timestamp = timestamp.AddDays(-1);

            var buy = random.Next(2) == 0;
            _ledger.PostLines(timestamp, buy ? "buy" : "sell",
            [
                (security, buy ? notional : 0m, buy ? 0m : notional),
                (LedgerAccounts.Cash, buy ? 0m : notional, buy ? notional : 0m),
            ]);
            _ledger.PostLines(timestamp, "commission",
            [
                (LedgerAccounts.CommissionExpense, commission, 0m),
                (LedgerAccounts.Cash, 0m, commission),
            ]);
        }

        _accounts = _ledger.Accounts.ToArray();
        _symbolAccount = symbols[0];
        _midpoint = Start.AddMinutes(JournalCount / 2);
        var periodEnd = Start.AddMinutes(JournalCount + 1);
        _request = new LedgerReportPackRequest(
            "bench-pack", "fund-bench", "bench-period", Start.AddDays(-2), periodEnd, periodEnd,
            "USD", "benchmark", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    }

    /// <summary>Lines of every posted account, the access pattern of line provenance.</summary>
    [Benchmark(Baseline = true)]
    public int GetEntries_EveryAccount()
    {
        var total = 0;
        foreach (var account in _accounts)
            total += _ledger.GetEntries(account, null, _midpoint).Count;
        return total;
    }

    /// <summary>One security account's running balance, the run-ledger drilldown endpoint.</summary>
    [Benchmark]
    public int GetRunningBalance_OneSymbol()
        => _ledger.GetRunningBalance(_symbolAccount).Count;

    /// <summary>The full governed report pack, including per-row line provenance.</summary>
    [Benchmark]
    public int BuildReportPack()
        => LedgerReportPackBuilder.Build(_ledger, _request).Artifacts.Count;
}
