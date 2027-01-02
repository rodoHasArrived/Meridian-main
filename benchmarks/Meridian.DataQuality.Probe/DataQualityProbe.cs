using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Storage.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Measures the real public quality evaluation, including retained input copy/hash and durable
/// history append. Results are raw observations, not production hardware or tail-latency claims.
/// </summary>
internal static class DataQualityProbe
{
    public static async Task<int> RunAsync(string[] args)
    {
        var rows = Integer(args, "--rows", 500_000, 1, 2_000_000);
        var samples = Integer(args, "--samples", 7, 1, 100);
        var warmups = Integer(args, "--warmups", 2, 0, 20);
        var pattern = Value(args, "--pattern") ?? "mixed";
        if (pattern is not ("clean" or "mixed"))
            throw new ArgumentException("--pattern must be clean or mixed.");
        var output = Value(args, "--output");
        if (output is not null && File.Exists(output))
            throw new IOException($"Refusing to overwrite measurement evidence: {output}");
        using var workload = await DataQualityWorkload.CreateAsync(rows, pattern == "mixed", Value(args, "--root"));
        if (output is not null)
        {
            output = Path.GetFullPath(output);
            if (DataQualityWorkload.IsWithinRoot(workload.Root, output))
                throw new ArgumentException("--output must be outside the temporary fixture root.");
        }

        var warmupMeasurements = new List<Measurement>();
        var measurements = new List<Measurement>();
        for (var index = 0; index < warmups + samples; index++)
        {
            using var operation = workload.PrepareOperation();
            using var process = Process.GetCurrentProcess();
            using var resources = new ResourceProbe();
            var cpuStart = process.TotalProcessorTime;
            var started = Stopwatch.GetTimestamp();
            var result = await operation.Service.ScoreAsync(workload.SourcePath);
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var cpuMs = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
            var memory = resources.Finish();

            // Verification and deletion of this operation's snapshot/history are not timed.
            var retainedBytes = await workload.VerifyAsync(operation, result);
            var measurement = new Measurement(
                index < warmups ? index : index - warmups,
                index == 0 ? "process-first-use-filesystem-warm" : "warm-process-new-store",
                elapsedMs, cpuMs, memory.AllocatedBytes, memory.Collections, memory.PauseMs,
                memory.PeakManagedBytes, memory.PeakWorkingSetBytes, retainedBytes,
                result.OverallScore, result.Outcome!.State.ToString());
            (index < warmups ? warmupMeasurements : measurements).Add(measurement);
        }

        await workload.VerifySourceUnchangedAsync();
        var json = JsonSerializer.Serialize(new
        {
            fixtureVersion = "quality-scoring-v1",
            recordedAtUtc = DateTimeOffset.UtcNow,
            label = Value(args, "--label"),
            rows,
            pattern,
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
            productionAssembly = IdentifyAssembly(typeof(DataQualityService).Assembly),
            contractsAssembly = IdentifyAssembly(typeof(VerifiedOperationOutcome).Assembly),
            probeAssembly = IdentifyAssembly(typeof(DataQualityProbe).Assembly),
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "runtime-default",
            gcHeapHardLimit = Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit") ?? "runtime-default",
            fixtureRoot = workload.Root,
            cacheState = "Source generated and hashed before timing; filesystem warm; a fresh history store per operation.",
            measurementScope = "Public ScoreAsync includes snapshot copy, hash, quality analysis and durable history append. Service construction, independent verification/reopen and cleanup excluded.",
            resourceScope = "Process allocation/CPU include the existing 10 ms ResourceProbe sampler; sampled peaks are not exact maxima. No forced GC between observations.",
            verification = "Exact dimensions, weights, issue strings, overall score, terminal outcome, snapshot hash/length, source identity and one reopened durable evaluation matched.",
            warmupMeasurements,
            measurements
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

    private static object IdentifyAssembly(Assembly assembly)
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

    private sealed record Measurement(int Iteration, string CacheState, double ElapsedMs, double CpuMs,
        long AllocatedBytes, int[] Collections, double PauseMs, long PeakManagedBytes,
        long PeakWorkingSetBytes, long RetainedBytes, double OverallScore, string TerminalState);
}
