using System.Buffers;
using System.IO.Compression;
using System.Text.Json;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Sinks;

public sealed partial class JsonlStorageSink
{
    // A successful second fsync does not prove a failed write reached storage.
    // Keep the first error for the lifetime of this sink, including idle-close
    // and background flush failures. Only recovery can resolve the uncertain tail.
    private sealed class FileSyncStatus
    {
        private Exception? _failure;

        public bool Failed => Volatile.Read(ref _failure) is not null;

        public void Fail(Exception error) => Interlocked.CompareExchange(ref _failure, error, null);

        public void ThrowIfFailed()
        {
            if (Volatile.Read(ref _failure) is { } error)
                throw new IOException("JSONL sync failed. Preserve the WAL and recover before restarting this sink.", error);
        }
    }

    private sealed class WriterState : IAsyncDisposable
    {
        private static readonly JsonWriterOptions JsonWriterOptions = new()
        {
            SkipValidation = true
        };
        private static readonly ReadOnlyMemory<byte> NewlineBytes = "\n"u8.ToArray();

        private readonly string _path;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly bool _compressed;
        private readonly bool _copyOnWrite;
        private FileStream? _stream;
        // Held while _stream is open so compression cannot delete a source we append to.
        private IDisposable? _fenceLease;
        // Held with the fence while the append stream is open, so compression in another process
        // sharing the data root cannot delete this source while it can still be appended to.
        private FileStream? _writerLock;
        private static readonly TimeSpan WriterLockTimeout = TimeSpan.FromMinutes(5);
        private JsonlPendingRange? _pending;
        private long _continuousStart;
        // Directories whose entries are not yet durable: the day file's own directory when this
        // writer created the file, plus the parent of every directory created for it. Fsynced
        // with the file at the next durability barrier, then cleared. Guarded by _gate.
        private List<string>? _pendingDirectorySyncs;
        private bool _compressedFileValidated;
        private long _fsyncCount;
        private DateTimeOffset _lastWriteUtc;

        private readonly ILogger _logger;
        private readonly Action? _archiveChecksumFault;
        private readonly Action? _fsyncFault;
        private readonly FileSyncStatus _fileSync;
        private volatile bool _directorySyncFailed;

        private WriterState(
            string path, bool compressed, bool copyOnWrite, ILogger logger, Action? archiveChecksumFault,
            Action? fsyncFault, FileSyncStatus fileSync, List<string>? pendingDirectorySyncs)
        {
            _pendingDirectorySyncs = pendingDirectorySyncs;
            _path = path;
            _compressed = compressed;
            _copyOnWrite = copyOnWrite;
            _logger = logger;
            _archiveChecksumFault = archiveChecksumFault;
            _fsyncFault = fsyncFault;
            _fileSync = fileSync;
        }

        public static WriterState Create(string path, bool compress, bool copyOnWrite, ILogger logger,
            Action? archiveChecksumFault, Action? fsyncFault, FileSyncStatus fileSync)
        {
            var directory = Path.GetDirectoryName(path)!;

            // A directory created here exists only in its parent's in-memory entry list until
            // that parent is fsynced. Record each such parent so power loss cannot drop a new
            // symbol/date directory together with the day file fsynced inside it.
            List<string>? pendingDirectorySyncs = null;
            for (var missing = directory; !string.IsNullOrEmpty(missing) && !Directory.Exists(missing);)
            {
                var parent = Path.GetDirectoryName(missing);
                if (string.IsNullOrEmpty(parent))
                    break;
                (pendingDirectorySyncs ??= new List<string>()).Add(parent);
                missing = parent;
            }

            Directory.CreateDirectory(directory);
            return new WriterState(path, compress, copyOnWrite, logger, archiveChecksumFault, fsyncFault, fileSync, pendingDirectorySyncs);
        }

