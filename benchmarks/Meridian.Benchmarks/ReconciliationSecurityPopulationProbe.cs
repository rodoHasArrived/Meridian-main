#if !PIPELINE_BUDGET_ONLY
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;

namespace Meridian.Benchmarks;

/// <summary>Bounded diagnostic samples of the real reconciliation security preparation stage.</summary>
internal static class ReconciliationSecurityPopulationProbe
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var options = Parse(args);
#if DEBUG
            throw new InvalidOperationException("The reconciliation security probe requires a Release build.");
#else
            // Reserve the evidence path before doing any work. A failed run leaves its reserved
            // file behind; use a new path for the next attempt instead of replacing its evidence.
            Directory.CreateDirectory(Path.GetDirectoryName(options.Output)!);
            await using var output = new FileStream(options.Output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var workload = new ReconciliationSecurityPopulationWorkload(options.Positions, options.Shape, options.AccountingRows);
            var fixtureProof = await workload.ValidateAsync();
            var edgeProof = await new ReconciliationSecurityPopulationWorkload(1, "edge").ValidateAsync();
            var samples = new List<Sample>(options.VerifyOnly ? 0 : options.Samples);
            using var process = Process.GetCurrentProcess();
            if (!options.VerifyOnly)
            {
                for (var i = 0; i < options.Warmups; i++)
                {
                    workload.ResetCounters();
                    var warm = await workload.RunAsync();
                    workload.AssertPopulation(warm);
                }

                for (var i = 0; i < options.Samples; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    workload.ResetCounters();
                    var gen0 = GC.CollectionCount(0);
                    var gen1 = GC.CollectionCount(1);
                    var gen2 = GC.CollectionCount(2);
                    var allocated = GC.GetTotalAllocatedBytes(precise: true);
                    var cpu = process.TotalProcessorTime;
                    var started = Stopwatch.GetTimestamp();
                    var result = await workload.RunAsync();
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                    var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                    var sample = new Sample(i, elapsed, bytes, cpuMs,
                        GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2,
                        workload.SecurityCalls, workload.SymbolCalls, result.Coverage.Count, result.Classifications.Count);
                    workload.AssertPopulation(result);
                    samples.Add(sample);
                    Console.Error.WriteLine(JsonSerializer.Serialize(sample));
                }
            }
            var finalProof = await workload.ValidateAsync();
            if (fixtureProof.OutputSha256 != finalProof.OutputSha256 || fixtureProof.CallSequenceSha256 != finalProof.CallSequenceSha256)
                throw new InvalidOperationException("Complete output or ordered validation-call evidence changed during measurement.");

            process.Refresh();
            var serviceAssembly = typeof(ReconciliationRunService).Assembly;
            var payload = new
            {
                schema = "meridian.reconciliation-security-preparation.v1",
                capturedAtUtc = DateTimeOffset.UtcNow,
                options.Label,
                options.Revision,
                options.SourceSha256,
                sourceCompilationMode = serviceAssembly == typeof(StrategyRunStore).Assembly ? "production-assembly" : "linked-production-source",
                boundary = "ReconciliationRunService.BuildSecurityCoverageIssuesAsync then BuildSecurityClassifications",
                limitations = "Synthetic preparation stage only. Source reads, ledger calculations, persistence, PostgreSQL, API transport and UI are excluded. Every security validation call executes a deterministic no-I/O gate; no validation calls are removed. Process peaks include setup and proof serialization. Sample p95 is descriptive, not a production SLA.",
                shape = workload.Shape,
                population = workload.Population,
                options.Warmups,
                sampleCount = samples.Count,
                cacheState = "Warm managed/JIT; temporary selection structures rebuilt each invocation; full GC outside each sample.",
                runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                cpuDescription = ReadCpuDescription(),
                processorCount = Environment.ProcessorCount,
                affinityMask = OperatingSystem.IsLinux() || OperatingSystem.IsWindows() ? process.ProcessorAffinity.ToInt64() : (long?)null,
                tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "runtime-default",
                serverGc = GCSettings.IsServerGC,
                gcLatencyMode = GCSettings.LatencyMode.ToString(),
                gcAvailableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                workingSetBytes = process.WorkingSet64,
                peakWorkingSetBytes = process.PeakWorkingSet64,
                assemblies = new[] { Assembly.GetExecutingAssembly(), serviceAssembly, typeof(StrategyRunStore).Assembly, typeof(StrategyRunDetail).Assembly }
                    .Distinct().Select(DescribeAssembly).ToArray(),
                fixtureProof,
                edgeProof,
                finalProof,
                samples
            };
            await JsonSerializer.SerializeAsync(output, payload, JsonOptions);
            await output.FlushAsync();
            Console.WriteLine(options.Output);
            return 0;
#endif
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static object DescribeAssembly(Assembly assembly)
    {
        using var stream = File.OpenRead(assembly.Location);
        return new
        {
            assembly.FullName,
            assembly.Location,
            mvid = assembly.ManifestModule.ModuleVersionId,
            sha256 = Sha256Digest.Compute(stream),
            informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        };
    }

    private static string? ReadCpuDescription()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(static line => line.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim();
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
    }

    private static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var verifyOnly = false;
        var known = new HashSet<string>(["--positions", "--accounting-rows", "--shape", "--samples", "--warmups", "--output", "--label", "--revision", "--source-sha256"], StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--reconciliation-security")
                continue;
            if (args[i] == "--verify-only")
            {
                if (verifyOnly)
                    throw new ArgumentException("Duplicate --verify-only option.");
                verifyOnly = true;
                continue;
            }
            if (!known.Contains(args[i]) || i + 1 >= args.Length || !values.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException("Unknown, missing, or duplicate probe option: " + args[i]);
            i++;
        }
        if (!values.TryGetValue("--output", out var output) || string.IsNullOrWhiteSpace(output) || output.Length > 4096)
            throw new ArgumentException("Specify a fresh --output JSON path; existing evidence is never overwritten.");
        var sourceSha = values.GetValueOrDefault("--source-sha256");
        if (sourceSha is not null && !Sha256Digest.IsCanonical(sourceSha))
            throw new ArgumentException("--source-sha256 must be a canonical SHA-256 digest.");
        var label = values.GetValueOrDefault("--label", "unlabelled");
        var revision = values.GetValueOrDefault("--revision", "unrecorded");
        if (label.Length > 120 || revision.Length > 120 || label.Any(char.IsControl) || revision.Any(char.IsControl))
            throw new ArgumentException("Labels and revisions must be at most 120 non-control characters.");
        var positions = Bounded("--positions", 1000, 1, 10_000);
        var shape = values.GetValueOrDefault("--shape", "matched");
        var accountingRows = Bounded("--accounting-rows", shape == "matched" ? positions : 10_000, 1, 10_000);
        if (shape == "matched" && accountingRows != positions)
            throw new ArgumentException("Matched fixtures require equal --positions and --accounting-rows.");
        return new(positions, accountingRows,
            shape, Bounded("--samples", 31, 1, 64), Bounded("--warmups", 3, 0, 10),
            Path.GetFullPath(output), label, revision, sourceSha, verifyOnly);

        int Bounded(string key, int fallback, int minimum, int maximum)
        {
            if (!values.TryGetValue(key, out var value))
                return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < minimum || parsed > maximum)
                throw new ArgumentException($"{key} must be between {minimum} and {maximum}.");
            return parsed;
        }
    }

    private sealed record Options(int Positions, int AccountingRows, string Shape, int Samples, int Warmups,
        string Output, string Label, string Revision, string? SourceSha256, bool VerifyOnly);

    private sealed record Sample(int SampleIndex, double ElapsedMs, long AllocatedBytes, double ProcessCpuMs,
        int Gen0Collections, int Gen1Collections, int Gen2Collections, int SecurityValidations, int SymbolValidations,
        int CoverageIssues, int Classifications);
}
#endif
