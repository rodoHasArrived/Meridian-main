using System.Diagnostics;
using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Risk.Scenarios;

namespace Meridian.Benchmarks;

internal static class WorkflowProbe
{
    private static bool Visible(MarginStressRunOwner owner) => owner.FundAccountId == "local";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Contains("--chart"))
            return await ChartAsync();
        var study = new BacktestStudyBenchmarks { FilePerSession = true, HostedPreflight = true };
        var mixed = !args.Contains("--listing-only");
        var count = Array.IndexOf(args, "--records") is >= 0 and var i ? int.Parse(args[i + 1]) : 100;
        if (count is < 1 or > 5000)
            throw new ArgumentOutOfRangeException(nameof(args));
        var root = Directory.CreateTempSubdirectory("meridian-workflow-").FullName;
        var initialized = false;
        try
        {
            var store = new MarginStressRunStore(root);
            await SeedAsync(store, count);
            var service = new MarginStressScenarioService(null!, store);
            if (!mixed)
                return await CompareAsync(service, store, count, args.Contains("--live-set"));

            study.Setup();
            initialized = true;
            var valuation = new FinancialModelBenchmarks();
            valuation.Verify();
            using var resources = new ResourceProbe();
            var start = Stopwatch.GetTimestamp();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = 0;
            var finished = 0;
            Task JoinAsync()
            {
                if (Interlocked.Increment(ref active) == 3)
                    ready.TrySetResult();
                return ready.Task;
            }

            var pipeline = DurablePipelineProbe.MeasureAsync(Path.Combine(root, "stream"), 100_000, 50, 0,
                JoinAsync, () => Interlocked.Increment(ref finished));
            var studies = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                await JoinAsync();
                var startStudy = Stopwatch.GetTimestamp();
                await study.SweepOf12();
                Interlocked.Increment(ref finished);
                return Stopwatch.GetElapsedTime(startStudy).TotalMilliseconds;
            })).ToArray();
            // Propagate initialization failure instead of waiting indefinitely for a participant.
            if (await Task.WhenAny(ready.Task, pipeline) == pipeline)
                await pipeline;
            var loadStart = Stopwatch.GetTimestamp();
            if (args.Contains("--signal"))
                Console.WriteLine("workflow-started");
            var samples = new List<double>();
            double overlapMs = 0;
            while (Volatile.Read(ref finished) == 0 && !pipeline.IsCompleted && studies.All(static t => !t.IsCompleted))
            {
                var since = Stopwatch.GetTimestamp();
                var rows = await service.ListAsync(Visible);
                if (rows.Count != Math.Min(500, count - count / 4))
                    throw new InvalidDataException("Incorrect visible run count.");
                valuation.Nav32();
                valuation.Curve();
                _ = JsonSerializer.SerializeToUtf8Bytes(rows);
                if (Volatile.Read(ref finished) == 0)
                {
                    samples.Add(Stopwatch.GetElapsedTime(since).TotalMilliseconds);
                    overlapMs = Stopwatch.GetElapsedTime(loadStart).TotalMilliseconds;
                }
            }

            await Task.WhenAll(studies.Cast<Task>().Append(pipeline));
            var memory = resources.Finish();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var ingestion = await pipeline;
            var studyMs = await Task.WhenAll(studies);
            var firstMs = samples.FirstOrDefault();
            samples.Sort();
            var p95Ms = samples.Count == 0 ? 0 : samples[(int)Math.Ceiling(samples.Count * 0.95) - 1];
            var failures = new List<string>();
            if (samples.Count < 5)
                failures.Add("fewer than five complete interactions under simultaneous load");
            if (ingestion.EventsPerSecond < 2000 || ingestion.FlushesPerEvent > 0.02)
                failures.Add("durable throughput or flush rate");
            if (studyMs.Max() > 60000)
                failures.Add("study latency");
            if (p95Ms > 1000 || firstMs > 3000)
                failures.Add("response latency");
            if (memory.PeakWorkingSetBytes > 4L << 30 || memory.PeakManagedBytes > 2L << 30)
                failures.Add("memory");
            if (memory.PauseMs > elapsed * 0.15)
                failures.Add("GC pause fraction");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                count,
                processors = Environment.ProcessorCount,
                serverGc = System.Runtime.GCSettings.IsServerGC,
                elapsed,
                studyMs,
                firstMs,
                p95Ms,
                overlapMs,
                samples = samples.Count,
                ingestion.Events,
                ingestion.EventsPerSecond,
                ingestion.FlushesPerEvent,
                memory,
                failures
            }));
            return failures.Count == 0 ? 0 : 1;
        }
        finally
        {
            if (initialized)
                study.Cleanup();
            Directory.Delete(root, true);
        }
    }

    private static async Task<int> ChartAsync()
    {
        var fixture = new HistoricalBarsBenchmarks { Shape = "20 gzip days x 100k" };
        await fixture.Setup();
        try
        {
            var start = Stopwatch.GetTimestamp();
            var original = await fixture.FirstRead();
            var scanMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            var built = await fixture.ProjectedRead();
            var buildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            var restored = await fixture.ProjectedRead();
            var restartMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (JsonSerializer.Serialize(original.Bars) != JsonSerializer.Serialize(restored.Bars) ||
                JsonSerializer.Serialize(original.Bars) != JsonSerializer.Serialize(built.Bars))
                throw new InvalidDataException("Chart values or provenance changed.");
            Console.WriteLine(JsonSerializer.Serialize(new { scanMs, buildMs, restartMs }));
            return restartMs < scanMs ? 0 : 1;
        }
        finally
        {
            fixture.Cleanup();
        }
    }

    private static async Task<int> CompareAsync(MarginStressScenarioService service, MarginStressRunStore store, int count, bool liveSet)
    {
        async Task<IReadOnlyList<MarginStressRunSummaryDto>> Baseline(Func<MarginStressRunOwner, bool> visible)
        {
            var (records, _) = await store.ListAsync();
            return records.Where(r => r.Owners.Count > 0 && r.Owners.All(visible)).Take(500).Select(r =>
            {
                var run = r.Run;
                return new MarginStressRunSummaryDto(run.RunId, run.ExecutedAtUtc, run.ExecutedBy, run.ModelVersion,
                    run.Note, run.Scenarios.Select(s => s.Scenario.Name).ToArray(), run.Baselines.Count,
                    run.Scenarios.Sum(s => s.Accounts.Count(a => a.ModeledBreach == true)), run.Proposals?.Count ?? 0, run.SourceRunId);
            }).ToArray();
        }

        await store.GetAsync(1.ToString("x32"));
        if (liveSet)
        {
            // The first owner callback occurs after sorting, while the entire listing is rooted.
            // Force collection only in this separate diagnostic, never during a timed trial.
            long live = 0;
            bool Observe(MarginStressRunOwner owner)
            {
                if (live == 0)
                    live = GC.GetTotalMemory(forceFullCollection: true);
                return Visible(owner);
            }

            var projected = await service.ListAsync(Observe);
            var projectedBytes = live;
            live = 0;
            var full = await Baseline(Observe);
            if (JsonSerializer.Serialize(full) != JsonSerializer.Serialize(projected))
                throw new InvalidDataException("Listing differs from full-record read.");
            Console.WriteLine(JsonSerializer.Serialize(new { count, projectedBytes, fullBytes = live }));
            return count >= 1000 && projectedBytes >= live / 2 ? 1 : 0;
        }

        string? expected = null;
        foreach (var readers in new[] { 1, 2 })
            foreach (var baseline in new[] { true, false })
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                using var probe = new ResourceProbe();
                var start = Stopwatch.GetTimestamp();
                var results = await Task.WhenAll(Enumerable.Range(0, readers)
                    .Select(_ => Task.Run(() => baseline ? Baseline(Visible) : service.ListAsync(Visible))));
                var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var memory = probe.Finish();
                foreach (var rows in results)
                {
                    var actual = JsonSerializer.Serialize(rows);
                    expected ??= actual;
                    if (actual != expected)
                        throw new InvalidDataException("Listing differs from full-record read.");
                }
                Console.WriteLine(JsonSerializer.Serialize(new { count, readers, baseline, ms, memory }));
            }
        return 0;
    }

    private static async Task SeedAsync(MarginStressRunStore store, int count)
    {
        var positions = Enumerable.Range(1, 128).Select(n =>
            new MarginStressBaselinePositionDto($"SYM{n}", n, 100m * n, "USD", "equity")).ToArray();
        var baseline = new MarginStressBaselineDto("bench", "one", "USD", Positions: positions);
        var scenario = new MarginStressScenarioResultDto(new("down", -20),
            [new("bench", "one", "USD", ModeledBreach: true, Positions: [], Warnings: [])], []);
        var owner = new MarginStressRunOwner("local", "bench", "one");
        for (var n = 1; n <= count; n++)
        {
            var run = new MarginStressRunDto(n.ToString("x32"), DateTimeOffset.UnixEpoch.AddSeconds(n),
                "analyst", "model", "1", true, null, [baseline], [scenario], [], [], "synthetic");
            await store.SaveAsync(new(run, n % 4 == 0 ? [owner, owner with { FundAccountId = "foreign" }] : [owner]));
        }
    }
}
