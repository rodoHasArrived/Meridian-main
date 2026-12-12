using BenchmarkDotNet.Attributes;
using Meridian.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// Benchmarks the governed report pack over a book whose chart nests per-security accounts under
/// shared parents (<c>Assets:Securities:SYMnnnn</c>, <c>Revenue:Trading:Realized:SYMnnnn</c>), so every
/// ancestor statement row carries the line provenance of all its descendants and the trial balance
/// and balance sheet repeat most rows. <c>LedgerAccountReadBenchmarks.BuildReportPack</c> covers a flat
/// book with a handful of accounts.
/// </summary>
/// <remarks>
/// The synthetic book is deterministic (seed 42), including journal and line identifiers:
/// <see cref="TradeCount"/> trades over <see cref="SymbolCount"/> securities in two financial
/// accounts, half of them sells that realize a gain, each followed by a commission journal. Three
/// trades share each timestamp and every 50th is back-dated a day. The request carries reconciliation
/// and approval evidence links, so each row's evidence links are de-duplicated against them.
/// </remarks>
[MemoryDiagnoser]
public class LedgerReportPackProvenanceBenchmarks
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 14, 30, 0, TimeSpan.Zero);

    private Meridian.Ledger.Ledger _ledger = null!;
    private LedgerReportPackRequest _request = null!;

    [Params(30_000)]
    public int TradeCount;

    [Params(100, 2_000)]
    public int SymbolCount;

    // Compare the original full book with one week of activity after several years of history.
    [Params(false, true)]
    public bool ShortPeriod;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        _ledger = new Meridian.Ledger.Ledger();
        var cash = new[]
        {
            new LedgerAccount("Assets:Cash", LedgerAccountType.Asset, null, "FA1"),
            new LedgerAccount("Assets:Cash", LedgerAccountType.Asset, null, "FA2"),
        };
        var commission = new LedgerAccount("Expenses:Commission", LedgerAccountType.Expense);
        for (var investor = 0; investor < 20; investor++)
        {
            Post(Start.AddDays(-30), "subscription",
                (cash[0], 1_000_000m, 0m),
                (new LedgerAccount($"Equity:Capital:INV{investor:D2}", LedgerAccountType.Equity), 0m, 1_000_000m));
        }

        var intervalMinutes = ShortPeriod ? 180 : 1;
        for (var index = 0; index < TradeCount; index++)
        {
            var symbol = random.Next(SymbolCount);
            var account = symbol % 2;
            var security = new LedgerAccount($"Assets:Securities:SYM{symbol:D4}", LedgerAccountType.Asset, $"SYM{symbol:D4}", $"FA{account + 1}");
            var notional = Math.Round((decimal)(random.NextDouble() * 9_000 + 1_000), 2);
            var timestamp = Start.AddMinutes(index / 3 * intervalMinutes);
            if (index % 50 == 49)
                timestamp = timestamp.AddDays(-1);

            if (random.Next(2) == 0)
            {
                Post(timestamp, "buy", (security, notional, 0m), (cash[account], 0m, notional));
            }
            else
            {
                var gain = Math.Round(notional * 0.01m, 2);
                var realized = new LedgerAccount($"Revenue:Trading:Realized:SYM{symbol:D4}", LedgerAccountType.Revenue, $"SYM{symbol:D4}", $"FA{account + 1}");
                Post(timestamp, "sell", (cash[account], notional + gain, 0m), (security, 0m, notional), (realized, 0m, gain));
            }

            var fee = Math.Round(notional * 0.0005m, 2) + 0.01m;
            Post(timestamp, "commission", (commission, fee, 0m), (cash[account], 0m, fee));
        }

        var periodEnd = Start.AddMinutes(TradeCount / 3 * intervalMinutes + 2);
        var periodStart = ShortPeriod ? periodEnd.AddDays(-7) : Start.AddDays(-40);
        _request = new LedgerReportPackRequest(
            "bench-pack", "fund-bench", "bench-period", periodStart, periodEnd, periodEnd,
            "USD", "benchmark", ShortPeriod ? periodEnd : new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            reconciliationEvidenceLinks: ["recon:bench-run"],
            approvalEvidenceLinks: ["approval:bench-review"]);

        void Post(DateTimeOffset timestamp, string description, params (LedgerAccount Account, decimal Debit, decimal Credit)[] lines)
        {
            var journalId = NextGuid();
            _ledger.Post(new JournalEntry(journalId, timestamp, description, lines
                .Select(line => new LedgerEntry(NextGuid(), journalId, timestamp, line.Account, line.Debit, line.Credit, description))
                .ToArray()));
        }

        Guid NextGuid()
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }
    }

    [Benchmark]
    public LedgerFinancialStatements BuildPeriodStatements()
        => LedgerFinancialStatementBuilder.BuildForPeriod(_ledger, _request.PeriodStart, _request.AsOf);

    /// <summary>The full governed report pack, including per-row line provenance and its CSV.</summary>
    [Benchmark]
    public int BuildReportPack()
        => LedgerReportPackBuilder.Build(_ledger, _request).LineProvenance.Count;
}
