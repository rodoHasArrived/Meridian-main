using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meridian.Benchmarks;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Storage.Services;

return await MemoryProbe.RunAsync(args);

internal static class MemoryProbe
{
    public static async Task<int> RunAsync(string[] args)
    {
        var rows = Integer(args, "--rows", 2_000_000, 1, 2_000_000);
        var samples = Integer(args, "--samples", 4, 1, 100);
        var warmups = Integer(args, "--warmups", 2, 0, 20);
        var output = Value(args, "--output");
        if (output is not null && File.Exists(output))
            throw new IOException($"Refusing to overwrite diagnostic evidence: {output}");
        using var workload = await DataQualityWorkload.CreateAsync(rows, false, Value(args, "--root"));
        if (output is not null)
        {
            output = Path.GetFullPath(output);
            if (DataQualityWorkload.IsWithinRoot(workload.Root, output))
                throw new ArgumentException("--output must be outside the temporary fixture root.");
        }

        using var process = Process.GetCurrentProcess();
        var warmupMeasurements = new List<Measurement>();
        var measurements = new List<Measurement>();
        for (var index = 0; index < warmups + samples; index++)
        {
            // The helper returns only scalar measurements, never the service or score.
            var measurement = await MeasureAsync(workload, process, index < warmups ? index : index - warmups);
            measurement = measurement with { AfterVerificationAndCleanup = Capture(process) };
            (index < warmups ? warmupMeasurements : measurements).Add(measurement);
        }
        await workload.VerifySourceUnchangedAsync();
        workload.Dispose();
        var afterWorkloadCleanup = Capture(process);
        // Diagnostic only, after every measured operation and all synthetic file cleanup.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        var afterForcedFullGc = Capture(process);

        var json = JsonSerializer.Serialize(new
        {
            fixtureVersion = "quality-scoring-memory-v1",
            recordedAtUtc = DateTimeOffset.UtcNow,
            label = Value(args, "--label"),
            rows,
            pattern = "clean",
            samples,
            warmups,
            workload.SourceBytes,
            workload.InputHashSha256,
            workload.SourceModifiedAtUtc,
            workload.ExpectedDimensions,
            workload.ExpectedOverallScore,
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount,
            serverGc = System.Runtime.GCSettings.IsServerGC,
            build = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
                .ToDictionary(attribute => attribute.Key, attribute => attribute.Value),
            productionAssembly = Identify(typeof(DataQualityService).Assembly),
            contractsAssembly = Identify(typeof(VerifiedOperationOutcome).Assembly),
            probeAssembly = Identify(Assembly.GetExecutingAssembly()),
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "runtime-default",
            gcHeapHardLimit = Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit") ?? "runtime-default",
            fixtureRoot = workload.Root,
            scope = "Separate memory diagnostic; same full ScoreAsync and oracle as the performance probe. Fresh history per operation; filesystem warm. No forced collection during operations.",
            interpretation = "Snapshots add instrumentation. Sampled peaks include the 10 ms sampler; heap/committed/fragmented values describe the last collection, not an instantaneous live set. Final forced collections are outside the workload and cannot erase a transient RSS cost.",
            verification = "Exact dimensions, weights, issues, score, terminal outcome, snapshot hash/length, unchanged source and one reopened durable evaluation verified for every operation.",
            warmupMeasurements,
            measurements,
            afterWorkloadCleanup,
            afterForcedFullGc
        }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (output is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(stream);
            await writer.WriteLineAsync(json);
        }
        Console.WriteLine(json);
        return 0;
    }

    private static async Task<Measurement> MeasureAsync(DataQualityWorkload workload, Process process, int iteration)
    {
        using var operation = workload.PrepareOperation();
        var before = Capture(process);
        ResourceProbe.Metrics sampled;
        MemorySnapshot after;
        double elapsedMs, cpuMs;
        Meridian.Storage.Services.DataQualityScore result;
        using (var resources = new ResourceProbe())
        {
            var cpuStart = process.TotalProcessorTime;
            var started = Stopwatch.GetTimestamp();
            result = await operation.Service.ScoreAsync(workload.SourcePath);
            elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            cpuMs = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
            after = Capture(process);
            sampled = resources.Finish();
        }
        var retainedBytes = await workload.VerifyAsync(operation, result);
        return new Measurement(iteration, elapsedMs, cpuMs, retainedBytes,
            result.OverallScore, result.Outcome!.State.ToString(), before, after, sampled);
    }

    private static MemorySnapshot Capture(Process process)
    {
        var managed = GC.GetTotalMemory(false);
        var info = GC.GetGCMemoryInfo();
        process.Refresh();
        return new MemorySnapshot(process.WorkingSet64, managed, info.HeapSizeBytes,
            info.TotalCommittedBytes, info.FragmentedBytes,
            [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)]);
    }

    private static object Identify(Assembly assembly)
    {
        using var stream = File.OpenRead(assembly.Location);
        return new
        {
            name = assembly.GetName().Name,
            version = assembly.GetName().Version?.ToString(),
            informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            moduleVersionId = assembly.ManifestModule.ModuleVersionId,
            fileBytes = stream.Length,
            sha256 = Sha256Digest.Compute(stream)
        };
    }

    private static int Integer(string[] args, string name, int fallback, int minimum, int maximum)
    {
        var raw = Value(args, name);
        var value = raw is null ? fallback : int.Parse(raw, CultureInfo.InvariantCulture);
        if (value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(name, $"Expected {minimum} through {maximum}.");
        return value;
    }

    private static string? Value(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index < 0)
            return null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{name} requires a value.");
        return args[index + 1];
    }

    private sealed record MemorySnapshot(long WorkingSetBytes, long ManagedBytes, long HeapSizeBytes,
        long TotalCommittedBytes, long FragmentedBytes, int[] Collections);
    private sealed record Measurement(int Iteration, double ElapsedMs, double CpuMs, long RetainedBytes,
        double OverallScore, string TerminalState, MemorySnapshot BeforeScore, MemorySnapshot AfterScore,
        ResourceProbe.Metrics Sampled, MemorySnapshot? AfterVerificationAndCleanup = null);
}
