using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Pricing;

// Only the production FixedIncome.Discount consumer is timed. Use the same probe source and
// settings against separately preserved baseline and candidate build output directories.
internal static class Program
{
    private static readonly string[] CaseNames = ["monthly-60", "monthly-60-shock", "two-pillars"];
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static int Main(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine("--output <new.json> --label <revision> [--repetitions 7] [--warmups 2] [--case monthly-60|monthly-60-shock|two-pillars]");
            return 0;
        }

        try
        {
            var options = Parse(args);
            if (File.Exists(options.Output))
                throw new IOException($"Refusing to overwrite measurement evidence: {options.Output}");
            var sanity = VerifyHandCalculatedExample();
            using var process = Process.GetCurrentProcess();
            var measurements = new List<object>();
            foreach (var name in CaseNames.Where(name => options.Case is null || name == options.Case))
                measurements.Add(Measure(CreateCase(name), options, process));

            var report = new
            {
                Schema = "meridian.curve-valuation-probe.v1",
                options.Label,
                RecordedAtUtc = DateTimeOffset.UtcNow,
                EvidenceScope = "Deterministic synthetic synchronous valuation through production FixedIncome.Discount; not application or production capacity.",
                Environment = new
                {
                    Runtime = RuntimeInformation.FrameworkDescription,
                    RuntimeVersion = Environment.Version.ToString(),
                    OS = RuntimeInformation.OSDescription,
                    OSArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                    ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    Environment.ProcessorCount,
                    CpuModel = CpuModel(),
                    AvailableMemoryForGcBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                    ServerGc = GCSettings.IsServerGC,
                    GcLatencyMode = GCSettings.LatencyMode.ToString(),
                    BuildSdkVersion = Metadata("BuildSdkVersion"),
                    BuildConfiguration = Metadata("BuildConfiguration"),
                    ContractsModuleVersionId = typeof(SecurityCurveRules).Assembly.ManifestModule.ModuleVersionId,
                    PricingModuleVersionId = typeof(FixedIncome).Assembly.ManifestModule.ModuleVersionId,
                    TieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
                    TieredPgo = Environment.GetEnvironmentVariable("DOTNET_TieredPGO"),
                    GcHeapHardLimit = Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit")
                },
                Method = new
                {
                    options.Repetitions,
                    options.Warmups,
                    CacheState = "In-memory fixtures; one untimed repeatability reference followed by the specified warmups. No disk or database cache is exercised.",
                    CollectionPolicy = "Full blocking compacting collection before each measured sample; collection is outside the timing boundary.",
                    TimingBoundary = "One FixedIncome.Discount call per instrument, in instrument order, with ordered decimal total accumulation and writes to a preallocated output array.",
                    Excluded = "Fixture generation, correctness sanity checks, output digest, JSON serialization, process metric reads, forced GC, build and process startup.",
                    CpuMeaning = "Process CPU includes all process threads. CpuPercent uses one logical core = 100%; coarse OS CPU accounting can quantize short samples.",
                    AllocationMeaning = "Calling-thread allocation only; this consumer is synchronous. Includes managed allocations made by the valuation, not retained fixture memory.",
                    PeakMeaning = "PeakWorkingSetBytes is the OS lifetime process high-water mark, including startup, setup and prior cases. It is not a per-sample managed-live-memory peak. Use --case in a fresh process to isolate a workload.",
                    Percentiles = "Median, range and sample standard deviation only; no tail percentile is inferred from a small repetition count."
                },
                HandCalculatedValidation = sanity,
                Measurements = measurements
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.Output))!);
            using var output = new FileStream(options.Output, FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(output, report, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine($"Saved {measurements.Count} case(s) to {options.Output}");
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static object Measure(Workload workload, Options options, Process process)
    {
        var referenceTotal = Run(workload);
        var referenceDigest = OutputDigest(workload.Outputs);
        for (var i = 0; i < options.Warmups; i++)
            VerifyRepeat(workload, Run(workload), referenceTotal, referenceDigest);

        var samples = new List<Sample>(options.Repetitions);
        for (var i = 0; i < options.Repetitions; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            process.Refresh();
            var workingSetBefore = process.WorkingSet64;
            var cpuBefore = process.TotalProcessorTime;
            var gen0 = GC.CollectionCount(0);
            var gen1 = GC.CollectionCount(1);
            var gen2 = GC.CollectionCount(2);
            var allocationBefore = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var total = Run(workload);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var allocation = GC.GetAllocatedBytesForCurrentThread() - allocationBefore;
            var cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            var collections = new[] { GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2 };
            var managedHeapAfter = GC.GetTotalMemory(forceFullCollection: false);
            process.Refresh();
            var workingSetAfter = process.WorkingSet64;
            var peakWorkingSet = process.PeakWorkingSet64;
            VerifyRepeat(workload, total, referenceTotal, referenceDigest);
            samples.Add(new Sample(i + 1, elapsed, cpu, 100d * cpu / elapsed, allocation, collections,
                workingSetBefore, workingSetAfter, peakWorkingSet, managedHeapAfter,
                Exact(total), referenceDigest, workload.Outputs.Length * 1000d / elapsed));
        }

        var durations = samples.Select(sample => sample.WallMilliseconds).Order().ToArray();
        var mean = durations.Average();
        var deviation = durations.Length > 1
            ? Math.Sqrt(durations.Sum(value => (value - mean) * (value - mean)) / (durations.Length - 1))
            : (double?)null;
        Console.WriteLine(FormattableString.Invariant($"{options.Label} {workload.Name}: median {Median(durations):F3} ms; checksum {Exact(referenceTotal)}"));
        return new
        {
            workload.Name,
            Fixture = new
            {
                InstrumentCount = workload.Schedules.Length,
                PaymentsPerInstrument = workload.Schedules[0].Length,
                TotalPayments = workload.Schedules.Sum(schedule => schedule.Length),
                PillarCount = workload.Version.Points.Count,
                PillarOrder = "Ascending dates",
                AsOf = workload.Version.AsOf.ToString("yyyy-MM-dd", Invariant),
                ValuationDate = workload.ValuationDate.ToString("yyyy-MM-dd", Invariant),
                ShortMoveBps = Exact(workload.ShortMoveBps),
                LongMoveBps = Exact(workload.LongMoveBps),
                Currency = "Synthetic USD; no cross-currency aggregation",
                SignedAmounts = "Every fifth instrument has negative principal and coupons; others are positive. Final principal only; monthly coupons are unrounded decimals.",
                Identity = "Fixed GUIDs and dates; no random source, current date, provider, database or account access."
            },
            Repeatability = new { DecimalTotal = Exact(referenceTotal), OrderedPresentValuesSha256 = referenceDigest },
            Summary = new
            {
                MedianMilliseconds = Median(durations),
                MinimumMilliseconds = durations[0],
                MaximumMilliseconds = durations[^1],
                MeanMilliseconds = mean,
                SampleStandardDeviationMilliseconds = deviation,
                CoefficientOfVariation = deviation / mean,
                MedianThreadAllocatedBytes = Median(samples.Select(sample => (double)sample.ThreadAllocatedBytes).Order().ToArray()),
                MeanProcessCpuMilliseconds = samples.Average(sample => sample.ProcessCpuMilliseconds)
            },
            Samples = samples
        };
    }

    private static decimal Run(Workload workload)
    {
        var total = 0m;
        for (var i = 0; i < workload.Schedules.Length; i++)
        {
            var value = FixedIncome.Discount(workload.Version, workload.ValuationDate, workload.Schedules[i], workload.ShortMoveBps, workload.LongMoveBps);
            if (!value.PresentValue.HasValue || value.UncoveredPayment.HasValue)
                throw new InvalidOperationException($"Synthetic {workload.Name} instrument {i} unexpectedly lacks full valuation coverage.");
            workload.Outputs[i] = value.PresentValue.Value;
            total += value.PresentValue.Value;
        }
        return total;
    }

    private static Workload CreateCase(string name)
    {
        var pillars = name == "two-pillars" ? 2 : 60;
        var payments = name == "two-pillars" ? 12 : 120;
        var valuation = new DateOnly(2025, 2, 1);
        var asOf = new DateOnly(2025, 1, 1);
        var points = Enumerable.Range(1, pillars).Select(i =>
        {
            var date = valuation.AddMonths(i * payments / pillars);
            var years = (decimal)(date.DayNumber - asOf.DayNumber) / 365m;
            return new SecurityCurvePointDto(date, 1m / (1m + 0.03m * years));
        }).ToArray();
        var schedules = new StructuredCashFlowScheduleEntry[1_000][];
        for (var i = 0; i < schedules.Length; i++)
        {
            var principal = (10_000m + (i % 101) * 25.5m) * (i % 5 == 0 ? -1m : 1m);
            var coupon = principal * (0.025m + (i % 20) * 0.001m) / 12m;
            schedules[i] = Enumerable.Range(1, payments)
                .Select(month => Payment(valuation.AddMonths(month), month == payments ? principal : 0m, coupon)).ToArray();
        }
        return new Workload(name, Version(asOf, points), valuation, schedules,
            name == "monthly-60-shock" ? 25m : 0m, name == "monthly-60-shock" ? 150m : 0m, new decimal[schedules.Length]);
    }

    private static object VerifyHandCalculatedExample()
    {
        var asOf = new DateOnly(2025, 1, 1);
        var valuation = asOf.AddDays(10);
        var paymentDate = asOf.AddDays(15);
        // At days 10 and 20 factors are 0.8 and 0.4. Day 15 is 0.6; rebased to day 10:
        // (100 principal + 20 interest) * (0.6 / 0.8) - 10 paid on valuation day = 80.
        var version = Version(asOf, [new(asOf.AddDays(10), 0.8m), new(asOf.AddDays(20), 0.4m)]);
        var result = FixedIncome.Discount(version, valuation, [Payment(valuation, -10m, 0m), Payment(paymentDate, 100m, 20m)], 0m, 0m);
        if (result.PresentValue != 80m || result.UncoveredPayment.HasValue)
            throw new InvalidOperationException("The independently calculated two-pillar present value must be exactly 80.");
        return new { ExpectedPresentValue = "80", ActualPresentValue = Exact(result.PresentValue.Value), Formula = "(100 + 20) * (0.6 / 0.8) - 10", Passed = true };
    }

    private static SecurityCurveVersionDto Version(DateOnly asOf, IReadOnlyList<SecurityCurvePointDto> points)
        => new(Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.Parse("22222222-2222-2222-2222-222222222222"),
            "synthetic-discount", 1, asOf, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), null,
            "synthetic", "probe", points, "synthetic-not-persisted");

    private static StructuredCashFlowScheduleEntry Payment(DateOnly date, decimal principal, decimal interest)
        => new(new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)), principal, interest, 1m);

    private static string OutputDigest(decimal[] values)
    {
        var text = new StringBuilder();
        foreach (var value in values)
            text.Append(Exact(value)).Append('\n');
        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    private static void VerifyRepeat(Workload workload, decimal actual, decimal expected, string digest)
    {
        if (actual != expected || OutputDigest(workload.Outputs) != digest)
            throw new InvalidOperationException($"Non-deterministic output in {workload.Name}.");
    }

    private static string Exact(decimal value) => value.ToString("G29", Invariant);
    private static double Median(double[] sorted) => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2d;
    private static string? Metadata(string key) => typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(item => item.Key == key)?.Value;

    private static string? CpuModel()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim();
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
    }

    private static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length || args[i] is not ("--output" or "--label" or "--repetitions" or "--warmups" or "--case") || !values.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException("Expected unique named options and values; use --help for syntax.");
        }
        if (!values.TryGetValue("--output", out var output) || string.IsNullOrWhiteSpace(output) || !values.TryGetValue("--label", out var label) || string.IsNullOrWhiteSpace(label))
            throw new ArgumentException("Both --output and --label are required.");
        var repetitions = Number("--repetitions", 7, 1, 1000);
        var warmups = Number("--warmups", 2, 0, 1000);
        values.TryGetValue("--case", out var name);
        if (name is not null && !CaseNames.Contains(name, StringComparer.Ordinal))
            throw new ArgumentException($"Unknown --case: {name}");
        return new Options(output, label, repetitions, warmups, name);

        int Number(string key, int fallback, int minimum, int maximum)
        {
            if (!values.TryGetValue(key, out var value))
                return fallback;
            if (!int.TryParse(value, NumberStyles.None, Invariant, out var number) || number < minimum || number > maximum)
                throw new ArgumentException($"{key} must be an integer between {minimum} and {maximum}.");
            return number;
        }
    }

    private sealed record Options(string Output, string Label, int Repetitions, int Warmups, string? Case);
    private sealed record Workload(string Name, SecurityCurveVersionDto Version, DateOnly ValuationDate, StructuredCashFlowScheduleEntry[][] Schedules, decimal ShortMoveBps, decimal LongMoveBps, decimal[] Outputs);
    private sealed record Sample(int Repetition, double WallMilliseconds, double ProcessCpuMilliseconds, double CpuPercent,
        long ThreadAllocatedBytes, int[] GcCollectionsByGeneration, long WorkingSetBeforeBytes, long WorkingSetAfterBytes,
        long PeakWorkingSetBytes, long ManagedHeapAfterBytes, string DecimalTotal, string OrderedPresentValuesSha256, double InstrumentsPerSecond);
}