        // Caller holds _gate and has just fsynced the file. Makes the new file's directory entry
        // (and any directories created for it) durable; without this a crash can lose a whole
        // new day file even though its bytes were fsynced.
        private void SyncPendingDirectories()
        {
            if (_pendingDirectorySyncs is not { Count: > 0 } pending)
                return;

            // Innermost first is not required for correctness; every listed directory is synced
            // before the list is cleared, so a failure part-way retries all of them.
            foreach (var directory in pending)
            {
                // Strict: this runs before the flush is acknowledged, so an unconfirmed entry
                // fails the flush (and is retried) instead of acknowledging a file that can vanish.
                AtomicFileWriter.SyncDirectoryOrThrowAsync(directory, CancellationToken.None).GetAwaiter().GetResult();
            }

            _pendingDirectorySyncs = null;
        }

        public long FsyncCount => Interlocked.Read(ref _fsyncCount);

        private long _writtenLength;

        /// <summary>End of the last complete write to the plain file; 0 before the first one.</summary>
        public long WrittenLength => Interlocked.Read(ref _writtenLength);

        // Recovery can keep its pre-crash misses only while our own
        // writes account for every byte after the last scan.
        public long ContiguousEndSince(long scannedLength)
        {
            var end = WrittenLength;
            return Interlocked.Read(ref _continuousStart) <= scannedLength ? end : 0;
        }

