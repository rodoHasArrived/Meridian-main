using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Ledger;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Benchmarks;

/// <summary>
/// End-to-end daily-bar backtest replay with a strategy that trades every bar and keeps its
/// positions open, so each position accumulates fills (and their retained market-input
/// evidence) for the whole run. Run time and allocation should grow roughly linearly with
/// <see cref="Days"/>; a super-linear jump points at per-fill or per-day work that scales with
/// run history.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)]
public class RetainedEvidenceReplayBenchmarks
{
    private const int Symbols = 10;
    private static readonly DateOnly From = new(2020, 1, 1);

    private string _dataRoot = null!;
    private BacktestEngine _engine = null!;

    [Params(250, 1000)]
    public int Days;

    [GlobalSetup]
    public void Setup()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-bench-replay-{Guid.NewGuid():N}");
        var to = From.AddDays(Days - 1);
        for (var s = 0; s < Symbols; s++)
        {
            var symbol = $"S{s:D3}";
            var directory = Path.Combine(_dataRoot, symbol);
            Directory.CreateDirectory(directory);
            using var writer = new StreamWriter(Path.Combine(directory, $"{symbol}_bars_{From:yyyy-MM-dd}.jsonl"));
            var random = new Random(s);
            var price = 100m + s;
            var sequence = 1L;
            for (var date = From; date <= to; date = date.AddDays(1))
            {
                price = Math.Round(Math.Max(5m, price + (decimal)(random.NextDouble() - 0.5) * 2m), 2);
                var bar = new HistoricalBar(symbol, date, price, price + 1m, price - 1m, price, 1_000_000L, "bench", sequence++);
                var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "bench", bar.SequenceNumber);
                writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
            }
        }

        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Benchmark]
    public async Task<int> Replay()
    {
        var request = new BacktestRequest(From, From.AddDays(Days - 1), DataRoot: _dataRoot, InitialCash: 10_000_000m);
        var result = await _engine.RunAsync(request, new AccumulatingStrategy()).ConfigureAwait(false);
        return result.Fills.Count;
    }

    /// <summary>Buys 10 on two bars and sells 5 on the third, so positions never go flat.</summary>
    private sealed class AccumulatingStrategy : IBacktestStrategy
    {
        private int _bars;

        public string Name => "Accumulating";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx)
            => ctx.PlaceMarketOrder(bar.Symbol, ++_bars % 3 == 0 ? -5 : 10);
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }
}

/// <summary>
/// The retained market-input tags of one open position over <see cref="HeldFills"/> fills, with
/// a closing journal (which carries the full history) on every third fill, as
/// <c>SimulatedPortfolio</c> posts them.
/// </summary>
[MemoryDiagnoser]
public class RetainedMarketInputTagBenchmarks
{
    private MarketDataInputEvidence[][] _fillInputs = null!;

    [Params(250, 1000)]
    public int HeldFills;

    [GlobalSetup]
    public void Setup()
    {
        var observedAt = new DateTimeOffset(2020, 1, 1, 21, 0, 0, TimeSpan.Zero);
        _fillInputs = Enumerable.Range(0, HeldFills)
            .Select(index => MarketDataInputEvidenceTags.Freeze([new MarketDataInputEvidence(
                ProviderId: "bench",
                EventReference: $"bench:S000:HistoricalBar:{index}:{observedAt.AddDays(index):O}",
                ObservedAt: observedAt.AddDays(index))])!.ToArray())
            .ToArray();
    }

    /// <summary>The previous approach: merge, deduplicate and serialize the whole history per fill.</summary>
    [Benchmark(Baseline = true)]
    public int RebuildFromFullHistory()
    {
        IReadOnlyList<MarketDataInputEvidence> retained = _fillInputs[0];
        var characters = 0;
        for (var fill = 1; fill < _fillInputs.Length; fill++)
        {
            retained = retained.Concat(_fillInputs[fill]).Distinct().ToArray();
            if (fill % 3 == 0)
                characters += MarketDataInputEvidenceTags.Create(retained)[MarketDataInputEvidenceTags.InputsTag].Length;
        }

        return characters;
    }

    /// <summary>What <c>SimulatedPortfolio</c> does: each close keeps an immutable point in the history.</summary>
    [Benchmark]
    public MarketDataInputEvidenceSnapshot[] RetainSnapshotPerClose()
    {
        var retained = new MarketDataInputEvidenceHistory(_fillInputs[0]);
        var closes = new MarketDataInputEvidenceSnapshot[(_fillInputs.Length - 1) / 3];
        for (var fill = 1; fill < _fillInputs.Length; fill++)
        {
            retained.Append(_fillInputs[fill]);
            if (fill % 3 == 0)
                closes[(fill / 3) - 1] = retained.Snapshot();
        }

        return closes;
    }

    /// <summary>The cost when every close's tag text is also read, as a durable journal log does.</summary>
    [Benchmark]
    public int AppendToHistory()
    {
        var retained = new MarketDataInputEvidenceHistory(_fillInputs[0]);
        var characters = 0;
        for (var fill = 1; fill < _fillInputs.Length; fill++)
        {
            retained.Append(_fillInputs[fill]);
            if (fill % 3 == 0)
                characters += retained.ToTags()[MarketDataInputEvidenceTags.InputsTag].Length;
        }

        return characters;
    }
}

/// <summary>
/// One account's lines up to an as-of date, read for each of 50 accounts, as the backtest
/// integrity check and ledger report packs read them.
/// </summary>
[MemoryDiagnoser]
public class LedgerAccountEntriesBenchmarks
{
    private const int AccountCount = 50;
    private Meridian.Ledger.Ledger _ledger = null!;
    private LedgerAccount[] _accounts = null!;
    private DateTimeOffset _asOf;

    [Params(5_000, 50_000)]
    public int Journals;

    [GlobalSetup]
    public void Setup()
    {
        _ledger = new Meridian.Ledger.Ledger();
        _accounts = Enumerable.Range(0, AccountCount)
            .Select(static index => new LedgerAccount($"Asset {index}", LedgerAccountType.Asset))
            .ToArray();
        var equity = new LedgerAccount("Equity", LedgerAccountType.Equity);
        var start = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var random = new Random(7);
        for (var index = 0; index < Journals; index++)
        {
            var timestamp = start.AddMinutes(index - (random.Next(10) == 0 ? random.Next(500) : 0));
            var amount = 10m + index % 7;
            _ledger.PostLines(timestamp, $"Journal {index}",
                [(_accounts[index % AccountCount], amount, 0m), (equity, 0m, amount)]);
        }

        _asOf = start.AddMinutes(Journals * 0.75);
    }

    [Benchmark]
    public int EntriesAsOfForEveryAccount()
    {
        var lines = 0;
        foreach (var account in _accounts)
            lines += _ledger.GetEntries(account, from: null, to: _asOf).Count;
        return lines;
    }
}
