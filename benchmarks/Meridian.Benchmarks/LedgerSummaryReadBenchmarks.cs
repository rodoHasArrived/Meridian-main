using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Measures <see cref="LedgerReadService.BuildSummaryAsync(StrategyRunEntry, CancellationToken)"/>
/// end to end with a security lookup wired, as the workstation strategy-run ledger, portfolio,
/// reconciliation and Security Master reads call it.
/// </summary>
/// <remarks>
/// The synthetic run holds <see cref="SymbolCount"/> long positions, each spread over
/// <see cref="FinancialAccountCount"/> financial accounts and bought on
/// <see cref="JournalsPerSymbol"/> days with complete native-unit and currency evidence. The lookup
/// answers from memory, so the measurement covers the read model and identity request build, not
/// Security Master storage. <c>AsOf</c> cuts the run at its midpoint. The setup fails unless every
/// trial-balance security resolves, so the full lookup path is measured.
/// </remarks>
[MemoryDiagnoser]
public class LedgerSummaryReadBenchmarks
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);
    private LedgerReadService _service = null!;
    private StrategyRunEntry _entry = null!;
    private DateTimeOffset _asOf;

    [Params(250, 1_000)]
    public int SymbolCount { get; set; }

    [Params(2)]
    public int FinancialAccountCount { get; set; }

    [Params(10)]
    public int JournalsPerSymbol { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        // Security accounts key dictionaries by security id, so ids whose hash codes collide would
        // measure a linear scan the product does not perform. Fail rather than report such a run.
        var distinctHashes = Enumerable.Range(0, SymbolCount)
            .Select(index => LedgerSummaryReadWorkload.SecurityId(LedgerSummaryReadWorkload.Symbol(index)).GetHashCode())
            .Distinct().Count();
        if (distinctHashes < SymbolCount * 99 / 100)
            throw new InvalidOperationException(
                $"Synthetic security ids hash to {distinctHashes} distinct codes for {SymbolCount} symbols.");

        _entry = LedgerSummaryReadWorkload.CreateEntry(SymbolCount, FinancialAccountCount, JournalsPerSymbol);
        _asOf = Start.AddDays(JournalsPerSymbol / 2).AddHours(12);
        var lookup = new InMemorySecurityReferenceLookup();
        _service = new LedgerReadService(lookup);

        var summary = _service.BuildSummaryAsync(_entry).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("The synthetic run did not produce a ledger summary.");
        Console.WriteLine($"// LedgerSummaryRead {SymbolCount}x{FinancialAccountCount} lookup per summary: {lookup.Reads}");
        if (summary.SecurityMissingCount != 0 || summary.SecurityResolvedCount != SymbolCount * FinancialAccountCount)
            throw new InvalidOperationException(
                $"Expected {SymbolCount * FinancialAccountCount} resolved securities, got {summary.SecurityResolvedCount} resolved and {summary.SecurityMissingCount} missing.");
    }

    [Benchmark(Baseline = true)]
    public async Task<int> Final()
        => Checksum(await _service.BuildSummaryAsync(_entry).ConfigureAwait(false));

    [Benchmark]
    public async Task<int> AsOf()
        => Checksum(await _service.BuildSummaryAsync(_entry, _asOf).ConfigureAwait(false));


    private static int Checksum(LedgerSummary? summary)
    {
        var hash = new HashCode();
        hash.Add(summary?.JournalEntryCount);
        hash.Add(summary?.SecurityResolvedCount);
        foreach (var line in summary?.TrialBalance ?? [])
        {
            hash.Add(line.Balance);
            hash.Add(line.Security?.SecurityId);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// Answers from memory and counts the reads a store-backed lookup would issue: one per
    /// unprepared identity read and one per prepared batch.
    /// </summary>
    internal sealed class InMemorySecurityReferenceLookup : IBatchSecurityReferenceLookup
    {
        private readonly bool _prepared;

        public InMemorySecurityReferenceLookup()
            : this(prepared: false, new ReadCounter())
        {
        }

        private InMemorySecurityReferenceLookup(bool prepared, ReadCounter counter)
        {
            _prepared = prepared;
            Reads = counter;
        }

        public ReadCounter Reads { get; }

        public Task<ISecurityReferenceLookup> PrepareAsync(IReadOnlyCollection<Guid> securityIds, CancellationToken ct)
        {
            Reads.BatchReads++;
            return Task.FromResult<ISecurityReferenceLookup>(new InMemorySecurityReferenceLookup(prepared: true, Reads));
        }

        public Task<WorkstationSecurityReference?> GetByCanonicalAsync(
            SecurityReferenceLookupRequest request,
            CancellationToken ct = default)
        {
            if (request.SecurityId is not { } id)
                return GetBySymbolAsync(request.Symbol!, ct);
            if (!_prepared)
                Reads.SingleReads++;
            return Task.FromResult<WorkstationSecurityReference?>(Reference(id, request.Symbol));
        }

        public Task<WorkstationSecurityReference?> GetBySymbolAsync(string symbol, CancellationToken ct = default)
        {
            Reads.SymbolReads++;
            return Task.FromResult<WorkstationSecurityReference?>(Reference(LedgerSummaryReadWorkload.SecurityId(symbol), symbol));
        }

        private static WorkstationSecurityReference Reference(Guid id, string? symbol)
            => new(id, symbol ?? "unknown", "Equity", "USD", SecurityStatusDto.Active, symbol);
    }

    internal sealed class ReadCounter
    {
        public int SingleReads { get; set; }
        public int BatchReads { get; set; }
        public int SymbolReads { get; set; }
        public override string ToString() => $"single-id reads={SingleReads}, batch reads={BatchReads}, symbol reads={SymbolReads}";
    }
}

/// <summary>Deterministic strategy run used by <see cref="LedgerSummaryReadBenchmarks"/>.</summary>
public static class LedgerSummaryReadWorkload
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);

    public static string Symbol(int index) => $"SYM{index:D5}";

    /// <summary>
    /// A deterministic security id derived from a digest of the symbol. Security Master ids are
    /// random or digest-derived, so their hash codes are well spread. An earlier fixture built ids
    /// from the symbol index, and <see cref="Guid.GetHashCode"/> (an XOR of its four 32-bit words)
    /// folded 1,000 of them into 10 hash codes, so every dictionary keyed by a security account
    /// degraded to a linear scan and the benchmark grew faster than the product does.
    /// </summary>
    public static Guid SecurityId(string symbol)
        => new(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"ledger-summary-benchmark:{symbol}")).AsSpan(0, 16));

    public static StrategyRunEntry CreateEntry(int symbolCount, int accountCount, int journalsPerSymbol)
    {
        var ledger = new Meridian.Ledger.Ledger(LedgerPolicy.Trading());
        for (var day = 0; day < journalsPerSymbol; day++)
        {
            for (var index = 0; index < symbolCount; index++)
            {
                var symbol = Symbol(index);
                for (var account = 0; account < accountCount; account++)
                {
                    var accountId = $"synthetic-account-{account}";
                    SecurityTradePosting[] legs = [new(SecurityTradePostingKind.OpenLong, 10m, 1_000m + index + day * 0.25m)];
                    var metadata = SecurityTradePositionEvidence.WithPostings(
                        new(Symbol: symbol, FinancialAccountId: accountId, SecurityId: SecurityId(symbol)),
                        legs, SecurityLotUnitKind.Shares, 1m);
                    var lines = legs.SelectMany(leg => SecurityTradePostingProjector.Project(
                        leg, LedgerSecurityKey.From(metadata.SecurityId, symbol), accountId)).ToArray();
                    ledger.PostLines(Start.AddDays(day).AddSeconds(index * accountCount + account),
                        $"Synthetic buy {symbol}", lines, metadata);
                }
            }
        }

        var end = Start.AddDays(journalsPerSymbol);
        var request = new BacktestRequest(
            From: DateOnly.FromDateTime(Start.UtcDateTime),
            To: DateOnly.FromDateTime(end.UtcDateTime),
            Symbols: Enumerable.Range(0, symbolCount).Select(Symbol).ToArray(),
            InitialCash: 1_000_000m,
            DataRoot: "./data");
        var metrics = new BacktestMetrics(
            InitialCapital: 1_000_000m, FinalEquity: 1_000_000m, GrossPnl: 0m, NetPnl: 0m,
            TotalReturn: 0m, AnnualizedReturn: 0m, SharpeRatio: 0, SortinoRatio: 0, CalmarRatio: 0,
            MaxDrawdown: 0m, MaxDrawdownPercent: 0m, MaxDrawdownRecoveryDays: 0, ProfitFactor: 0,
            WinRate: 0, TotalTrades: 0, WinningTrades: 0, LosingTrades: 0, TotalCommissions: 0m,
            TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: 0,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(
            Request: request,
            Universe: new HashSet<string>(request.Symbols!, StringComparer.OrdinalIgnoreCase),
            Snapshots: [],
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: ledger,
            ElapsedTime: TimeSpan.FromMinutes(1),
            TotalEventsProcessed: ledger.Journal.Count);

        return new StrategyRunEntry(
            RunId: "ledger-summary-benchmark",
            StrategyId: "synthetic-strategy",
            StrategyName: "Synthetic strategy",
            RunType: RunType.Backtest,
            StartedAt: Start,
            EndedAt: end,
            Metrics: result);
    }
}
