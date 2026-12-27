using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Store;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Services;

/// <summary>
/// File-backed <see cref="IReconciliationRunRepository"/> that persists reconciliation run
/// details to a JSON snapshot using atomic writes, so completed runs and their history survive
/// process restarts. Replaces <see cref="InMemoryReconciliationRunRepository"/> for production
/// workstation hosting while preserving identical query semantics. Every operation reads the
/// current snapshot from disk (no in-memory cache), so runs written by another process sharing the
/// same data directory remain visible to reads.
/// </summary>
public sealed class FileReconciliationRunRepository
    : JsonFileSnapshotStore<FileReconciliationRunRepository.ReconciliationRunSnapshot>,
      IDurableReconciliationRunRepository
{
    private static readonly AsyncLocal<string?> ActiveLeaseCallbackPath = new();

    private readonly ILogger<FileReconciliationRunRepository> _logger;
    private readonly string _mutationLockPath;

    public FileReconciliationRunRepository(
        string dataDirectory,
        ILogger<FileReconciliationRunRepository> logger)
        : base(GetSnapshotPath(dataDirectory), ReconciliationRunSnapshotCodec.Options)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Directory.CreateDirectory(dataDirectory);
        _mutationLockPath = Path.GetFullPath(Path.Combine(dataDirectory, "reconciliation-runs.lock"));
    }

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
        ArgumentNullException.ThrowIfNull(detail.Summary);
        ArgumentException.ThrowIfNullOrWhiteSpace(detail.Summary.ReconciliationRunId);

        // Serialize the full read-normalize-write cycle across repository instances and processes,
        // such as the WPF and browser workstations sharing one data root.
        await using var mutationLease = await ReconciliationMutationLease.AcquireAsync(_mutationLockPath, ct).ConfigureAwait(false);
        return await UpdateSnapshotAsync(snapshot =>
        {
            var normalized = ReconciliationRunContinuity.UpsertAndNormalize(
                snapshot.Runs,
                ReconciliationRunSnapshotCodec.Copy(detail));
            var persistedDetail = normalized.Single(run =>
                string.Equals(
                    run.Summary.ReconciliationRunId,
                    detail.Summary.ReconciliationRunId,
                    StringComparison.Ordinal));
            return (new ReconciliationRunSnapshot(normalized), persistedDetail);
        }, ct).ConfigureAwait(false);
    }

    public async Task<TResult> ExecuteWithLatestForRunLeaseAsync<TResult>(
        string runId,
        Func<ReconciliationRunDetail?, CancellationToken, Task<TResult>> callback,
        CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(callback);

        await using var mutationLease = await ReconciliationMutationLease.AcquireAsync(_mutationLockPath, ct).ConfigureAwait(false);
        var latest = await ReadSnapshotAsync(
                snapshot => snapshot.Runs
                    .Where(run => string.Equals(run.Summary.RunId, runId, StringComparison.Ordinal))
                    .OrderByDescending(static run => run.Summary.CreatedAt)
                    .FirstOrDefault(),
                ct)
            .ConfigureAwait(false);
        var previousLeaseCallbackPath = ActiveLeaseCallbackPath.Value;
        ActiveLeaseCallbackPath.Value = _mutationLockPath;
        try
        {
            return await callback(latest, ct).ConfigureAwait(false);
        }
        finally
        {
            ActiveLeaseCallbackPath.Value = previousLeaseCallbackPath;
        }
    }

    public async Task<ReconciliationRunDetail?> GetByIdAsync(string reconciliationRunId, CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentException.ThrowIfNullOrWhiteSpace(reconciliationRunId);

        return await ReadSnapshotAsync(
            snapshot => snapshot.Runs.FirstOrDefault(run =>
                string.Equals(
                    run.Summary.ReconciliationRunId,
                    reconciliationRunId,
                    StringComparison.Ordinal)), ct).ConfigureAwait(false);
    }

    public async Task<ReconciliationRunDetail?> GetLatestForRunAsync(string runId, CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        return await ReadSnapshotAsync(snapshot => snapshot.Runs
            .Where(run => string.Equals(run.Summary.RunId, runId, StringComparison.Ordinal))
            .OrderByDescending(static run => run.Summary.CreatedAt)
            .FirstOrDefault(), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReconciliationRunSummary>> GetHistoryForRunAsync(string runId, CancellationToken ct = default)
    {
        ThrowIfLeaseCallbackReentry();
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        return await ReadSnapshotAsync(snapshot => snapshot.Runs
            .Where(run => string.Equals(run.Summary.RunId, runId, StringComparison.Ordinal))
            .OrderByDescending(static run => run.Summary.CreatedAt)
            .Select(static run => run.Summary)
            .ToArray(), ct).ConfigureAwait(false);
    }

    protected override ReconciliationRunSnapshot CreateEmptySnapshot() => new([]);

    protected override ReconciliationRunSnapshot HandleCorruptSnapshot(JsonException exception)
    {
        _logger.LogError(exception, "Refusing to replace corrupt reconciliation history at {Path}.", SnapshotPath);
        throw new InvalidDataException("The reconciliation history cannot be read. Restore the retained snapshot before continuing.", exception);
    }

    protected override ReconciliationRunSnapshot HandleNullSnapshot()
        => HandleCorruptSnapshot(new JsonException("An existing reconciliation history cannot be JSON null."));

    protected override ReconciliationRunSnapshot OnSnapshotLoaded(ReconciliationRunSnapshot snapshot)
    {
        if (snapshot.Runs is null)
            return HandleCorruptSnapshot(new JsonException("A reconciliation history must contain a runs collection."));

        var scopes = new Dictionary<string, (string, Guid?)>(StringComparer.Ordinal);
        var unique = new List<ReconciliationRunDetail>(snapshot.Runs.Count);
        foreach (var run in snapshot.Runs)
        {
            if (run?.Summary is not { } summary || string.IsNullOrWhiteSpace(summary.ReconciliationRunId)
                || string.IsNullOrWhiteSpace(summary.RunId) || !ReconciliationRunContinuity.HasConsistentRows(run))
                return HandleCorruptSnapshot(new JsonException("A retained run lacks required identity or comparison rows."));

            // Keep the first (newest) legacy copy, but never resolve conflicting ownership by order.
            var scope = (summary.RunId, summary.BankEntityId);
            if (scopes.TryAdd(summary.ReconciliationRunId, scope))
                unique.Add(run);
            else if (scopes[summary.ReconciliationRunId] != scope)
                return HandleCorruptSnapshot(new JsonException("A reconciliation ID has more than one strategy or bank scope."));
        }
        return new ReconciliationRunSnapshot(unique);
    }

    private static string GetSnapshotPath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        return Path.Combine(dataDirectory, "reconciliation-runs.json");
    }

    private void ThrowIfLeaseCallbackReentry()
    {
        var activePath = ActiveLeaseCallbackPath.Value;
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(activePath, _mutationLockPath, pathComparison))
        {
            throw new InvalidOperationException(
                "A reconciliation repository lease callback cannot re-enter the repository.");
        }
    }

    /// <summary>Persisted snapshot shape. Public only because it parameterizes the base class.</summary>
    public sealed record ReconciliationRunSnapshot(IReadOnlyList<ReconciliationRunDetail> Runs);
}
