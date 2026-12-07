using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Benchmarks;

/// <summary>
/// End-to-end daily-bar replay through <see cref="BacktestEngine.RunAsync"/>: JSONL read, merge,
/// strategy dispatch, fills, ledger posting, day-end snapshots with ledger integrity checks, and
/// metrics. Two strategy shapes: one reads <c>ctx.Positions</c> on every bar and trades every few
/// bars (a signal strategy); the other also reads <c>ctx.PortfolioValue</c> on every bar to size
/// each symbol to a weight of current equity (a rebalancing strategy).
/// </summary>
/// <remarks>
/// Data is a deterministic synthetic random walk (seed 42) of one bar per symbol per calendar day,
/// written once per parameter set to a temp directory and removed afterwards. Scaling the symbol
/// count at a fixed day count exposes per-bar work that grows with the size of the book.
/// </remarks>
[MemoryDiagnoser]
[ShortRunJob]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class BacktestReplayBenchmarks
{
    private static readonly DateOnly From = new(2020, 1, 1);
    private string _dataRoot = null!;
    private BacktestEngine _engine = null!;
    private BacktestRequest _request = null!;

    [Params(10, 40)]
    public int Symbols;

    [Params(250)]
    public int Days;

    [GlobalSetup]
    public void Setup()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-replay-bench-{Guid.NewGuid():N}");
        var to = From.AddDays(Days - 1);
        var random = new Random(42);
        for (var s = 0; s < Symbols; s++)
        {
            var symbol = $"S{s:D3}";
            var directory = Path.Combine(_dataRoot, symbol);
            Directory.CreateDirectory(directory);
            using var writer = new StreamWriter(Path.Combine(directory, $"{symbol}_bars_{From:yyyy-MM-dd}.jsonl"));
            var price = 50m + s;
            var sequence = 1L;
            for (var date = From; date <= to; date = date.AddDays(1))
            {
                var close = Math.Max(1m, price + Math.Round(price * (decimal)(random.NextDouble() - 0.5) * 0.04m, 2));
                var bar = new HistoricalBar(symbol, date, price, Math.Max(price, close) + 0.5m,
                    Math.Min(price, close) - 0.5m, close, 1_000_000, "bench", sequence++);
                var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "bench", bar.SequenceNumber);
                writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
                price = close;
            }
        }

        _engine = new BacktestEngine(
            NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()));
        _request = new BacktestRequest(From, to, DataRoot: _dataRoot, InitialCash: 10_000_000m);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Benchmark]
    public Task<BacktestResult> ReplayDailyBars_ReadingPositionsEachBar()
        => _engine.RunAsync(_request, new PositionReadingStrategy());

    [Benchmark]
    public Task<BacktestResult> ReplayDailyBars_SizingToEquityEachBar()
        => _engine.RunAsync(_request, new EquitySizingStrategy(Symbols));

    private sealed class PositionReadingStrategy : IBacktestStrategy
    {
        private int _day;

        public string Name => "PositionReading";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

        public void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            var held = ctx.Positions.TryGetValue(bar.Symbol, out var position) ? position.Quantity : 0;
            if (held == 0 || (_day + bar.Symbol[^1]) % 3 == 0)
                ctx.PlaceMarketOrder(bar.Symbol, held > 0 ? -held / 2 - 1 : 10);
        }

        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) => _day++;
        public void OnFinished(IBacktestContext ctx) { }
    }

    private sealed class EquitySizingStrategy(int symbols) : IBacktestStrategy
    {
        private int _day;

        public string Name => "EquitySizing";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

        public void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            var equity = ctx.PortfolioValue;
            var held = ctx.Positions.TryGetValue(bar.Symbol, out var position) ? position.Quantity : 0;
            var weight = ((_day + bar.Symbol[^1]) % 5 + 1) / (5m * symbols);
            var target = (long)decimal.Floor(equity * weight / bar.Close);
            if (target != held && (_day + bar.Symbol[^1]) % 2 == 0)
                ctx.PlaceMarketOrder(bar.Symbol, target - held);
        }

        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) => _day++;
        public void OnFinished(IBacktestContext ctx) { }
    }
}
