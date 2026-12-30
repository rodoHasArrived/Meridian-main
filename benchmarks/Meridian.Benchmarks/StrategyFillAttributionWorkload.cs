using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Deterministic retained fills and a fixed-iteration probe. Only the production Compare call is
/// timed; fixture construction, correctness checks, serialization and hashing are outside it.
/// </summary>
internal sealed class StrategyFillAttributionWorkload
{
    private const int OrdersPerSide = 20;
    private static readonly DateTimeOffset Open = new(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly From = new(2026, 1, 1);
    private static readonly DateOnly To = new(2026, 3, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private StrategyFillAttributionWorkload(int symbols, string caseName,
        StrategyRunEntry backtest, StrategyRunEntry observed)
    {
        Symbols = symbols;
        Case = caseName;
        Backtest = backtest;
        Observed = observed;
    }

    public int Symbols { get; }
    public string Case { get; }
    public StrategyRunEntry Backtest { get; }
    public StrategyRunEntry Observed { get; }

    public static StrategyFillAttributionWorkload Create(int symbols, string caseName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(symbols, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(symbols, 1_000);
        if (caseName is not ("mixed" or "identical"))
            throw new ArgumentException("Case must be mixed or identical.", nameof(caseName));

        var mixed = caseName == "mixed";
        var expected = new List<FillEvent>(symbols * OrdersPerSide * 2);
        var actual = new List<FillEvent>(symbols * (OrdersPerSide + 4) * 2);
        for (var symbol = 0; symbol < symbols; symbol++)
        {
            for (var side = 0; side < 2; side++)
            {
                var direction = side == 0 ? 1L : -1L;
                var price = side == 0 ? 100m : 110m;
                for (var slot = 0; slot < OrdersPerSide; slot++)
                {
                    Add(expected, symbol, side, slot, 1, 10 * direction, price, 1m, false);
                    if (mixed && slot == 0)
                        continue;

                    var observedPrice = price + (mixed ? direction * 0.25m : 0m);
                    if (slot % 5 == 2)
                    {
                        // Four orders per side have two fills. Mixed: 8 units versus 10; identical: 10.
                        var half = (mixed ? 4L : 5L) * direction;
                        var spread = mixed ? direction * 0.5m : 0m;
                        Add(actual, symbol, side, slot, 2, half, observedPrice - spread, 0.5m, true, 1);
                        Add(actual, symbol, side, slot, 2, half, observedPrice + spread,
                            mixed ? 0.75m : 0.5m, true, 2);
                    }
                    else
                    {
                        Add(actual, symbol, side, slot, 2, 10 * direction, observedPrice,
                            mixed ? 1.25m : 1m, true);
                    }
                }

                if (mixed)
                    Add(actual, symbol, side, OrdersPerSide, 2, 10 * direction,
                        price + direction * 0.25m, 1.25m, true);
            }
        }

        return new StrategyFillAttributionWorkload(symbols, caseName,
            CreateRun(RunType.Backtest, expected, symbols), CreateRun(RunType.Paper, actual, symbols));
    }

    private static void Add(List<FillEvent> target, int symbol, int side, int slot, short run,
        long quantity, decimal price, decimal commission, bool observed, short part = 1)
    {
        var serial = symbol * 100 + side * 30 + slot + 1;
        var id = new Guid(serial, run, 0, 0, 0, 0, 0, 0, 0, 0, 1);
        var fillId = new Guid(serial, run, part, 0, 0, 0, 0, 0, 0, 0, 1);
        var name = Symbol(symbol);
        if (observed && slot % 2 == 0)
            name = $" {name.ToLowerInvariant()} ";
        var at = Open.AddDays(slot * 2).AddHours(side).AddSeconds(observed ? 30 + (part - 1) * 10 : 0);
        target.Add(new FillEvent(fillId, id, name, quantity, price, commission, at, "synthetic-fill-account"));
    }

    private static string Symbol(int index) => $"SYN{index:D5}";

    private static StrategyRunEntry CreateRun(RunType type, IReadOnlyList<FillEvent> fills, int symbols)
    {
        var metrics = new BacktestMetrics(
            InitialCapital: 100_000m, FinalEquity: 100_000m, GrossPnl: 0m, NetPnl: 0m,
            TotalReturn: 0m, AnnualizedReturn: 0m, SharpeRatio: 0d, SortinoRatio: 0d, CalmarRatio: 0d,
            MaxDrawdown: 0m, MaxDrawdownPercent: 0m, MaxDrawdownRecoveryDays: 0, ProfitFactor: 0d,
            WinRate: 0d, TotalTrades: 0, WinningTrades: 0, LosingTrades: 0, TotalCommissions: 0m,
            TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: 0d,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(new BacktestRequest(From, To),
            Enumerable.Range(0, symbols).Select(Symbol).ToHashSet(StringComparer.Ordinal),
            [], [], fills, metrics, new global::Meridian.Ledger.Ledger(), TimeSpan.Zero, fills.Count);
        return new StrategyRunEntry(type == RunType.Backtest ? "synthetic-backtest" : "synthetic-observed",
            "synthetic-fill-comparison", "Synthetic fill comparison", type,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), result);
    }

    // Mixed, per symbol: 19 pairs per side, four sharing 8 units and fifteen sharing 10.
    // Shared units = 182 on each side. Cost = (182 + 182) * .25 = 91.
    // Backtest value = 182 * (100 + 110) = 38,220; cost = 23.81 bp after rounding.
    // Commissions = 38 * .25 = 9.50. Two absent and two extra orders total 4,200.
    public void Validate(StrategyRunFillComparison result)
    {
        var mixed = Case == "mixed";
        var matched = mixed ? 38 : 40;
        var only = mixed ? 2 : 0;
        var effect = mixed ? 91m : 0m;
        Require(result.Status == (mixed ? StrategyRunFillComparisonStatus.Differences : StrategyRunFillComparisonStatus.Agrees), "status");
        Require(result.BacktestRunId == Backtest.RunId && result.From == From && result.To == To, "run and period");
        Require(result.Matched == matched * Symbols && result.BacktestOnly == only * Symbols
            && result.ObservedOnly == only * Symbols, "paired and unpaired counts");
        Require(result.QuantityDifferences == (mixed ? 8 : 0) * Symbols, "quantity differences");
        Require(result.PriceEffect == effect * Symbols && result.PriceEffectBasisPoints == (mixed ? 23.81m : 0m), "price effect");
        Require(result.CommissionDifference == (mixed ? 9.5m : 0m) * Symbols, "commissions");
        Require(result.UnmatchedValue == (mixed ? 4_200m : 0m) * Symbols, "unmatched value");
        Require(result.MedianDelaySeconds == 30d && result.LargestDelaySeconds == 30d, "delay");
        var rows = Enumerable.Range(0, Math.Min(Symbols, 10))
            .Select(index => new StrategyRunFillSymbolComparison(Symbol(index), matched, only, only, effect));
        Require(result.Symbols is not null && result.Symbols.SequenceEqual(rows), "ordered symbol summaries");
    }

    private static void Require(bool condition, string field)
    {
        if (!condition)
            throw new InvalidOperationException($"The independent fill-attribution oracle rejected {field}.");
    }

    public static int Run(string[] args)
    {
        try
        {
            var options = Parse(args);
            var workload = Create(options.Symbols, options.Case);
            for (var i = 0; i < options.Warmups; i++)
                workload.Validate(StrategyRunFillAttribution.Compare(workload.Backtest, workload.Observed));

            var samples = new Sample[options.Repetitions];
            var results = new StrategyRunFillComparison[options.Repetitions];
            using var process = Process.GetCurrentProcess();
            using var resources = options.ResourceSamplingEnabled ? new ResourceProbe() : null;
            for (var i = 0; i < samples.Length; i++)
            {
                var cpu = process.TotalProcessorTime;
                var gen0 = GC.CollectionCount(0);
                var gen1 = GC.CollectionCount(1);
                var gen2 = GC.CollectionCount(2);
                var paused = GC.GetTotalPauseDuration();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                var comparison = StrategyRunFillAttribution.Compare(workload.Backtest, workload.Observed);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                results[i] = comparison;
                samples[i] = new Sample(i + 1, elapsed, bytes,
                    (process.TotalProcessorTime - cpu).TotalMilliseconds,
                    GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2,
                    (GC.GetTotalPauseDuration() - paused).TotalMilliseconds);
            }
            var resourceMetrics = resources?.Finish();
            process.Refresh();
            var lifetimePeak = process.PeakWorkingSet64;

            // Full result equality, including detail text and ranked rows, is checked after all timers.
            var referenceJson = JsonSerializer.Serialize(results[0], JsonOptions);
            foreach (var result in results)
            {
                workload.Validate(result);
                Require(JsonSerializer.Serialize(result, JsonOptions) == referenceJson, "deterministic complete result");
            }
            var sorted = samples.Select(sample => sample.ElapsedMs).Order().ToArray();
            var median = Median(sorted);
            var deviations = sorted.Select(value => Math.Abs(value - median)).Order().ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "meridian.fill-attribution-probe.v1",
                options.Label,
                options.Symbols,
                options.Case,
                ordersPerSymbolPerSide = OrdersPerSide,
                expectedFillRows = workload.Backtest.Metrics!.Fills.Count,
                observedFillRows = workload.Observed.Metrics!.Fills.Count,
                options.Warmups,
                options.Repetitions,
                options.ResourceSamplingEnabled,
                environment = new
                {
                    runtime = RuntimeInformation.FrameworkDescription,
                    os = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    processors = Environment.ProcessorCount,
                    serverGc = GCSettings.IsServerGC,
                    gcLatencyMode = GCSettings.LatencyMode.ToString(),
                    gcAvailableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                    culture = CultureInfo.CurrentCulture.Name,
                    stopwatchFrequency = Stopwatch.Frequency
                },
                timings = new
                {
                    medianMs = median,
                    p95Ms = samples.Length >= 20 ? (double?)Percentile(sorted, 0.95) : null,
                    minimumMs = sorted[0],
                    maximumMs = sorted[^1],
                    medianAbsoluteDeviationMs = Median(deviations)
                },
                sampleScope = options.ResourceSamplingEnabled
                    ? "Only Compare is timed. Thread allocation excludes setup and checks. Process CPU/GC include the 10 ms resource sampler."
                    : "Only Compare is timed. Thread allocation excludes setup and checks. No periodic resource sampler runs.",
                memoryScope = options.ResourceSamplingEnabled
                    ? "Sampled managed bytes include uncollected garbage; short peaks can be missed. Results are retained until checks after timing. Lifetime RSS includes setup and warmup."
                    : "Sampled resource metrics are unavailable. Results are retained until checks after timing. Lifetime RSS includes setup and warmup.",
                resources = resourceMetrics,
                processLifetimePeakWorkingSetBytes = lifetimePeak,
                samples,
                oraclePassed = true,
                completeResultSha256 = Sha256Digest.ComputeUtf8(referenceJson),
                result = results[0]
            }, JsonOptions));
            return 0;
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            Console.Error.WriteLine("Use --fill-attribution [--symbols 1..1000] [--case mixed|identical] [--repetitions 3..100] [--warmups 0..20] [--label name] [--no-resource-sampling].");
            return 2;
        }
        catch (InvalidOperationException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static double Percentile(double[] sorted, double fraction) =>
        sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * fraction) - 1, 0, sorted.Length - 1)];

    private static double Median(double[] sorted) => sorted.Length % 2 == 1
        ? sorted[sorted.Length / 2]
        : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2d;

    private static Options Parse(string[] args)
    {
        var symbols = 100;
        var repetitions = 31;
        var warmups = 5;
        var caseName = "mixed";
        var label = "unlabelled";
        var resourceSamplingEnabled = true;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (!seen.Add(name))
                throw new ArgumentException($"Repeated option: {name}.");
            if (name == "--fill-attribution")
                continue;
            if (name == "--no-resource-sampling")
            {
                resourceSamplingEnabled = false;
                continue;
            }
            if (++i == args.Length)
                throw new ArgumentException($"Missing value for {name}.");
            var value = args[i];
            switch (name)
            {
                case "--symbols":
                    symbols = Count(value, name, 1, 1_000);
                    break;
                case "--repetitions":
                    repetitions = Count(value, name, 3, 100);
                    break;
                case "--warmups":
                    warmups = Count(value, name, 0, 20);
                    break;
                case "--case":
                    caseName = value;
                    break;
                case "--label" when value.Length is > 0 and <= 80:
                    label = value;
                    break;
                default:
                    throw new ArgumentException($"Unknown or invalid option: {name}.");
            }
        }
        return new Options(symbols, repetitions, warmups, caseName, label, resourceSamplingEnabled);
    }

    private static int Count(string value, string name, int minimum, int maximum)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count < minimum || count > maximum)
            throw new ArgumentException($"{name} must be an integer from {minimum} through {maximum}.");
        return count;
    }

    private sealed record Options(int Symbols, int Repetitions, int Warmups, string Case, string Label,
        bool ResourceSamplingEnabled);
    private sealed record Sample(int Sequence, double ElapsedMs, long ThreadAllocatedBytes,
        double ProcessCpuMs, int Gen0, int Gen1, int Gen2, double GcPauseMs);
}
