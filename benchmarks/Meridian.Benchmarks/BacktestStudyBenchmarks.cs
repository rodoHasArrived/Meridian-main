using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Benchmarks;

/// <summary>
/// Strategy Builder studies over ten years of synthetic daily bars for one instrument, with a second
/// instrument stored beside it. Every run of a study reads the same bars, so these measure how much
/// of a study is spent reading them. <see cref="FilePerSession"/> is how scheduled backfills store
/// bars; the other layout is one file per symbol.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class BacktestStudyBenchmarks
{
    private static readonly DateOnly From = new(2015, 1, 1);
    private static readonly DateOnly To = new(2024, 12, 31);
    private static readonly StrategyBuilderParameterRange[] Ranges =
        [new("entry_z", [1, 1.5, 2, 2.5]), new("max_hold_days", [5, 10, 20])];

    internal bool HostedPreflight { get; init; }
    private string _root = null!;
    private StrategyBuilderBacktestService _backtests = null!;
    private StrategyBuilderResearchService _research = null!;
    private StrategyBuilderBacktestRequest _request = null!;

    [Params(true, false)]
    public bool FilePerSession;

    [GlobalSetup]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"meridian-study-bench-{Guid.NewGuid():N}");
        var random = new Random(42);
        foreach (var symbol in new[] { "SPY", "TLT" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, symbol, "HistoricalBar")).FullName;
            var price = 100m;
            for (var date = From; date <= To; date = date.AddDays(1))
            {
                if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                    continue;
                var close = Math.Max(5m, price + Math.Round(price * (decimal)(random.NextDouble() - 0.495) * 0.03m, 2));
                var bar = new HistoricalBar(symbol, date, price, Math.Max(price, close) + 0.5m, Math.Min(price, close) - 0.5m,
                    close, 1_000_000, "bench", date.DayNumber, PriceBasis: HistoricalPriceBasis.Raw);
                var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "bench", bar.SequenceNumber);
                File.AppendAllText(
                    Path.Combine(directory, FilePerSession ? $"bar_daily_{date:yyyy-MM-dd}.jsonl" : "bar_daily.jsonl"),
                    JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions) + "\n");
                price = close;
            }
        }

        _backtests = new StrategyBuilderBacktestService(
            _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions { RootPath = _root }),
                backtestPreflightService: HostedPreflight ? new Meridian.Backtesting.BacktestPreflightService() : null),
            _root);
        _research = new StrategyBuilderResearchService(_backtests);
        _request = new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.MeanReversionDip(), From, To,
            CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);
    }

    [GlobalCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [Benchmark]
    public async Task<StrategyBuilderBacktestResponse> SingleBacktest() =>
        await _backtests.RunAsync(_request) is { Summary: not null } response ? response : throw new InvalidOperationException("The backtest was refused.");

    [Benchmark]
    public async Task<StrategyBuilderSweepResponse> SweepOf12() =>
        await _research.SweepAsync(new StrategyBuilderSweepRequest(_request, Ranges)) is { BestRun: not null } response
            ? response
            : throw new InvalidOperationException("The sweep was refused.");

    [Benchmark]
    public async Task<StrategyBuilderWalkForwardResponse> WalkForwardOf12Combinations() =>
        await _research.WalkForwardAsync(new StrategyBuilderWalkForwardRequest(_request, Ranges, TrainingDays: 730, TestDays: 365)) is { Error: null } response
            ? response
            : throw new InvalidOperationException("The study was refused.");
}