        /// <summary>Makes the next flush fsync the plain file although this process has not written to it.</summary>
        public async Task RequireFsyncAsync(
            JsonlSinkCheckpointFile.RecoveredFile observed, string root, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await WriteAppendStreamAsync(static _ => Task.CompletedTask, ct, observed).ConfigureAwait(false);
                if (_pendingDirectorySyncs is not null)
                    return;

                _pendingDirectorySyncs = [];
                var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                for (var directory = Path.GetDirectoryName(observed.Name); directory is not null;
                     directory = Path.GetDirectoryName(directory))
                {
                    _pendingDirectorySyncs.Add(directory);
                    var parent = Path.GetDirectoryName(directory);
                    if (directory.Equals(rootPath, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        if (parent is not null)
                            _pendingDirectorySyncs.Add(parent);
                        break;
                    }
                    if (Path.GetRelativePath(rootPath, directory).StartsWith("..", StringComparison.Ordinal))
                        break;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public bool HasOpenHandle => _stream is not null;

        /// <summary>A directory sync is outstanding after a successful file sync.</summary>
        public bool LastDirectorySyncFailed => _directorySyncFailed;

        // Persistent append stream (audit finding P10): the previous implementation routed
        // every flush through AtomicFileWriter.AppendAsync, which copies the ENTIRE existing
        // day file into a temp file per batch — O(day-file) I/O thousands of times per day.
        // Appending to a long-lived FileStream writes only the new bytes. Durability contract:
        // batches reach the OS on every write (FlushAsync); physical fsync happens in
        // FlushToDiskAsync, which the sink invokes from IStorageSink.FlushAsync — the barrier
        // EventPipeline awaits before committing the WAL. A crash between batch write and
        // sink flush can tear the file tail; those events are uncommitted in the WAL and
        // replay on startup. Plain JSONL tails are repaired before reopening; compressed
        // files use copy-on-write so an incomplete gzip member is never published.
        private FileStream EnsureStream()
        {
            if (_stream is not null)
                return _stream;

            var stream = new FileStream(
                _path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                // Other appenders may hold the file open too; JsonlSourceAppendLease orders the writes.
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous);

            try
            {
                if (stream.Length == 0)
                {
                    // Newly created (or never durably written): its directory entry must be
                    // fsynced along with the first fsync of its contents.
                    var directory = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        _pendingDirectorySyncs ??= new List<string>();
                        if (!_pendingDirectorySyncs.Contains(directory))
                            _pendingDirectorySyncs.Insert(0, directory);
                    }
                }

                JsonlAppendWriter.RepairTornTail(stream);
                stream.Position = stream.Length;
                _stream = stream;
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public async ValueTask WriteEventAsync(MarketEvent evt, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_copyOnWrite)
                {
                    EnsureCompressedFileIsReadable();
                    using var fence = await JsonlWriteFence.EnterWriteAsync(_path, ct).ConfigureAwait(false);
                    // A plain source replaced copy-on-write is still a source another process may be
                    // compressing; hold the writer lock as the append stream does.
                    await using var writerLock = _compressed ? null
                        : await JsonlWriterLock.AcquireSharedAsync(_path, WriterLockTimeout, ct).ConfigureAwait(false);
                    if (await TryAppendToPublishedArchiveAsync(stream => WriteEventToTargetStreamAsync(stream, evt, ct), ct).ConfigureAwait(false))
                        return;
                    await AppendCopyOnWriteAsync(stream => WriteSingleEventAsync(stream, evt, ct), ct).ConfigureAwait(false);
                    SyncPendingDirectories();
                    return;
                }

                await WriteAppendStreamAsync(
                    stream => WriteSingleEventAsync(stream, evt, ct),
                    ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Writes multiple events in a single batch operation without materializing
        /// intermediate JSON strings.
        /// </summary>
        public async ValueTask WriteBatchAsync(IReadOnlyList<MarketEvent> events, CancellationToken ct)
        {
            if (events.Count == 0)
                return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_copyOnWrite)
                {
                    EnsureCompressedFileIsReadable();
                    using var fence = await JsonlWriteFence.EnterWriteAsync(_path, ct).ConfigureAwait(false);
                    // A plain source replaced copy-on-write is still a source another process may be
                    // compressing; hold the writer lock as the append stream does.
                    await using var writerLock = _compressed ? null
                        : await JsonlWriterLock.AcquireSharedAsync(_path, WriterLockTimeout, ct).ConfigureAwait(false);
                    if (await TryAppendToPublishedArchiveAsync(stream => WriteEventsToTargetStreamAsync(stream, events, ct), ct).ConfigureAwait(false))
                        return;
                    await AppendCopyOnWriteAsync(stream => WriteEventsAsync(stream, events, ct), ct).ConfigureAwait(false);
                    SyncPendingDirectories();
                    return;
                }

                await WriteAppendStreamAsync(
                    stream => WriteEventsAsync(stream, events, ct),
                    ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Closes the file handle when the path has been idle longer than the threshold, so
        /// rolled-over day files release their handles (retention deletion on Windows) without
        /// losing append capability — the next write transparently reopens in append mode.
        /// </summary>
        public async ValueTask CloseIfIdleAsync(TimeSpan idleThreshold)
        {
            if (_stream is null)
                return;

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_stream is null || DateTimeOffset.UtcNow - _lastWriteUtc < idleThreshold)
                    return;

                await CloseStreamUnderGateAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        // Caller must hold _gate.
        private async ValueTask CloseStreamUnderGateAsync()
        {
            if (_stream is null)
                return;

            if (_pending is not null)
                await SyncDirtyUnderGateAsync(CancellationToken.None).ConfigureAwait(false);
            await RetireStreamUnderGateAsync().ConfigureAwait(false);
        }

        private async ValueTask RetireStreamUnderGateAsync()
        {
            var handle = _stream;
            _stream = null;
            try
            {
                if (handle is not null)
                    await handle.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ReleaseWriteLeases();
            }
        }

        // Caller must hold _gate. Releases in the reverse of acquisition order.
        private void ReleaseWriteLeases()
        {
            _writerLock?.Dispose();
            _writerLock = null;
            _fenceLease?.Dispose();
            _fenceLease = null;
        }

        // Caller holds _gate. If a cancellable write fails after reaching the OS, restore the
        // file to its last complete JSONL boundary. The buffer/WAL retry can then append the
        // original events without joining valid JSON to a torn prefix.
        private async Task WriteAppendStreamAsync(Func<Stream, Task> write, CancellationToken ct,
            JsonlSinkCheckpointFile.RecoveredFile? recovered = null)
        {
            _fileSync.ThrowIfFailed();
            if (_stream is null)
            {
                _fenceLease ??= await JsonlWriteFence.EnterWriteAsync(_path, ct).ConfigureAwait(false);
                try
                {
                    // Waits out a compression of this source in another process; the archive check
                    // below then sees its outcome, so a late write never recreates a compressed source.
                    _writerLock ??= await JsonlWriterLock.AcquireSharedAsync(_path, WriterLockTimeout, ct).ConfigureAwait(false);
                    if (recovered is null && await TryAppendToPublishedArchiveAsync(write, ct).ConfigureAwait(false))
                    {
                        ReleaseWriteLeases();
                        return;
                    }
                }
                catch
                {
                    ReleaseWriteLeases();
                    throw;
                }
            }

            JsonlSourceAppendLease append;
            try
            {
                append = await JsonlSourceAppendLease.EnterAsync(_path, ct).ConfigureAwait(false);
            }
            catch
            {
                // Without a stream nothing else would release them, and compression would stay refused.
                if (_stream is null)
                    ReleaseWriteLeases();
                throw;
            }

            await using var held = append;
            if (recovered is not null)
            {
                try
                {
                    using var current = File.OpenHandle(_path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    if ((recovered.Id.HasValue && JsonlFileIdentity.Read(current) != recovered.Id)
                        || RandomAccess.GetLength(current) != recovered.Length
                        || File.GetLastWriteTimeUtc(current) != recovered.Modified)
                        throw new IOException("The JSONL recovery source changed during identity lookup.");
                }
                catch
                {
                    if (_stream is null)
                        ReleaseWriteLeases();
                    throw;
                }
            }
            var stream = await PositionAtEndAsync().ConfigureAwait(false);
            var startPosition = stream.Position;
            try
            {
                await write(stream).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    stream.SetLength(startPosition);
                    stream.Position = startPosition;
                }
                catch (Exception rollbackError)
                {
                    AbandonFileUnderGate(rollbackError);
                    throw;
                }
                throw;
            }

            try
            {
                _pending ??= new JsonlPendingRange();
                _pending.Extend(stream.SafeFileHandle, recovered?.ScanStart ?? startPosition, stream.Position);
                if (startPosition != WrittenLength)
                    Interlocked.Exchange(ref _continuousStart, startPosition);
                Interlocked.Exchange(ref _writtenLength, stream.Position);
                _lastWriteUtc = DateTimeOffset.UtcNow;
            }
            catch (Exception ex)
            {
                // Bytes reached the OS, but we cannot verify them. Retain
                // the WAL instead of treating this as a clean rollback.
                AbandonFileUnderGate(ex);
                throw;
            }
        }

        // Call only under the append lease. Another appender may have extended the file since this
        // stream's last write, or replaced it: a copy-and-replace append publishes a new, longer file
        // under the same name, and bytes written to the old one would be lost.
        private async ValueTask<FileStream> PositionAtEndAsync()
        {
            try
            {
                if (_stream is not { } open)
                    return EnsureStream();

                if (_pending is null && !File.Exists(_path))
                {
                    await open.DisposeAsync().ConfigureAwait(false);
                    _stream = null;
                    return EnsureStream();
                }

                // Length alone cannot identify an inode. A different, longer
                // generation may be a legitimate copy-and-append operation.
                using var published = File.OpenHandle(_path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var length = RandomAccess.GetLength(published);
                if (_pending is not null && length < WrittenLength)
                    throw new IOException("The published JSONL file is missing unconfirmed bytes.");

                var same = JsonlFileIdentity.Read(open.SafeFileHandle) is { } id &&
                    JsonlFileIdentity.Read(published) == id;
                if (!same)
                {
                    _pending?.Verify(published);
                    await open.DisposeAsync().ConfigureAwait(false);
                    _stream = null;
                    return EnsureStream();
                }

                if (open.Position != length)
                {
                    JsonlAppendWriter.RepairTornTail(open);
                    open.Position = open.Length;
                }
                return open;
            }
            catch (Exception ex)
            {
                if (_pending is not null)
                    AbandonFileUnderGate(ex);
                else if (_stream is null)
                    ReleaseWriteLeases();
                throw;
            }
        }

        // Compressed files are always written copy-on-write. Refuse to append to a legacy torn
        // gzip file rather than publishing replayed members after the unreadable member and
        // allowing the WAL to commit data that readers cannot reach.
        private void EnsureCompressedFileIsReadable()
        {
            if (!_compressed || _compressedFileValidated || !File.Exists(_path))
                return;

            PublishedJsonlArchive.RequireReadableGzip(_path);
            _compressedFileValidated = true;
        }

        private async Task<bool> TryAppendToPublishedArchiveAsync(Func<Stream, Task> writePlain, CancellationToken ct)
        {
            if (_compressed || !await PublishedJsonlArchive.TryAppendAsync(
                    _path, writePlain, _logger, _archiveChecksumFault, ct).ConfigureAwait(false))
                return false;

            _lastWriteUtc = DateTimeOffset.UtcNow;
            return true;
        }

        // Caller holds _gate and the write fence. A plain source is replaced as a whole. A direct gzip
        // partition is itself an archive: every instance writing it, in this process or another, would
        // copy the same bytes and the last replacement would drop the others' members, so it takes the
        // same append lease and OS lock as a late append to a published archive. Its checksum is retired
        // before the bytes change and republished after, as for a published archive.
        private async Task AppendCopyOnWriteAsync(Func<Stream, Task> write, CancellationToken ct)
        {
            if (!_compressed)
            {
                await using (await JsonlSourceAppendLease.EnterAsync(_path, ct).ConfigureAwait(false))
                    await AtomicFileWriter.AppendAsync(_path, write, ct).ConfigureAwait(false);
                return;
            }

            using var appendLease = await JsonlWriteFence.EnterArchiveAppendAsync(_path, ct).ConfigureAwait(false);
            await using var processLease = await ArchiveAppendLock.AcquireAsync(_path, PublishedJsonlArchive.AppendLockTimeout, ct).ConfigureAwait(false);
            var sidecar = _path + ".sha256";
            await PublishedJsonlArchive.RequireRetainedChecksumAsync(_path, sidecar, ct).ConfigureAwait(false);
            if (File.Exists(sidecar))
                File.Delete(sidecar);
            await AtomicFileWriter.AppendAsync(_path, write, ct).ConfigureAwait(false);
            // Committed: as for a published archive, nothing after this may report failure.
            await PublishedJsonlArchive.RepublishChecksumAsync(_path, sidecar, _logger, _archiveChecksumFault).ConfigureAwait(false);
        }

        private async Task WriteSingleEventAsync(Stream stream, MarketEvent evt, CancellationToken ct)
        {
            if (_compressed)
            {
                using var gzipStream = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
                await WriteEventToTargetStreamAsync(gzipStream, evt, ct).ConfigureAwait(false);
                await gzipStream.FlushAsync(ct).ConfigureAwait(false);
                return;
            }

            await WriteEventToTargetStreamAsync(stream, evt, ct).ConfigureAwait(false);
        }

        private async Task WriteEventsAsync(Stream stream, IReadOnlyList<MarketEvent> events, CancellationToken ct)
        {
            if (_compressed)
            {
                using var gzipStream = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
                await WriteEventsToTargetStreamAsync(gzipStream, events, ct).ConfigureAwait(false);
                await gzipStream.FlushAsync(ct).ConfigureAwait(false);
                return;
            }

            await WriteEventsToTargetStreamAsync(stream, events, ct,
                bufferRecord: !_copyOnWrite && stream is FileStream).ConfigureAwait(false);
        }

        private static async Task WriteEventToTargetStreamAsync(Stream stream, MarketEvent evt, CancellationToken ct)
        {
            using var writer = new Utf8JsonWriter(stream, JsonWriterOptions);
            HighPerformanceJson.WriteTo(writer, evt);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            await stream.WriteAsync(NewlineBytes, ct).ConfigureAwait(false);
        }

        private static async Task WriteEventsToTargetStreamAsync(
            Stream stream, IReadOnlyList<MarketEvent> events, CancellationToken ct, bool bufferRecord = false)
        {
            // Flushing a stream-backed JSON writer also drains the FileStream. For a plain
            // append, stage one complete line at a time and let WriteAppendStreamAsync
            // flush the batch under the lease before reading the pending range.
            var line = bufferRecord ? new ArrayBufferWriter<byte>(512) : null;
            using var writer = line is null
                ? new Utf8JsonWriter(stream, JsonWriterOptions)
                : new Utf8JsonWriter(line, JsonWriterOptions);

            for (var i = 0; i < events.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                HighPerformanceJson.WriteTo(writer, events[i]);
                if (line is null)
                {
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                    await stream.WriteAsync(NewlineBytes, ct).ConfigureAwait(false);
                }
                else
                {
                    writer.Flush();
                    line.Write(NewlineBytes.Span);
                    await stream.WriteAsync(line.WrittenMemory, ct).ConfigureAwait(false);
                    line.Clear();
                }
                writer.Reset();
            }
        }

        /// <summary>
        /// Durability barrier: physically syncs any bytes written since the last fsync. The
        /// sink calls this from IStorageSink.FlushAsync, which EventPipeline awaits before
        /// committing the WAL — so committed events are always on physical disk, at one fsync
        /// per pipeline flush instead of one whole-file copy per batch.
        /// </summary>
        public async Task FlushAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                _fileSync.ThrowIfFailed();
                if (_pending is not null)
                    await SyncDirtyUnderGateAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private void AbandonFileUnderGate(Exception ex)
        {
            _fileSync.Fail(ex);
            ClearPendingRange();
            // A second appender can own later bytes. Never truncate the file to
            // this writer's previous checkpoint, even on an injected failure.
            var unconfirmed = _stream;
            _stream = null;
            try
            {
                unconfirmed?.Dispose();
            }
            catch (Exception closeError)
            {
                _logger.LogWarning(closeError, "Closing a failed JSONL handle for {Path} failed", _path);
            }
        }

        private void ClearPendingRange()
        {
            _pending?.Dispose();
            _pending = null;
        }

        // Caller holds _gate and there are bytes to sync.
        private async ValueTask SyncDirtyUnderGateAsync(CancellationToken ct)
        {
            // Serialize validation and the durability barrier with both in-place
            // and copy-and-replace writers. Waiting for the lease is cancellable.
            await using var lease = await JsonlSourceAppendLease.EnterAsync(_path, ct).ConfigureAwait(false);
            var stream = await PositionAtEndAsync().ConfigureAwait(false);
            try
            {
                _fsyncFault?.Invoke();
                var pending = _pending ?? throw new IOException("JSONL sync lost its pending range.");
                pending.Verify(stream.SafeFileHandle);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception ex)
            {
                AbandonFileUnderGate(ex);
                throw;
            }

            // Directory entries have a separate retryable barrier. Their failure
            // leaves the successfully synced file and its pending entries intact.
            _directorySyncFailed = true;
            SyncPendingDirectories();
            _directorySyncFailed = false;
            ClearPendingRange();
            Interlocked.Increment(ref _fsyncCount);
        }

        public async ValueTask DisposeAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await CloseStreamUnderGateAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    // Release fences on a failed file sync and close the handle
                    // even when the outstanding directory barrier threw.
                    await RetireStreamUnderGateAsync().ConfigureAwait(false);
                }
                finally
                {
                    ClearPendingRange();
                    _gate.Release();
                    _gate.Dispose();
                }
            }
        }
    }
}
