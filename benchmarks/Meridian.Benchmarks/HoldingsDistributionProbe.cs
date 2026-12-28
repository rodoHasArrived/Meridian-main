#if !PIPELINE_BUDGET_ONLY
using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Ui.Services.Services;

namespace Meridian.Benchmarks;

internal static class HoldingsDistributionProbe
{
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 18, 21, 0, 0, TimeSpan.Zero);
    }

    // Reproducible input for browser/API-edge checks. The fixture is written only to a new temporary directory.
    public static int Example()
    {
        var root = Directory.CreateTempSubdirectory("synthetic-pair-").FullName;
        try
        {
            var positions = WriteBars(root, 1, 60, sparse: false, example: true);
            var service = new HoldingsLossStudyService(new StrategyBuilderDiscoveryService(root,
                new StrategyBuilderReferenceService(null)), new FixedClock());
            var request = new HoldingsLossStudyRequest(60, 0.90m, Trades: [new("AAA", -5)]);
            var book = new HoldingsLossBook(positions, "USD", 100_000m, static _ => null);
            var result = service.StudyAsync(book, request).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
            return result.Proposed is null ? 1 : 0;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public static int Run(string[] args)
    {
        // Pass --case=<id> once per workload for a like-for-like repeat of a noisy cell.
        var filter = args.Where(x => x.StartsWith("--case=", StringComparison.Ordinal)).Select(x => x[7..]).ToHashSet();
        bool filtered = filter.Count > 0;
        if (filter.Contains(""))
            return 2;
        foreach (int size in new[] { 20, HoldingsLossStudyService.MaximumHoldings })
            foreach (int sessions in new[] { 252, HoldingsLossStudyService.MaximumSessions })
                foreach (bool sparse in new[] { false, true })
                {
                    var root = Directory.CreateTempSubdirectory("synthetic-study-").FullName;
                    try
                    {
                        var positions = WriteBars(root, size, sessions, sparse);
                        var service = new HoldingsLossStudyService(new StrategyBuilderDiscoveryService(root,
                            new StrategyBuilderReferenceService(null)), new FixedClock());
                        var book = new HoldingsLossBook(positions, "USD", 5_000_000m, static _ => null);
                        foreach (bool paired in new[] { false, true })
                        {
                            var id = $"{size}x{sessions}-{(sparse ? "sparse" : "full")}-{(paired ? "pair" : "now")}";
                            if (filtered && !filter.Remove(id))
                                continue;
                            var request = new HoldingsLossStudyRequest(sessions, 0.95m, Trades: paired ? [new("S000", -50m)] : null);
                            HoldingsLossStudyDto RunStudy() => service.StudyAsync(book, request).GetAwaiter().GetResult();
                            var result = RunStudy();
                            if (result.Current is null || (result.Proposed is not null) != paired ||
                                result.Sessions != sessions - (sparse ? 2 : 0))
                                throw new InvalidOperationException($"{id} failed eligibility: {result.Summary}");
                            if (args.Contains("--diagnostics-only"))
                            {
                                // Reuse the exact unformatted values in Series. File reads and preparing
                                // the two vectors are excluded to isolate the incremental work.
                                var current = result.Series.Select(p => p.Change).ToArray();
                                var proposed = paired ? result.Series.Select(p => p.ProposedChange!.Value).ToArray() : null;
                                HoldingsLossStudyDto Attach() => result with
                                {
                                    Distribution = HoldingsLossDistribution.Create(result, current, proposed)
                                };
                                if (result.Distribution is null || Attach().Distribution != result.Distribution)
                                    throw new InvalidOperationException("Isolated diagnostics did not match the service.");
                                DistributionTiming.Measure($"diagnostics-{id}", result.Sessions, Attach, 100);
                                continue;
                            }
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(result, JsonSerializerOptions.Web);
                            var legacy = JsonNode.Parse(bytes)!.AsObject();
                            legacy.Remove("distribution");
                            Console.WriteLine($"wire-{id},{bytes.Length},{Sha256Digest.ComputeUtf8(legacy.ToJsonString())}");
                            DistributionTiming.Measure($"service-{id}", result.Sessions, RunStudy);
                            DistributionTiming.Measure($"view-{id}", result.Sessions,
                                () => HoldingsLossStudyPresentation.Build(result, null), 50);
                        }
                    }
                    finally
                    {
                        Directory.Delete(root, recursive: true);
                    }
                }
        return filter.Count == 0 ? 0 : 2;
    }

    private static HoldingsLossPosition[] WriteBars(string root, int size, int sessions, bool sparse, bool example = false)
    {
        var dates = Enumerable.Range(0, sessions * 2).Select(i => new DateOnly(2026, 12, 18).AddDays(-i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Take(sessions + 1).Reverse().ToArray();
        var positions = new HoldingsLossPosition[size];
        for (int j = 0; j < size; j++)
        {
            var symbol = example ? "AAA" : $"S{j:D3}";
            positions[j] = example ? new(symbol, 10m, 1m, 100m) : new(symbol, 100m, 1m, 10_000m);
            decimal close = 100m;
            var directory = Directory.CreateDirectory(Path.Combine(root, symbol, "HistoricalBar"));
            using var output = File.CreateText(Path.Combine(directory.FullName, "alpha.jsonl"));
            for (int i = 0; i < dates.Length; i++)
            {
                if (sparse && j == size - 1 && i == 50)
                    continue;
                if (example && i > 0)
                    close = Math.Round(close * (i % 4 == 0 ? 0.97m : 1.01m), 12);
                decimal p = example ? close : 100m + (i * (j + 1) % 37) / 10m;
                var bar = new HistoricalBar(symbol, dates[i], p, p, p, p, 1000, "alpha", i + 1,
                    PriceBasis: HistoricalPriceBasis.FullyAdjusted);
                output.WriteLine(JsonSerializer.Serialize(
                    MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "alpha", bar.SequenceNumber),
                    MarketDataJsonContext.HighPerformanceOptions));
            }
        }
        return positions;
    }
}
#endif
