using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Store;

/// <summary>
/// Base class for whole-file JSON snapshot stores: state lives in a single JSON document that is
/// loaded on demand, mutated in memory, and persisted with <see cref="AtomicFileWriter"/> so the
/// file is never left partially written. A <see cref="SemaphoreSlim"/> serializes read-modify-write
/// cycles. Derived stores supply the empty snapshot, choose reflection- or source-generated
/// serialization via the constructor, and can override the corrupt-snapshot and post-load hooks to
/// keep their historical recovery semantics (propagate, log-and-start-fresh, or fail fast).
/// </summary>
public abstract class JsonFileSnapshotStore<TSnapshot> where TSnapshot : class
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions? _serializerOptions;
    private readonly JsonTypeInfo<TSnapshot>? _typeInfo;

    protected JsonFileSnapshotStore(string snapshotPath, JsonSerializerOptions serializerOptions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotPath);
        ArgumentNullException.ThrowIfNull(serializerOptions);
        SnapshotPath = snapshotPath;
        _serializerOptions = serializerOptions;
    }

    protected JsonFileSnapshotStore(string snapshotPath, JsonTypeInfo<TSnapshot> typeInfo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotPath);
        ArgumentNullException.ThrowIfNull(typeInfo);
        SnapshotPath = snapshotPath;
        _typeInfo = typeInfo;
    }

    /// <summary>Full path of the snapshot file.</summary>
    protected string SnapshotPath { get; }

    /// <summary>Snapshot used when the file does not exist yet (or after recoverable corruption).</summary>
    protected abstract TSnapshot CreateEmptySnapshot();

    /// <summary>
    /// Called when the snapshot file exists but cannot be parsed. The default rethrows so data
    /// problems are not silently discarded; stores whose contract is "start fresh on corruption"
    /// override this to log and return <see cref="CreateEmptySnapshot"/>.
    /// </summary>
    protected virtual TSnapshot HandleCorruptSnapshot(JsonException exception) => throw exception;

    /// <summary>Override when a JSON null in an existing file is different from a missing file.</summary>
    protected virtual TSnapshot HandleNullSnapshot() => CreateEmptySnapshot();

    /// <summary>
    /// Called after a snapshot is successfully deserialized. Stores with versioned snapshots
    /// override this to validate or upgrade the document. Default: return it unchanged.
    /// </summary>
    protected virtual TSnapshot OnSnapshotLoaded(TSnapshot snapshot) => snapshot;

    /// <summary>Runs a read against the current snapshot under the store gate.</summary>
    protected async Task<TResult> ReadSnapshotAsync<TResult>(
        Func<TSnapshot, TResult> read,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(read);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return read(await LoadSnapshotAsync(ct).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs a read-modify-write cycle under the store gate: the current snapshot is loaded, the
    /// update produces the replacement snapshot (and a result), and the replacement is written
    /// atomically before the result is returned.
    /// </summary>
    protected async Task<TResult> UpdateSnapshotAsync<TResult>(
        Func<TSnapshot, (TSnapshot Snapshot, TResult Result)> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await LoadSnapshotAsync(ct).ConfigureAwait(false);
            var (replacement, result) = update(current);
            await WriteSnapshotAsync(replacement, ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs a read-modify-write cycle that does not produce a result.</summary>
    protected Task UpdateSnapshotAsync(Func<TSnapshot, TSnapshot> update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        return UpdateSnapshotAsync(snapshot => (update(snapshot), true), ct);
    }

    /// <summary>
    /// Runs a read-modify-write cycle with hooks either side of the snapshot write, all inside the
    /// store gate. Stores whose durability depends on ordering a second write against the snapshot
    /// write — a write-ahead head kept outside the snapshot, an outbox marker — use this so the two
    /// writes cannot interleave with another cycle, and so a crash leaves a known ordering rather
    /// than an ambiguous one.
    /// </summary>
    /// <param name="update">
    /// Produces the replacement snapshot and the cycle's result. Async so a store can consult state
    /// it holds outside the snapshot (a head journal, an outbox) while still under the gate, rather
    /// than reading it beforehand and racing its own write.
    /// </param>
    /// <param name="beforeWrite">Runs after the replacement is produced, before it is persisted.</param>
    /// <param name="afterWrite">Runs once the replacement is durably persisted.</param>
    /// <param name="shouldWrite">
    /// Whether this cycle changed anything and must persist. Returning false skips the write and
    /// both hooks, leaving the retained file exactly as found.
    ///
    /// <para>Not a micro-optimization. This store replaces the whole document on every write, and the
    /// gate above is in-process only, so re-writing an unchanged snapshot is a chance to lose data
    /// rather than a no-op: another process that appended between this cycle's read and its write
    /// would have its record replaced by this cycle's stale copy. A cycle with nothing to say must
    /// say nothing.</para>
    /// </param>
    protected async Task<TResult> UpdateSnapshotAsync<TResult>(
        Func<TSnapshot, CancellationToken, Task<(TSnapshot Snapshot, TResult Result)>> update,
        Func<TSnapshot, TResult, CancellationToken, Task>? beforeWrite,
        Func<TSnapshot, TResult, CancellationToken, Task>? afterWrite,
        Func<TResult, bool>? shouldWrite,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await LoadSnapshotAsync(ct).ConfigureAwait(false);
            var (replacement, result) = await update(current, ct).ConfigureAwait(false);

            if (shouldWrite is not null && !shouldWrite(result))
            {
                return result;
            }

            if (beforeWrite is not null)
            {
                await beforeWrite(replacement, result, ct).ConfigureAwait(false);
            }

            await WriteSnapshotAsync(replacement, ct).ConfigureAwait(false);

            if (afterWrite is not null)
            {
                await afterWrite(replacement, result, ct).ConfigureAwait(false);
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads the snapshot without taking the gate. For use inside derived-class flows
    /// that manage their own locking; most stores should use the gated helpers instead.</summary>
    protected async Task<TSnapshot> LoadSnapshotAsync(CancellationToken ct = default)
    {
        if (!File.Exists(SnapshotPath))
        {
            return CreateEmptySnapshot();
        }

        TSnapshot? snapshot;
        try
        {
            // Share write/delete so a concurrent AtomicFileWriter replace from another process
            // (write-temp-then-rename) never causes a sharing violation on Windows; the reader
            // keeps the old file content, which is a consistent snapshot.
            var stream = new FileStream(
                SnapshotPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            // ConfigureAwait on the disposal too: no await on this read path resumes on a
            // captured context, so a startup caller that must block on it cannot deadlock.
            await using var streamLease = stream.ConfigureAwait(false);
            snapshot = _typeInfo is not null
                ? await JsonSerializer.DeserializeAsync(stream, _typeInfo, ct).ConfigureAwait(false)
                : await JsonSerializer.DeserializeAsync<TSnapshot>(stream, _serializerOptions, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            return HandleCorruptSnapshot(ex);
        }

        return snapshot is null ? HandleNullSnapshot() : OnSnapshotLoaded(snapshot);
    }

    /// <summary>Serializes and atomically persists the snapshot without taking the gate.</summary>
    protected async Task WriteSnapshotAsync(TSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var json = _typeInfo is not null
            ? JsonSerializer.Serialize(snapshot, _typeInfo)
            : JsonSerializer.Serialize(snapshot, _serializerOptions);
        await AtomicFileWriter.WriteAsync(SnapshotPath, json, ct).ConfigureAwait(false);
    }
}
