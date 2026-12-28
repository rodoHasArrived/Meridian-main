using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.DataIntegration.Historical;
using Meridian.Domain.Events;

namespace Meridian.Benchmarks;

/// <summary>
/// The stored-trades price chart: one busy day, and a month of compressed days. <c>Restart</c> reads
/// closed minutes from disk with a new service. <c>Repeat</c> asks
/// again, as a change of timeframe does.
/// </summary>
/// <remarks>Deterministic seed-42 trades of one symbol, with as many quotes stored beside them.</remarks>
[MemoryDiagnoser]
public class HistoricalBarsBenchmarks
{
    private static readonly DateOnly FirstDay = new(2024, 1, 2);
    private string _root = null!;
    private HistoricalDataQueryService _warm = null!;
    private HistoricalBarsQuery _query = null!;
    private HistoricalBarsResult _fullScan = null!;

    [Params("1 day x 400k", "20 gzip days x 100k")]
    public string Shape = "";

    [GlobalSetup]
    public async Task Setup()
    {
        var (days, perDay, gzip) = Shape.StartsWith('1') ? (1, 400_000, false) : (20, 100_000, true);
        _root = Path.Combine(Path.GetTempPath(), $"meridian-bars-bench-{Guid.NewGuid():N}");
        var random = new Random(42);
        for (var d = 0; d < days; d++)
        {
            var day = FirstDay.AddDays(d);
            var open = new DateTimeOffset(day.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero);
            using var trades = Create("Trade", day, gzip);
            using var quotes = Create("BboQuote", day, gzip);
            for (var i = 0; i < perDay; i++)
            {
                var at = open.AddTicks(TimeSpan.FromHours(6.5).Ticks / perDay * i);
                var price = 100m + random.Next(4_000) / 100m;
                var trade = new Trade(at, "BENCH", price, random.Next(1, 1_000), AggressorSide.Buy, i + 1, "BENCH", "XNAS");
                trades.WriteLine(JsonSerializer.Serialize(MarketEvent.Trade(at, "BENCH", trade, "BENCH", i + 1), MarketDataJsonContext.HighPerformanceOptions));
                var quote = new BboQuotePayload(at, "BENCH", price, 1, price + 0.01m, 1, price, 0.01m, i + 1, "BENCH", "XNAS");
                quotes.WriteLine(JsonSerializer.Serialize(MarketEvent.BboQuote(at, "BENCH", quote, "BENCH", i + 1), MarketDataJsonContext.HighPerformanceOptions));
            }
        }

        _query = new HistoricalBarsQuery("BENCH", 60, FirstDay, FirstDay.AddDays(days), MaxBars: 1_500);
        _warm = new HistoricalDataQueryService(_root);
        _fullScan = await _warm.GetBarsAsync(_query);
        if (!_fullScan.Success || _fullScan.Bars.Sum(static bar => bar.TradeCount) != days * perDay)
            throw new InvalidOperationException("The bars do not hold every stored trade.");
    }

    [GlobalCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [Benchmark]
    public Task<HistoricalBarsResult> Restart() => new HistoricalDataQueryService(_root).GetBarsAsync(_query);

    [Benchmark]
    public Task<HistoricalBarsResult> FirstRead() => new HistoricalDataQueryService(_root, null, projectionDirectory: null).GetBarsAsync(_query);

    [Benchmark]
    public Task<HistoricalBarsResult> ProjectedRead() =>
        new HistoricalDataQueryService(_root, null, projectionDirectory: Path.Combine(_root, "_minutes")).GetBarsAsync(_query);

    [Benchmark]
    public Task<HistoricalBarsResult> Repeat() => _warm.GetBarsAsync(_query);

    // --cold-bars launches a fresh runtime so the timer includes JIT and the first cache read.
    internal static async Task<int> RunColdAsync(string[] args)
    {
        var index = Array.IndexOf(args, "--read-root");
        if (index >= 0)
        {
            var started = Stopwatch.GetTimestamp();
            var bars = await new HistoricalDataQueryService(args[index + 1]).GetBarsAsync(
                new HistoricalBarsQuery("BENCH", 60, FirstDay, FirstDay.AddDays(20), MaxBars: 1_500));
            var elapsed = Stopwatch.GetElapsedTime(started);
            Console.WriteLine($"Cold process read {bars.Bars.Count} bars in {elapsed.TotalMilliseconds:F2} ms");
            var expected = await File.ReadAllTextAsync(Path.Combine(args[index + 1], "expected.json"));
            if (!bars.Success || JsonSerializer.Serialize(bars.Bars) != expected)
                throw new InvalidDataException("Cold bars differ from the full scan.");
            return elapsed.TotalMilliseconds < 100 ? 0 : 1;
        }

        var benchmark = new HistoricalBarsBenchmarks { Shape = "20 gzip days x 100k" };
        try
        {
            await benchmark.Setup();
            // Repeat can hit the persisted view. Compare with the original compressed-file scan.
            await File.WriteAllTextAsync(Path.Combine(benchmark._root, "expected.json"), JsonSerializer.Serialize(benchmark._fullScan.Bars));
            var start = new ProcessStartInfo(Environment.ProcessPath!);
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(HistoricalBarsBenchmarks).Assembly.Location);
            start.ArgumentList.Add("--cold-bars");
            start.ArgumentList.Add("--read-root");
            start.ArgumentList.Add(benchmark._root);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        finally
        {
            benchmark.Cleanup();
        }
    }

    private StreamWriter Create(string type, DateOnly day, bool gzip)
    {
        var path = Path.Combine(_root, "BENCH", type, $"{day:yyyy-MM-dd}.jsonl" + (gzip ? ".gz" : ""));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Stream file = File.Create(path);
        return new StreamWriter(gzip ? new GZipStream(file, CompressionLevel.Fastest) : file);
    }
}
