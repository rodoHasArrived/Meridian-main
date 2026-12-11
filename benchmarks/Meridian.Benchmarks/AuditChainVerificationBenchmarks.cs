using BenchmarkDotNet.Attributes;
using Meridian.Storage.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Warm local-file archive audit verification through the actual archive-health service
/// boundary. The valid chain checks every retained file reference; first-entry tampering
/// measures how much unread tail work is performed before returning the exact failure.
/// These measurements do not establish Windows UI latency or production disk throughput.
/// </summary>
[MemoryDiagnoser]
[MinColumn, MaxColumn, MedianColumn]
[SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)]
public class AuditChainVerificationBenchmarks
{
    private AuditChainVerificationWorkload _workload = null!;
    private AuditChainVerifyResult? _lastResult;

    [Params(1_000, 100_000)]
    public int EntryCount { get; set; }

    [Params(false, true)]
    public bool CorruptFirstEntry { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        _workload = await AuditChainVerificationWorkload.CreateAsync(EntryCount, CorruptFirstEntry)
            .ConfigureAwait(false);
    }

    [Benchmark]
    public async Task<AuditChainVerifyResult> VerifyAuditChain()
    {
        _lastResult = await _workload.VerifyAsync().ConfigureAwait(false);
        return _lastResult;
    }

    // One full verification per iteration keeps a large archive from being repeated
    // by an unrolled batch. This assertion is excluded from timing and allocation.
    [IterationCleanup]
    public void VerifyResult()
    {
        if (_lastResult is null)
            throw new InvalidOperationException("The benchmark did not return an audit verification result.");

        _workload.VerifyResult(_lastResult);
        _lastResult = null;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        try
        {
            _workload.VerifyRetainedEvidence();
        }
        finally
        {
            _workload.Dispose();
        }
    }
}
