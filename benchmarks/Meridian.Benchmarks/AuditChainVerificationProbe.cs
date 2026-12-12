using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Meridian.Benchmarks;

/// <summary>
/// Emits raw observations for a repeatable, warm-file audit verification probe.
/// </summary>
/// <remarks>
/// The source-linked runner is isolated from the normal product project graph. It measures
/// the real verification implementation, but does not establish a successful product build
/// or Windows interaction latency. Process peak working set includes fixture construction
/// and warmup; it is not a per-operation peak. Record the source revision, hardware, storage
/// medium and affinity alongside the raw output when comparing runs.
/// </remarks>
public static class AuditChainVerificationProbe
{
    public static async Task RunAsync(int entryCount, bool corrupt, int repetitions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(entryCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(repetitions, 1);

        using var workload = await AuditChainVerificationWorkload.CreateAsync(entryCount, corrupt);
        for (var i = 0; i < 2; i++)
            workload.VerifyResult(await workload.VerifyAsync());

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var samples = new List<object>();
        using var process = Process.GetCurrentProcess();
        for (var i = 0; i < repetitions; i++)
        {
            var allocated = GC.GetTotalAllocatedBytes(true);
            var gc0 = GC.CollectionCount(0);
            var gc1 = GC.CollectionCount(1);
            var gc2 = GC.CollectionCount(2);
            var cpu = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            var result = await workload.VerifyAsync();
            timer.Stop();
            var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            workload.VerifyResult(result);
            process.Refresh();
            samples.Add(new
            {
                iteration = i,
                elapsedMs = timer.Elapsed.TotalMilliseconds,
                allocatedBytes = bytes,
                cpuMs,
                gen0 = GC.CollectionCount(0) - gc0,
                gen1 = GC.CollectionCount(1) - gc1,
                gen2 = GC.CollectionCount(2) - gc2,
                workingSetBytes = process.WorkingSet64,
                peakWorkingSetBytes = process.PeakWorkingSet64,
                result.IsValid,
                result.EntriesChecked,
                result.TamperedAt,
                tamperPath = result.FirstTamperPath is null ? null : Path.GetFileName(result.FirstTamperPath)
            });
        }

        workload.VerifyRetainedEvidence();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            entryCount,
            corrupt,
            repetitions,
            warmups = 2,
            workload.SourceBytes,
            workload.ChainBytes,
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            processorCount = Environment.ProcessorCount,
            samples
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
