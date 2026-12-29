using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;
using Meridian.Storage.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// One authoritative local history, with a lifetime writer lease on a stable inode separate
/// from the atomically replaced data file. Dispose the store before reopening the directory.
/// </summary>
public sealed class FileServicerStatementBatchStore : IServicerStatementBatchStore, IDisposable
{
    internal const string FileName = "servicer-statement-batches.json";
    internal const string LocalMarker = "meridian.servicer-state/v2";
    private readonly string _path;
    private readonly FileStream _lease;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;
    private bool _requiresReconciliation;

    public bool IsDurable => true;
    public SemaphoreSlim MutationGate { get; } = new(1, 1);

    public FileServicerStatementBatchStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _path = Path.Combine(Path.GetFullPath(directory), FileName);
        _lease = AcquireLease(_path);
    }

    internal static FileStream AcquireLease(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public async Task<ServicerStatementState> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await ReadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ServicerStatementState> ReadAsync(CancellationToken ct)
    {
        if (_requiresReconciliation)
            throw new InvalidOperationException("A statement write failed. Reconcile and reopen the file store before further operations.");
        bool initialized = File.Exists(_path + ".initialized");
        if (!File.Exists(_path))
        {
            if (initialized)
                throw new InvalidDataException("Previously initialized statement history is missing.");
            return ServicerStatementState.Empty;
        }

        var state = ServicerStatementHistory.Decode(await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false));
        if (state.IsLegacy == initialized || state.DatabaseCutoverSha256 is not null ||
            initialized && await File.ReadAllTextAsync(_path + ".initialized", ct).ConfigureAwait(false) != LocalMarker)
            throw new InvalidDataException("Servicer history and initialization marker disagree. Reconcile before use.");
        return state;
    }

    public async Task<bool> TryCommitAsync(long expectedVersion, ServicerStatementState next,
        RemittanceReport? report = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (report is not null)
            throw new InvalidOperationException("A local statement history cannot atomically create a PostgreSQL report.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var current = await ReadAsync(ct).ConfigureAwait(false);
            if (current.Version != expectedVersion)
                return false;

            await SaveAsync(ServicerStatementHistory.Advance(current, next), ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Explicit offline conversion after stopping every v1 writer. The supplied digest pins the
    /// operator-reviewed file. Unassigned legacy rows retain their original identities and attempts.
    /// </summary>
    public async Task MigrateLegacyAsync(string expectedSha256, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Sha256Digest.IsCanonical(expectedSha256))
                throw new ArgumentException("A canonical migration digest is required.", nameof(expectedSha256));

            var bytes = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
            var source = ServicerStatementHistory.Decode(bytes);
            var markerPath = _path + ".initialized";
            var marker = File.Exists(markerPath) ? await File.ReadAllTextAsync(markerPath, ct).ConfigureAwait(false) : null;
            var pending = $"meridian.servicer-upgrade/v2/{expectedSha256}";
            if (!source.IsLegacy)
            {
                if (source.MigratedFromSha256 != expectedSha256 || marker != LocalMarker && marker != pending)
                    throw new InvalidOperationException("The migration source or initialization marker does not match.");
                var backup = await File.ReadAllBytesAsync(_path + ".backup-" + expectedSha256, ct).ConfigureAwait(false);
                if (Sha256Digest.Compute(backup) != expectedSha256)
                    throw new InvalidDataException("The retained migration backup failed verification.");
                if (marker == pending)
                    await AtomicFileWriter.WriteAsync(markerPath, LocalMarker, ct).ConfigureAwait(false);
                return;
            }

            if (marker is not null && marker != pending)
                throw new InvalidDataException("Cannot replace an initialized v2 history with a v1 file.");

            var upgraded = source with { Version = 1, IsLegacy = false, MigratedFromSha256 = expectedSha256 };
            var json = ServicerStatementHistory.Encode(upgraded);
            await BackupAsync(_path, bytes, expectedSha256, ct).ConfigureAwait(false);
            // A crash on either side of the snapshot swap is recoverable from this exact source.
            // Once finalized, an old writer replacing the file cannot silently roll back history.
            _requiresReconciliation = true;
            await AtomicFileWriter.WriteAsync(markerPath, pending, ct).ConfigureAwait(false);
            await AtomicFileWriter.WriteAsync(_path, json, UnixFileMode.UserRead | UnixFileMode.UserWrite,
                CancellationToken.None).ConfigureAwait(false);
            await AtomicFileWriter.WriteAsync(markerPath, LocalMarker, CancellationToken.None).ConfigureAwait(false);
            _requiresReconciliation = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static async Task BackupAsync(string path, byte[] bytes, string expectedSha256, CancellationToken ct)
    {
        if (Sha256Digest.Compute(bytes) != expectedSha256)
            throw new InvalidDataException("Statement history has changed since the migration review.");
        var backup = path + ".backup-" + expectedSha256;
        if (!File.Exists(backup))
        {
            await AtomicFileWriter.WriteAsync(backup, bytes,
                UnixFileMode.UserRead | UnixFileMode.UserWrite, ct).ConfigureAwait(false);
        }
        var retained = await File.ReadAllBytesAsync(backup, ct).ConfigureAwait(false);
        if (!bytes.AsSpan().SequenceEqual(retained))
            throw new InvalidDataException("Statement migration backup did not match the reviewed history.");
    }

    private async Task SaveAsync(ServicerStatementState next, CancellationToken ct)
    {
        var json = ServicerStatementHistory.Encode(next);
        // Persist a marker first. A crash before the first snapshot cannot turn a missing
        // initialized file into a fresh store. Clear the in-process stop only on known success.
        _requiresReconciliation = true;
        if (!File.Exists(_path + ".initialized"))
            await AtomicFileWriter.WriteAsync(_path + ".initialized", LocalMarker, ct).ConfigureAwait(false);
        await AtomicFileWriter.WriteAsync(_path, json, UnixFileMode.UserRead | UnixFileMode.UserWrite, ct).ConfigureAwait(false);
        _requiresReconciliation = false;
    }

    public void Dispose()
    {
        // Never transfer the lifetime lease while a command can still be dispatched.
        MutationGate.Wait();
        _gate.Wait();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            _lease.Dispose();
        }
        finally
        {
            _gate.Release();
            MutationGate.Release();
        }
    }
}
