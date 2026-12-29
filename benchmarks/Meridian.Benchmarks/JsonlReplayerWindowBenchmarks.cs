using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Replay;

namespace Meridian.Benchmarks;

/// <summary>
/// A backtest window shorter than the captured history. <c>FullReplayThenFilter</c> is what
/// <c>BacktestEngine</c> did before the replayer took the window: replay (validate, sort, spool,
/// merge, read back) every event, then drop those outside the request dates.
/// <c>WindowedReplay</c> validates every event but spools only the window.
/// </summary>
/// <remarks>
/// Deterministic seed-42 trades: 20 symbols, 20 UTC days, 500 trades per symbol per day
/// (200,000 events), one JSONL file per symbol and day. The window always ends on the last day.
/// Both methods return the same checksum for a given window.
/// </remarks>
[MemoryDiagnoser]
public class JsonlReplayerWindowBenchmarks
{
    private const int Symbols = 20;
    private const int Days = 20;
    private const int TradesPerSymbolDay = 500;
    private static readonly DateOnly FirstDay = new(2024, 1, 2);

    private string _dataRoot = null!;
    private Dictionary<string, int> _symbolOrder = null!;
    private DateOnly _from;
    private DateOnly _to;

    [Params(1, 5, 20)]
    public int WindowDays;

    [GlobalSetup]
    public void Setup()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-jsonl-window-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _symbolOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        _to = FirstDay.AddDays(Days - 1);
        _from = _to.AddDays(1 - WindowDays);
        var random = new Random(42);
        long sequence = 0;
        for (var s = 0; s < Symbols; s++)
        {
            var symbol = $"S{s:D3}";
            _symbolOrder[symbol] = s;
            var price = 50m + s;
            for (var d = 0; d < Days; d++)
            {
                var day = FirstDay.AddDays(d);
                var open = new DateTimeOffset(day.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero);
                using var writer = new StreamWriter(Path.Combine(_dataRoot, $"{symbol}_{day:yyyy-MM-dd}_trades.jsonl"));
                for (var i = 0; i < TradesPerSymbolDay; i++)
                {
                    var timestamp = open.AddSeconds(i * 40);
                    var next = Math.Max(1m, price + Math.Round(price * (decimal)(random.NextDouble() - 0.5) * 0.004m, 2));
                    var trade = new Trade(timestamp, symbol, next, 100 + i % 900,
                        i % 2 == 0 ? AggressorSide.Buy : AggressorSide.Sell, ++sequence, "bench", "XNYS");
                    var evt = MarketEvent.Trade(timestamp, symbol, trade, "bench", sequence);
                    writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
                    price = next;
                }
            }
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Benchmark(Baseline = true)]
    public async Task<long> FullReplayThenFilter()
    {
        long checksum = 0;
        await foreach (var evt in new JsonlReplayer(_dataRoot, _symbolOrder).ReadEventsAsync())
        {
            var date = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);
            if (date < _from || date > _to)
                continue;
            checksum = checksum * 31 + evt.Sequence;
        }

        return checksum;
    }

    [Benchmark]
    public async Task<long> WindowedReplay()
    {
        long checksum = 0;
        await foreach (var evt in new JsonlReplayer(_dataRoot, _symbolOrder, _from, _to).ReadEventsAsync())
            checksum = checksum * 31 + evt.Sequence;
        return checksum;
    }
}
