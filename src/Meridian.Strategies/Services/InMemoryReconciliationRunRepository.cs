using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>Retains reconciliation results in memory and serializes mutations and observation-continuity updates.</summary>
public sealed class InMemoryReconciliationRunRepository : IReconciliationRunRepository
{
    private readonly List<ReconciliationRunDetail> _runs = [];
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly AsyncLocal<int> _leaseCallbackDepth = new();

    public async Task SaveAsync(ReconciliationRunDetail detail, CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        _ = await SaveWithFirstObservationContinuityAsync(detail, ct).ConfigureAwait(false);
    }

    public async Task<ReconciliationRunDetail> SaveWithFirstObservationContinuityAsync(
        ReconciliationRunDetail detail,
        CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentNullException.ThrowIfNull(detail);

        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var normalized = ReconciliationRunContinuity.UpsertAndNormalize(_runs, ReconciliationRunSnapshotCodec.Copy(detail));
            var committed = ReconciliationRunSnapshotCodec.Copy(normalized.Single(run =>
                run.Summary.ReconciliationRunId == detail.Summary.ReconciliationRunId));
            ct.ThrowIfCancellationRequested();
            _runs.Clear();
            _runs.AddRange(normalized);
            return committed;
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<TResult> ExecuteWithLatestForRunLeaseAsync<TResult>(
        string runId,
        Func<ReconciliationRunDetail?, CancellationToken, Task<TResult>> callback,
        CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(callback);

        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latest = FindLatest(runId);
            _leaseCallbackDepth.Value++;
            try
            {
                return await callback(latest, ct).ConfigureAwait(false);
            }
            finally
            {
                _leaseCallbackDepth.Value--;
            }
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<ReconciliationRunDetail?> GetByIdAsync(
        string reconciliationRunId,
        CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentException.ThrowIfNullOrWhiteSpace(reconciliationRunId);

        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var found = _runs.FirstOrDefault(run => run.Summary.ReconciliationRunId == reconciliationRunId);
            return found is null ? null : ReconciliationRunSnapshotCodec.Copy(found);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<ReconciliationRunDetail?> GetLatestForRunAsync(
        string runId,
        CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return FindLatest(runId);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<IReadOnlyList<ReconciliationRunSummary>> GetHistoryForRunAsync(
        string runId,
        CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _runs
                .Where(run => string.Equals(run.Summary.RunId, runId, StringComparison.Ordinal))
                .OrderByDescending(static run => run.Summary.CreatedAt)
                .Select(static run => run.Summary)
                .ToArray();
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private ReconciliationRunDetail? FindLatest(string runId) =>
        _runs
            .Where(run => string.Equals(run.Summary.RunId, runId, StringComparison.Ordinal))
            .OrderByDescending(static run => run.Summary.CreatedAt)
            .Select(ReconciliationRunSnapshotCodec.Copy)
            .FirstOrDefault();

    private void ThrowIfLeaseCallbackReentry()
    {
        if (_leaseCallbackDepth.Value > 0)
        {
            throw new InvalidOperationException(
                "A reconciliation repository lease callback cannot re-enter the repository.");
        }
    }
}
