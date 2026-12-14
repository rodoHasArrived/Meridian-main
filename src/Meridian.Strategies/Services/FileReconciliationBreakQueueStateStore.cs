using System.Text;
using System.Text.Json;
using Meridian.Storage.Archival;

namespace Meridian.Strategies.Services;

/// <summary>
/// File persistence for the reconciliation break queue: one integrity-checked snapshot
/// (<c>reconciliation-break-queue.json</c>, schema 6 with a content hash) rewritten atomically on
/// every commit, plus the read-only legacy JSONL audit sidecar used for one-time migration.
/// </summary>
/// <remarks>
/// Concurrency posture: every mutation holds <c>reconciliation-break-queue.lock</c> opened with
/// <see cref="FileShare.None"/>, a cross-process lease, and the repository reloads the snapshot
/// under it. Commits therefore never race and never raise
/// <see cref="ReconciliationBreakQueueConcurrencyException"/>.
/// </remarks>
internal sealed class FileReconciliationBreakQueueStateStore : IReconciliationBreakQueueStateStore
{
    private readonly string _snapshotPath;
    private readonly string _auditPath;
    private readonly string _mutationLockPath;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Func<string, string, CancellationToken, Task> _stateWriter;

    public FileReconciliationBreakQueueStateStore(
        string dataDirectory,
        JsonSerializerOptions jsonOptions,
        Func<string, string, CancellationToken, Task>? stateWriter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _jsonOptions = jsonOptions ?? throw new ArgumentNullException(nameof(jsonOptions));
        _stateWriter = stateWriter ?? ((path, content, ct) => AtomicFileWriter.WriteAsync(path, content, ct));

        Directory.CreateDirectory(dataDirectory);
        _snapshotPath = Path.Combine(dataDirectory, "reconciliation-break-queue.json");
        _auditPath = Path.Combine(dataDirectory, "reconciliation-break-queue-audit.jsonl");
        _mutationLockPath = Path.Combine(dataDirectory, "reconciliation-break-queue.lock");
    }

    public string LegacyAuditLocation => _auditPath;

    public bool TracksCommittedState => false;

    public ValueTask<bool> IsCurrentAsync(object? loadedStamp, CancellationToken ct)
        => ValueTask.FromResult(Equals(loadedStamp, ReadSnapshotStamp()));

    public async Task<ReconciliationBreakQueueStoredState> ReadAsync(CancellationToken ct)
    {
        var snapshotStampAtRead = ReadSnapshotStamp();
        if (File.Exists(_snapshotPath))
        {
            ReconciliationBreakQueueRepository.BreakQueueSnapshot? snapshot;
            await using (var stream = File.OpenRead(_snapshotPath))
            {
                snapshot = await JsonSerializer
                    .DeserializeAsync<ReconciliationBreakQueueRepository.BreakQueueSnapshot>(stream, _jsonOptions, ct)
                    .ConfigureAwait(false);
            }

            if (snapshot is null)
            {
                throw new InvalidDataException(
                    $"Reconciliation break queue snapshot '{_snapshotPath}' did not contain a readable snapshot.");
            }

            ValidateSnapshotIntegrity(snapshot);
            return new ReconciliationBreakQueueStoredState(snapshot, LegacyAuditPresent: false, snapshotStampAtRead);
        }

        return new ReconciliationBreakQueueStoredState(
            Snapshot: null,
            LegacyAuditPresent: File.Exists(_auditPath),
            snapshotStampAtRead);
    }

    public Task<TextReader?> OpenLegacyAuditAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(_auditPath))
        {
            return Task.FromResult<TextReader?>(null);
        }

        var stream = File.OpenRead(_auditPath);
        return Task.FromResult<TextReader?>(new StreamReader(stream, Encoding.UTF8));
    }

    public async Task<IAsyncDisposable> AcquireMutationLeaseAsync(
        ReconciliationBreakQueueLeaseKind kind,
        CancellationToken ct)
    {
        // Ordinary and close-scope mutations share one exclusive lock file.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    _mutationLockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), ct).ConfigureAwait(false);
            }
        }
    }

    public object? AttachCommittedState(object? stamp, ReconciliationBreakQueueRepository.RepositoryState state) => stamp;

    public async Task<object?> CommitAsync(ReconciliationBreakQueueCommit commit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var snapshot = commit.BuildSnapshot();
        var contentHash = ComputeSnapshotContentHash(snapshot);
        snapshot = snapshot with { ContentHashSha256 = contentHash };
        var json = JsonSerializer.Serialize(snapshot, _jsonOptions);
        await _stateWriter(_snapshotPath, json, ct).ConfigureAwait(false);
        return ReadSnapshotStamp();
    }

    private SnapshotStamp? ReadSnapshotStamp()
    {
        if (!File.Exists(_snapshotPath))
        {
            return null;
        }

        var info = new FileInfo(_snapshotPath);
        return new SnapshotStamp(info.Length, info.LastWriteTimeUtc.Ticks);
    }

    private void ValidateSnapshotIntegrity(ReconciliationBreakQueueRepository.BreakQueueSnapshot snapshot)
    {
        if (snapshot.SchemaVersion is < 1 or > ReconciliationBreakQueueRepository.CurrentSnapshotSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported reconciliation break queue snapshot schema version '{snapshot.SchemaVersion}'.");
        }

        if (snapshot.SchemaVersion < ReconciliationBreakQueueRepository.CurrentSnapshotSchemaVersion)
        {
            return;
        }

        var expectedHash = ComputeSnapshotContentHash(snapshot);
        var legacyTypedSerializationHash = ReconciliationBreakQueueRepository.HashPayload(JsonSerializer.Serialize(
            snapshot with { ContentHashSha256 = null },
            _jsonOptions));
        if (string.IsNullOrWhiteSpace(snapshot.ContentHashSha256) ||
            (!string.Equals(snapshot.ContentHashSha256, expectedHash, StringComparison.Ordinal) &&
             !string.Equals(snapshot.ContentHashSha256, legacyTypedSerializationHash, StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                "Reconciliation break queue snapshot failed content hash verification.");
        }
    }

    private string ComputeSnapshotContentHash(ReconciliationBreakQueueRepository.BreakQueueSnapshot snapshot)
    {
        var node = JsonSerializer.SerializeToNode(
            snapshot with { ContentHashSha256 = null },
            _jsonOptions)?.AsObject()
            ?? throw new InvalidDataException(
                "Reconciliation break queue snapshot could not be canonicalized for content hash verification.");
        node["contentHashSha256"] = null;
        return ReconciliationBreakQueueRepository.HashPayload(node.ToJsonString())!;
    }

    private sealed record SnapshotStamp(long Length, long LastWriteUtcTicks);
}
