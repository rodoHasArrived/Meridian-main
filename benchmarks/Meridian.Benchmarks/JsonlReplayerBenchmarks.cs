using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Replay;

namespace Meridian.Benchmarks;

/// <summary>
/// Historical replay through <see cref="JsonlReplayer"/>, the reader every backtest uses: source
/// validation, bounded external sort into one spooled file of ordered segments, and paged
/// read-back that merges those segments.
/// </summary>
/// <remarks>
/// Data is a deterministic synthetic random walk (seed 42) of trades, one per symbol per second,
/// one JSONL file per symbol in a shared directory, replayed with a symbol rank map the way
/// <c>BacktestEngine.BuildSymbolStreamsAsync</c> does for a flat data root. Each file is
/// in time order, so either size spools about one segment per symbol and needs no merge pass. The
/// fixture is written once per parameter set and removed afterwards.
/// </remarks>
[MemoryDiagnoser]
public class JsonlReplayerBenchmarks
{
    private const int Symbols = 20;
    private string _dataRoot = null!;
    private Dictionary<string, int> _symbolOrder = null!;

    [Params(5_000, 20_000)]
    public int EventsPerSymbol;

    [GlobalSetup]
    public void Setup()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-jsonl-replay-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _symbolOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var start = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        var random = new Random(42);
        for (var s = 0; s < Symbols; s++)
        {
            var symbol = $"S{s:D3}";
            _symbolOrder[symbol] = s;
            using var writer = new StreamWriter(Path.Combine(_dataRoot, $"{symbol}_trades.jsonl"));
            var price = 50m + s;
            for (var i = 0; i < EventsPerSymbol; i++)
            {
                var timestamp = start.AddSeconds(i);
                var next = Math.Max(1m, price + Math.Round(price * (decimal)(random.NextDouble() - 0.5) * 0.004m, 2));
                var trade = new Trade(timestamp, symbol, next, 100 + i % 900,
                    i % 2 == 0 ? AggressorSide.Buy : AggressorSide.Sell, i + 1, "bench", "XNYS");
                var evt = MarketEvent.Trade(timestamp, symbol, trade, "bench", i + 1);
                writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
                price = next;
            }
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Benchmark]
    public async Task<long> ReplayAllSymbols()
    {
        long checksum = 0;
        await foreach (var evt in new JsonlReplayer(_dataRoot, _symbolOrder).ReadEventsAsync())
            checksum += evt.Sequence;
        return checksum;
    }
}
