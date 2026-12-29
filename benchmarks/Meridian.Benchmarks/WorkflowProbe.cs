using System.Buffers;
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
        var intervalIndex = Array.IndexOf(args, "--arrival-interval-ms");
        var arrivalsIndex = Array.IndexOf(args, "--arrivals");
        if ((intervalIndex >= 0) != (arrivalsIndex >= 0))
            throw new ArgumentException("Specify both --arrival-interval-ms and --arrivals.");
        var arrivalIntervalMs = intervalIndex >= 0 ? int.Parse(args[intervalIndex + 1]) : 0;
        var offeredCount = arrivalsIndex >= 0 ? int.Parse(args[arrivalsIndex + 1]) : 0;
        var scheduled = intervalIndex >= 0;
        if (scheduled && (!mixed || args.Contains("--cancel-listing") ||
            arrivalIntervalMs is < 1 or > 60000 || offeredCount is < 5 or > 10000))
            throw new ArgumentException("Scheduled arrivals require mixed mode, 1–60000 ms interval, 5–10000 arrivals, and no cancellation probe.");
        var root = Directory.CreateTempSubdirectory("meridian-workflow-").FullName;
        var initialized = false;
        try
        {
            var store = new MarginStressRunStore(root);
            await SeedAsync(store, count);
            var service = new MarginStressScenarioService(null!, store);
            if (!mixed && args.Contains("--profile-reads"))
                return await ProfileReadsAsync(root, count);
            if (!mixed)
                return args.Contains("--reopen")
                    ? await ReopenAsync(store, root, count)
                    : await CompareAsync(service, store, root, count, args.Contains("--live-set"));

            var studyCount = Array.IndexOf(args, "--studies") is >= 0 and var j ? int.Parse(args[j + 1]) : 2;
            if (studyCount is not (0 or 1 or 2 or 4))
                throw new ArgumentOutOfRangeException(nameof(args));
            var ingest = !args.Contains("--no-ingestion");
            // A new store per response reads every file again, as each host's first listing does.
            var unread = args.Contains("--unread-listing");
            var participants = studyCount + (ingest ? 1 : 0);
            if (studyCount > 0)
            {
                study.Setup();
                initialized = true;
            }
            var valuation = new FinancialModelBenchmarks();
            valuation.Verify();
            var expectedCurve = valuation.Curve().PresentValue;
            var interactions = new WorkflowInteractions();
            using var process = Process.GetCurrentProcess();
            using var resources = new ResourceProbe();
            var cpuStart = process.TotalProcessorTime;
            var start = Stopwatch.GetTimestamp();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = 0;
            long loadStart = 0;
            long boundary = long.MaxValue;
            var boundaryLock = new Lock();
            void Finish()
            {
                // Publish the timestamp before a reader can classify a response against it.
                lock (boundaryLock)
                {
                    if (boundary == long.MaxValue)
                        Volatile.Write(ref boundary, Stopwatch.GetTimestamp());
                }
            }

            Task JoinAsync()
            {
                // Include the reader so ingestion alone cannot run inline before the first read.
                if (Interlocked.Increment(ref active) == participants + 1)
                {
                    // Set the common origin before releasing any participant. A delayed
                    // reader must count that delay from the intended first arrival.
                    loadStart = Stopwatch.GetTimestamp();
                    ready.TrySetResult();
                }
                return ready.Task;
            }

            var pipeline = ingest ? DurablePipelineProbe.MeasureAsync(Path.Combine(root, "stream"), 100_000, 50, 0,
                JoinAsync, Finish) : null;
            var studies = Enumerable.Range(0, studyCount).Select(_ => Task.Run(async () =>
            {
                await JoinAsync();
                var startStudy = Stopwatch.GetTimestamp();
                await study.SweepOf12();
                Finish();
                return Stopwatch.GetElapsedTime(startStudy).TotalMilliseconds;
            })).ToArray();
            var joined = JoinAsync();
            if (pipeline != null && await Task.WhenAny(joined, pipeline) == pipeline && !joined.IsCompleted)
            {
                ready.TrySetCanceled();
                await pipeline;
            }
            await joined;
            if (args.Contains("--signal"))
                Console.WriteLine("workflow-started");
            double overlapMs = 0;
            double? cancellationMs = null;
            bool? cancellationObserved = null;
            bool? completedBeforeCancel = null;
            var workers = Task.WhenAll(studies);
            try
            {
                while (scheduled ? interactions.Offered.Count < offeredCount :
                    Volatile.Read(ref boundary) == long.MaxValue && pipeline?.IsCompleted != true &&
                    studies.All(static t => !t.IsCompleted) && (participants != 0 || interactions.Receipts.Count < 30))
                {
                    var sequence = interactions.Offered.Count;
                    var due = scheduled ? WorkflowInteractions.Due(loadStart, sequence, arrivalIntervalMs) : 0;
                    if (scheduled)
                    {
                        // A single reader drains the fixed schedule in order. When a response overruns
                        // an arrival the next request is already queued; no arrivals are dropped.
                        while (Stopwatch.GetTimestamp() < due)
                        {
                            var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, remaining.TotalMilliseconds)));
                        }
                    }
                    var since = Stopwatch.GetTimestamp();
                    if (unread)
                        service = new MarginStressScenarioService(null!, new MarginStressRunStore(root));
                    var rows = await service.ListAsync(Visible);
                    var listed = Stopwatch.GetTimestamp();
                    var nav = valuation.Nav32();
                    var valued = Stopwatch.GetTimestamp();
                    var curve = valuation.Curve();
                    var discounted = Stopwatch.GetTimestamp();
                    _ = JsonSerializer.SerializeToUtf8Bytes(rows);
                    var end = Stopwatch.GetTimestamp();
                    if (rows.Count != Math.Min(500, count - count / 4))
                        throw new InvalidDataException("Incorrect visible run count.");
                    if (nav.NetAssetValue != 39_290m || curve.PresentValue != expectedCurve)
                        throw new InvalidDataException("Financial values changed under load.");
                    long cutoff;
                    lock (boundaryLock)
                        cutoff = boundary;
                    if (scheduled)
                        interactions.RecordOffered(loadStart, sequence, due, since, end, cutoff);
                    interactions.Record(loadStart, since, listed, valued, discounted, end, cutoff);
                    if (end <= cutoff)
                        overlapMs = Stopwatch.GetElapsedTime(loadStart, end).TotalMilliseconds;

                    if (args.Contains("--cancel-listing") && cancellationMs == null && cutoff == long.MaxValue)
                    {
                        using var cancel = new CancellationTokenSource();
                        var pending = service.ListAsync(Visible, cancel.Token);
                        completedBeforeCancel = pending.IsCompleted;
                        var requested = Stopwatch.GetTimestamp();
                        cancel.Cancel();
                        try
                        {
                            await pending;
                            cancellationObserved = false;
                        }
                        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                        {
                            cancellationObserved = true;
                        }
                        cancellationMs = Stopwatch.GetElapsedTime(requested).TotalMilliseconds;
                    }
                }
            }
            finally
            {
                await Task.WhenAll(workers, (Task?)pipeline ?? Task.CompletedTask);
            }
            var cpuMs = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
            var memory = resources.Finish();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var ingestion = pipeline == null ? null : await pipeline;
            var studyMs = await workers;
            var failures = new List<string>();
            var (complete, started) = interactions.Summarize(failures);
            var offered = scheduled ? interactions.SummarizeOffered(offeredCount, failures) : (WorkflowInteractions.Distribution?)null;
            if (ingestion != null && (ingestion.EventsPerSecond < 2000 || ingestion.FlushesPerEvent > 0.02))
                failures.Add("durable throughput or flush rate");
            if (studyMs.Any(ms => ms > 60000))
                failures.Add("study latency");
            ThreadPool.GetMinThreads(out var minThreads, out _);
            ThreadPool.GetMaxThreads(out var maxThreads, out _);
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
                studyCount,
                ingest,
                unread,
                cpuMs,
                minThreads,
                maxThreads,
                completedBeforeCancel,
                cancellationObserved,
                cancellationMs,
                scheduled,
                arrivalIntervalMs = scheduled ? arrivalIntervalMs : (int?)null,
                expectedArrivals = scheduled ? offeredCount : (int?)null,
                offeredSamples = offered?.Count,
                offeredFirstMs = offered?.FirstMs,
                offeredP95Ms = offered?.P95Ms,
                offeredMaxMs = offered?.MaxMs,
                offeredInteractions = interactions.Offered,
                verifiedResponses = scheduled ? interactions.Offered.Count : started.Count,
                curvePresentValue = expectedCurve,
                firstMs = complete.FirstMs,
                p95Ms = complete.P95Ms,
                overlapMs,
                samples = complete.Count,
                startedSamples = started.Count,
                crossBoundarySamples = started.Count - complete.Count,
                startedFirstMs = started.FirstMs,
                startedP95Ms = started.P95Ms,
                startedMaxMs = started.MaxMs,
                interactions = interactions.Receipts,
                Events = ingestion?.Events,
                EventsPerSecond = ingestion?.EventsPerSecond,
                FlushesPerEvent = ingestion?.FlushesPerEvent,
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

    private static async Task<int> CompareAsync(MarginStressScenarioService service, MarginStressRunStore store, string root, int count, bool liveSet)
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
                // Both paths read every file. A store that has listed them before would answer from its kept rows.
                service = new MarginStressScenarioService(null!, new MarginStressRunStore(root));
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

    /// <summary>One host opening the history again and again, then keeping one more run and opening it once more.</summary>
    private static async Task<int> ReopenAsync(MarginStressRunStore store, string root, int count)
    {
        var service = new MarginStressScenarioService(null!, store);
        async Task<(double Ms, long Bytes, IReadOnlyList<MarginStressRunSummaryDto> Rows)> OpenAsync(MarginStressScenarioService from)
        {
            var bytes = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            var rows = await from.ListAsync(Visible);
            return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetTotalAllocatedBytes(true) - bytes, rows);
        }

        // Compile the read path on another instance, so the first open below measures reading, not JIT.
        for (var i = 0; i < 3; i++)
            await OpenAsync(new MarginStressScenarioService(null!, new MarginStressRunStore(root)));
        var first = await OpenAsync(service);
        // Four more hosts, held alive, so one left over from the warm-up cannot hide the cost of a single one.
        var hosts = new List<MarginStressScenarioService>();
        var heap = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < 4; i++)
        {
            hosts.Add(new MarginStressScenarioService(null!, new MarginStressRunStore(root)));
            _ = (await OpenAsync(hosts[i])).Ms;
        }

        var keptBytes = (GC.GetTotalMemory(forceFullCollection: true) - heap) / hosts.Count;
        GC.KeepAlive(hosts);
        var again = new List<(double Ms, long Bytes, IReadOnlyList<MarginStressRunSummaryDto> Rows)>();
        for (var i = 0; i < 30; i++)
            again.Add(await OpenAsync(service));
        var added = (await store.GetAsync(1.ToString("x32")))!;
        await store.SaveAsync(added with { Run = added.Run with { RunId = (count + 1).ToString("x32"), ExecutedAtUtc = DateTimeOffset.UnixEpoch.AddDays(30) } });
        var afterSave = await OpenAsync(service);
        var fresh = await OpenAsync(new MarginStressScenarioService(null!, new MarginStressRunStore(root)));
        if (JsonSerializer.Serialize(afterSave.Rows) != JsonSerializer.Serialize(fresh.Rows) || afterSave.Rows[0].RunId != (count + 1).ToString("x32") ||
            again.Any(open => JsonSerializer.Serialize(open.Rows) != JsonSerializer.Serialize(first.Rows)))
            throw new InvalidDataException("A repeated listing differs from a first one.");
        var times = again.Select(static open => open.Ms).Order().ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            count,
            firstMs = first.Ms,
            firstBytes = first.Bytes,
            keptBytes,
            medianMs = times[times.Length / 2],
            p95Ms = times[(int)Math.Ceiling(times.Length * 0.95) - 1],
            medianBytes = again.Select(static open => open.Bytes).Order().ElementAt(again.Count / 2),
            afterSaveMs = afterSave.Ms
        }));
        return 0;
    }

    // Read exactly the same retained synthetic files in each mode. This separates array
    // buffering/read time from parsing where possible; streaming parsing and reads interleave.
    // Seed writes warm the OS cache, so this is a cold *store*, not a cold physical disk.
    private static async Task<int> ProfileReadsAsync(string root, int count)
    {
        var files = Directory.GetFiles(Path.Combine(root, "risk", "margin-stress-runs"), "*.json")
            .Order(StringComparer.Ordinal).ToArray();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        var modes = new[] { "sync-handle-async-json", "async-handle-async-json", "sync-json",
            "buffered-sync-read", "buffered-async-read", "pooled-async-read" };

        async Task<MarginStressRunRecord?> ReadAsync(string path, string mode, Action<double, double> record)
        {
            var start = Stopwatch.GetTimestamp();
            if (mode == "pooled-async-read")
            {
                await using var pooledStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                // This is a synthetic diagnostic, not a new production record limit.
                if (pooledStream.Length > 4 * 1024 * 1024)
                    throw new InvalidDataException("Synthetic retained fixture exceeded the pooled diagnostic bound.");
                var length = checked((int)pooledStream.Length);
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    await pooledStream.ReadExactlyAsync(buffer.AsMemory(0, length));
                    var readMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    start = Stopwatch.GetTimestamp();
                    var value = JsonSerializer.Deserialize<MarginStressRunRecord>(buffer.AsSpan(0, length), options);
                    record(readMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    return value;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }
            }
            if (mode.StartsWith("buffered-", StringComparison.Ordinal))
            {
                var bytes = mode == "buffered-sync-read" ? File.ReadAllBytes(path) : await File.ReadAllBytesAsync(path);
                var readMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                start = Stopwatch.GetTimestamp();
                var value = JsonSerializer.Deserialize<MarginStressRunRecord>(bytes, options);
                record(readMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                return value;
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, mode == "async-handle-async-json" ? FileOptions.Asynchronous : FileOptions.None);
            return mode == "sync-json"
                ? JsonSerializer.Deserialize<MarginStressRunRecord>(stream, options)
                : await JsonSerializer.DeserializeAsync<MarginStressRunRecord>(stream, options);
        }

        foreach (var mode in modes)
            _ = await ReadAsync(files[0], mode, (_, _) => { });
        for (var pass = 0; pass < 3; pass++)
            foreach (var mode in modes.Skip(pass).Concat(modes.Take(pass)))
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                double readMs = 0, parseMs = 0;
                using var resources = new ResourceProbe();
                var start = Stopwatch.GetTimestamp();
                foreach (var path in files)
                {
                    var record = await ReadAsync(path, mode, (read, parse) => { readMs += read; parseMs += parse; });
                    // Verify the deterministic full-record fixture's identity, owned population and economic values.
                    if (record is null || record.Run.RunId != Path.GetFileNameWithoutExtension(path)
                        || record.Owners.Count != (Convert.ToInt32(record.Run.RunId, 16) % 4 == 0 ? 2 : 1)
                        || record.Run.Baselines.Single().Positions?.Count != 128
                        || record.Run.Baselines.Single().Positions.Sum(p => p.MarketValue) != 825600m)
                        throw new InvalidDataException("Retained profile differs from the synthetic fixture.");
                }
                var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var memory = resources.Finish();
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    count,
                    pass,
                    mode,
                    elapsedMs,
                    readMs = (mode.StartsWith("buffered-", StringComparison.Ordinal) || mode == "pooled-async-read") ? readMs : (double?)null,
                    parseMs = (mode.StartsWith("buffered-", StringComparison.Ordinal) || mode == "pooled-async-read") ? parseMs : (double?)null,
                    memory
                }));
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
