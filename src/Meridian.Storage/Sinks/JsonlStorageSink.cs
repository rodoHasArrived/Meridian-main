using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Meridian.Contracts.Integrity;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Meridian.Core.Monitoring;

namespace Meridian.Storage.Sinks;

/// <summary>
/// Configuration options for batched JSONL storage.
/// </summary>
public sealed class JsonlBatchOptions
{
    /// <summary>
    /// Number of events to buffer before writing to disk.
    /// Default is 1000 events.
    /// </summary>
    public int BatchSize { get; init; } = 1000;

    /// <summary>
    /// Maximum time between flushes.
    /// Default is 5 seconds.
    /// </summary>
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether batching is enabled. When disabled, writes occur immediately per event.
    /// Default is true.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// How appends reach the day file. <see cref="JsonlWriteMode.AppendStream"/> (default)
    /// keeps a persistent append-only handle per uncompressed file and fsyncs on the sink's flush barrier;
    /// <see cref="JsonlWriteMode.CopyOnWrite"/> preserves the previous whole-file
    /// copy-per-batch behaviour as a rollback path. Compressed files always use copy-on-write
    /// because a torn gzip member cannot be safely repaired in place.
    /// </summary>
    public JsonlWriteMode WriteMode { get; init; } = JsonlWriteMode.AppendStream;

    /// <summary>
    /// Default options with batching enabled.
    /// </summary>
    public static JsonlBatchOptions Default => new();

    /// <summary>
    /// Optimized for high throughput with larger batches.
    /// </summary>
    public static JsonlBatchOptions HighThroughput => new()
    {
        BatchSize = 5000,
        FlushInterval = TimeSpan.FromSeconds(10)
    };

    /// <summary>
    /// Optimized for low latency with smaller batches.
    /// </summary>
    public static JsonlBatchOptions LowLatency => new()
    {
        BatchSize = 100,
        FlushInterval = TimeSpan.FromSeconds(1)
    };

    /// <summary>
    /// Disable batching - write each event immediately.
    /// </summary>
    public static JsonlBatchOptions NoBatching => new()
    {
        Enabled = false
    };
}

/// <summary>
/// Append mechanism for JSONL day files.
/// </summary>
public enum JsonlWriteMode : byte
{
    /// <summary>Persistent append-only file handle; new bytes only, fsync on the flush barrier.</summary>
    AppendStream,

    /// <summary>Legacy whole-file copy through <c>AtomicFileWriter.AppendAsync</c> per batch.</summary>
    CopyOnWrite
}

/// <summary>
/// Buffered JSONL writer with per-path writers and configurable batch writes.
/// Supports both immediate and batched write modes for optimal performance.
/// </summary>
[StorageSink("jsonl", "JSONL Storage",
    Description = "Writes market events to newline-delimited JSON files (.jsonl / .jsonl.gz).",
    EnabledByDefault = true)]
public sealed partial class JsonlStorageSink : ICheckpointedStorageSink, IReclaimableStorageSink
{
    // Counted for failed writes to the JSONL files, whatever triggered them (size, periodic,
    // explicit or disposal flush, or an unbatched append). Cancellation during shutdown is not a
    // write failure and is not counted.
    private const string SinkLabel = "jsonl";

    /// <summary>Current value of <c>mdc_sink_write_failures_total{sink="jsonl"}</c>.</summary>
    internal static double WriteFailuresValue => StorageSinkMetrics.WriteFailures.WithLabels(SinkLabel).Value;

    private readonly StorageOptions _options;
    private readonly ResearchWorkingSetSealedPartitions _seals;
    private readonly IStoragePolicy _policy;
    private readonly JsonlBatchOptions _batchOptions;
    private readonly ILogger<JsonlStorageSink> _logger;
    private readonly MarketDataRetentionSweep? _retention;
    private readonly Timer? _flushTimer;
    private readonly Task? _retentionLoop;
    private readonly Task? _compressionLoop;
    private readonly JsonlSinkCheckpointFile? _checkpointFile;
    private readonly JsonlSinkFileRecord? _ownFiles;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task>? _compressClosedFiles;
    private readonly Dictionary<string, JsonlSinkCheckpointFile.RecoveredFile> _recoveryIdentities = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposalCts = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private int _disposed;

    // Using Lazy<WriterState> as the value type prevents a race in ConcurrentDictionary.GetOrAdd
    // where the factory can be called multiple times concurrently for the same key. Without Lazy,
    // the "losing" WriterState would open a FileStream that is never disposed (resource leak).
    // With Lazy (ExecutionAndPublication mode), only one WriterState is ever created per path.
    private readonly ConcurrentDictionary<string, Lazy<WriterState>> _writers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MarketEventBuffer> _buffers = new(StringComparer.OrdinalIgnoreCase);

    // Cached factory delegate — the Lazy<> wrapper ensures WriterState.Create is called at most once
    // per unique path even under concurrent access, while the cached delegate avoids closure allocation.
    private readonly Func<string, Lazy<WriterState>> _writerFactory;

    // Per-instance test seam: throws during checksum republication after a committed archive append.
    internal Action? ArchiveChecksumFault { get; init; }

    // Per-instance test seam: throws in place of a physical sync that the disk refused.
    internal Action? FsyncFault { get; init; }
    private readonly FileSyncStatus _fileSync = new();
    private readonly Func<string, MarketEventBuffer> _bufferFactory;

    // Test seam mirroring ParquetStorageSink's injectable atomic-write delegate: when set,
    // batched flushes route through this instead of the WriterState so tests can simulate
    // write failures without filesystem tricks.
    private readonly Func<string, IReadOnlyList<MarketEvent>, CancellationToken, Task>? _writeBatchOverride;

    // Metrics
    private long _eventsBuffered;
    private long _eventsWritten;
    private long _batchesWritten;
    private long _writeFailures;
    // Only an explicit FlushAsync reports a buffered failure to the caller.
    // Disposal retries it. A new batch or a different fault must surface.
    private volatile bool _bufferedSinceExplicitFlush;
    private (Type Type, string Message)? _reportedBatchFailure;

    /// <summary>
    /// Total events currently buffered across all paths.
    /// </summary>
    public long EventsBuffered => Interlocked.Read(ref _eventsBuffered);

    /// <summary>
    /// Total events written to disk.
    /// </summary>
    public long EventsWritten => Interlocked.Read(ref _eventsWritten);

    /// <summary>
    /// Total batches written to disk.
    /// </summary>
    public long BatchesWritten => Interlocked.Read(ref _batchesWritten);

    /// <summary>
    /// Gets the number of write attempts by this sink that failed (excluding cancellation).
    /// Each is also counted in <c>mdc_sink_write_failures_total{sink="jsonl"}</c>.
    /// </summary>
    public long WriteFailures => Interlocked.Read(ref _writeFailures);

    /// <summary>
    /// Gets whether sink-side batching is enabled.
    /// </summary>
    public bool IsBatchingEnabled => _batchOptions.Enabled;

    /// <summary>
    /// Gets the configured batch size threshold.
    /// </summary>
    public int BatchSize => _batchOptions.BatchSize;

    /// <summary>
    /// Gets the configured periodic flush interval for buffered batches.
    /// </summary>
    public TimeSpan FlushInterval => _batchOptions.FlushInterval;

    /// <summary>
    /// Creates a JsonlStorageSink with default options (no batching for backward compatibility).
    /// </summary>
    public JsonlStorageSink(StorageOptions options, IStoragePolicy policy, ILogger<JsonlStorageSink>? logger = null)
        : this(options, policy, JsonlBatchOptions.NoBatching, logger)
    {
    }

    internal JsonlStorageSink(
        StorageOptions options,
        IStoragePolicy policy,
        JsonlBatchOptions batchOptions,
        Func<string, IReadOnlyList<MarketEvent>, CancellationToken, Task> writeBatchAsync,
        ILogger<JsonlStorageSink>? logger = null)
        : this(options, policy, batchOptions, logger)
    {
        _writeBatchOverride = writeBatchAsync ?? throw new ArgumentNullException(nameof(writeBatchAsync));
    }

    /// <summary>
    /// Creates a JsonlStorageSink with configurable batch options.
    /// </summary>
    public JsonlStorageSink(StorageOptions options, IStoragePolicy policy, JsonlBatchOptions batchOptions, ILogger<JsonlStorageSink>? logger = null)
        : this(options, policy, batchOptions, logger, dispositionAssessor: null)
    {
    }

    /// <summary>Only a sink supplied with the host disposition assessor can enforce retention.</summary>
    public JsonlStorageSink(StorageOptions options, IStoragePolicy policy, JsonlBatchOptions batchOptions,
        ILogger<JsonlStorageSink>? logger, MarketDataDispositionAssessor? dispositionAssessor,
        string? checkpointPath = null, Func<IReadOnlyList<string>, CancellationToken, Task>? compressClosedFiles = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _seals = new(options);
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _batchOptions = batchOptions ?? throw new ArgumentNullException(nameof(batchOptions));
        _logger = logger ?? NullLogger<JsonlStorageSink>.Instance;
        if (options.RetentionDays is not null || options.MaxTotalBytes is not null)
        {
            if (dispositionAssessor is null)
                _logger.LogWarning("JSONL retention is inactive without the host disposition assessor. Files will be preserved");
            else
                _retention = new MarketDataRetentionSweep(options, dispositionAssessor, _logger);
        }

        // Cache factory delegates once to avoid closure allocation on every GetOrAdd call.
        // The Lazy wrapper ensures WriterState.Create (which opens a FileStream) is called
        // at most once per unique path, preventing file handle leaks under concurrent access.
        var compress = _options.Compress && !_options.CompressWhenClosed;
        var batchSize = _batchOptions.BatchSize;
        // A gzip member has no cheap, reliable in-place recovery point after a torn write.
        // Keep compressed day files behind the atomic replacement boundary so a crash cannot
        // strand later WAL replay members behind an unreadable member.
        var copyOnWrite = _batchOptions.WriteMode == JsonlWriteMode.CopyOnWrite || compress;
        _writerFactory = p => new Lazy<WriterState>(
            () => WriterState.Create(p, compress, copyOnWrite, _logger, ArchiveChecksumFault, FsyncFault, _fileSync),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _bufferFactory = _ => new MarketEventBuffer(batchSize);

        if (_batchOptions.Enabled)
        {
            // Offset the initial delay by the flush interval plus 2 seconds so this timer does
            // not fire simultaneously with EventPipeline's PeriodicFlushAsync (which also
            // defaults to 5 s). Concurrent flushes on the same _flushGate semaphore
            // cause periodic latency spikes; staggering the first fire eliminates this.
            var initialDelay = _batchOptions.FlushInterval + TimeSpan.FromSeconds(2);
            _flushTimer = new Timer(
                _ => _ = FlushAllBuffersSafelyAsync(),
                null,
                initialDelay,
                _batchOptions.FlushInterval);
        }

        if (_retention is not null)
            _retentionLoop = RunRetentionLoopAsync(_disposalCts.Token);

        if (checkpointPath is not null)
            _checkpointFile = new JsonlSinkCheckpointFile(checkpointPath);
        if (checkpointPath is not null && compressClosedFiles is not null && options is { Compress: true, CompressWhenClosed: true })
        {
            _ownFiles = new JsonlSinkFileRecord(Path.Combine(Path.GetDirectoryName(checkpointPath)!, "sink-files.json"));
            _compressClosedFiles = compressClosedFiles;
            _compressionLoop = RunCompressionLoopAsync(_disposalCts.Token);
        }
    }

    public async ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(JsonlStorageSink));

        // Once the durability barrier has failed, stop accepting more work into buffers
        // that cannot be acknowledged. A composite can still use its other destinations.
        _fileSync.ThrowIfFailed();
        EventSchemaValidator.Validate(evt);
        var path = _policy.GetPath(evt);

        if (!_batchOptions.Enabled)
        {
            // Immediate write mode (legacy behavior)
            await WriteEventImmediateAsync(path, evt, ct).ConfigureAwait(false);
            return;
        }

        // Batched write mode
        MarketEventBuffer buffer;
        do
        {
            buffer = _buffers.GetOrAdd(path, _bufferFactory);
        }
        while (!buffer.TryAdd(evt));
        _bufferedSinceExplicitFlush = true;
        Interlocked.Increment(ref _eventsBuffered);

        // Flush if buffer is full
        if (buffer.ShouldFlush(_batchOptions.BatchSize))
        {
            try
            {
                await FlushBufferUnderGateAsync(path, buffer, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The event is already buffered (and a failed flush restores its batch), so
                // this append has been accepted. Surfacing the flush failure here would tell
                // the caller the event was NOT accepted; the pipeline would then append it
                // again and the next successful flush would write it twice. The failure is
                // not lost: FlushAsync and the periodic flush retry the buffered batch and
                // report it.
                _logger.LogWarning(
                    ex,
                    "Size-triggered flush for {Path} failed after the event was buffered; the batch stays buffered for the next flush",
                    path);
            }
        }
    }

    // Size-triggered flushes must hold the same _flushGate as the periodic and disposal
    // flush paths. EventBuffer.DrainAll hands back its internal swap-buffer, which the next
    // DrainAll clears and reuses; without the gate a concurrent periodic/size flush could
    // clear the very list an in-flight WriteBatchAsync is still reading.
    private async Task FlushBufferUnderGateAsync(string path, MarketEventBuffer buffer, CancellationToken ct)
    {
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await FlushBufferAsync(path, buffer, ct).ConfigureAwait(false);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private void RecordWriteFailure()
    {
        Interlocked.Increment(ref _writeFailures);
        StorageSinkMetrics.WriteFailures.WithLabels(SinkLabel).Inc();
    }

    private async ValueTask WriteEventImmediateAsync(string path, MarketEvent evt, CancellationToken ct)
    {
        try
        {
            await using var lease = await _seals.EnterWriteAsync(ct).ConfigureAwait(false);
            var target = await _seals.WritablePathAsync(path, ct).ConfigureAwait(false);
            var writer = _writers.GetOrAdd(target, _writerFactory).Value;
            await writer.WriteEventAsync(evt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordWriteFailure();
            throw;
        }

        Interlocked.Increment(ref _eventsWritten);
    }

    private async Task FlushBufferAsync(string path, MarketEventBuffer buffer, CancellationToken ct)
    {
        var events = buffer.DrainAll();
        if (events.Count == 0)
            return;

        try
        {
            if (_writeBatchOverride is not null)
            {
                await _writeBatchOverride(path, events, ct).ConfigureAwait(false);
            }
            else
            {
                await using var lease = await _seals.EnterWriteAsync(ct).ConfigureAwait(false);
                var target = await _seals.WritablePathAsync(path, ct).ConfigureAwait(false);
                var writer = _writers.GetOrAdd(target, _writerFactory).Value;
                await writer.WriteBatchAsync(events, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // DrainAll hands back the buffer's internal swap list; restore before the next
            // drain (serialised by _flushGate) so a failed write never discards the batch.
            buffer.RestoreToFront(events);
            if (ex is not OperationCanceledException)
                RecordWriteFailure();
            _logger.LogError(ex, "Failed to flush {Count} buffered events to {Path}; events were restored for retry", events.Count, path);
            throw;
        }

        Interlocked.Add(ref _eventsWritten, events.Count);
        Interlocked.Add(ref _eventsBuffered, -events.Count);
        Interlocked.Increment(ref _batchesWritten);
        if (buffer.TryRetireWhenEmpty())
            _buffers.TryRemove(new KeyValuePair<string, MarketEventBuffer>(path, buffer));
    }

    private async Task FlushAllBuffersAsync(CancellationToken ct, bool explicitFlush = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || _disposalCts.IsCancellationRequested)
            return;

        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (explicitFlush)
                _bufferedSinceExplicitFlush = false;
            await FlushBufferedBatchesUnderGateAsync(ct).ConfigureAwait(false);
            _reportedBatchFailure = null;
        }
        catch (Exception ex) when (explicitFlush)
        {
            _reportedBatchFailure = (ex.GetType(), ex.Message);
            throw;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    // Caller must hold _flushGate before invoking this helper.
    private async Task FlushBufferedBatchesUnderGateAsync(CancellationToken ct)
    {
        var tasks = new List<Task>();
        foreach (var kvp in _buffers)
        {
            if (kvp.Value.Count > 0)
            {
                tasks.Add(FlushBufferAsync(kvp.Key, kvp.Value, ct));
            }
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    private async Task FlushAllBuffersSafelyAsync(CancellationToken ct = default)
    {
        try
        {
            await FlushAllBuffersAsync(_disposalCts.Token).ConfigureAwait(false);
            await CloseIdleWritersAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposalCts.IsCancellationRequested)
        {
            // Disposal in progress, stop flushing
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Periodic flush failed");
        }
    }

    // Rolled-over day files would otherwise hold their append handles forever, blocking
    // retention deletion on Windows. Handles idle for over two flush intervals are closed
    // (fsync-then-close); the WriterState transparently reopens on a late write.
    private async Task CloseIdleWritersAsync()
    {
        var idleThreshold = _batchOptions.FlushInterval * 2;
        foreach (var kv in _writers)
        {
            if (kv.Value.IsValueCreated)
                await kv.Value.Value.CloseIfIdleAsync(idleThreshold).ConfigureAwait(false);
        }
    }

    // Await each sweep and drain it on shutdown. An async timer callback could overlap the next
    // sweep or delete files after the owning sink has been disposed.
    // Compresses files whose period has closed. The first pass runs shortly after startup so a host
    // that is stopped every night still compresses the previous day.
    private async Task RunCompressionLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromMinutes(5);
        while (true)
        {
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                await CompressOwnClosedFilesAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Compressing closed JSONL files failed; they stay readable as plain files and are retried");
            }

            delay = TimeSpan.FromHours(1);
        }
    }

    /// <summary>
    /// Offers for compression the files this sink wrote, in this run or an earlier one. Other files under
    /// the root are left alone: their writers may not know about archives and would start a second,
    /// conflicting plain file. Historical bars are left alone for that reason even when this sink wrote them.
    /// </summary>
    internal async Task CompressOwnClosedFilesAsync(CancellationToken ct)
    {
        if (_ownFiles is null)
            return;
        var files = (await _ownFiles.ReadPlainAsync(ct).ConfigureAwait(false))
            .Where(static file => !file.Contains(nameof(MarketEventType.HistoricalBar), StringComparison.Ordinal))
            .ToArray();
        // An empty selection means "everything" to the compressor.
        if (files.Length > 0)
            await _compressClosedFiles!(files, ct).ConfigureAwait(false);
    }

    private async Task RecordOwnFilesAsync(CancellationToken ct)
    {
        if (_ownFiles is null)
            return;
        try
        {
            await _ownFiles.AddAsync(_writers.Where(static writer => writer.Value.IsValueCreated && writer.Value.Value.WrittenLength > 0)
                .Select(static writer => Path.GetFullPath(writer.Key)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not record which JSONL files this sink wrote; they stay uncompressed until a later flush records them");
        }
    }

    /// <inheritdoc />
    public SinkCheckpoint CaptureCheckpoint()
    {
        var lengths = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (path, writer) in _writers)
        {
            if (writer.IsValueCreated && writer.Value.WrittenLength is > 0 and var length)
                lengths[Path.GetFullPath(path)] = length;
        }

        return new SinkCheckpoint(lengths);
    }

    /// <inheritdoc />
    public Task SaveCheckpointAsync(SinkCheckpoint checkpoint, CancellationToken ct = default) =>
        // A composite may have delivered elsewhere. Do not move our own recovery
        // boundary past bytes that this sink could not confirm.
        _fileSync.Failed ? Task.CompletedTask : _checkpointFile?.SaveAsync(checkpoint, ct) ?? Task.CompletedTask;

    /// <inheritdoc />
    public async ValueTask<bool> HoldsSinceCheckpointAsync(
        MarketEvent evt, Func<MarketEvent, string?> identity, CancellationToken ct = default)
    {
        if (_checkpointFile is null || identity(evt) is not { } key)
            return false;

        // The writer is looked up by the same spelling the append path uses; a second writer for one
        // file would keep its own position and overwrite the first one's bytes.
        var target = await _seals.WritablePathAsync(_policy.GetPath(evt), ct).ConfigureAwait(false);
        _fileSync.ThrowIfFailed();
        _recoveryIdentities.TryGetValue(target, out var cached);
        var ownEnd = cached is not null && _writers.TryGetValue(target, out var writer) && writer.IsValueCreated
            ? writer.Value.ContiguousEndSince(cached.Length) : 0;
        var stored = await _checkpointFile.ReadIdentitiesAsync(
            Path.GetFullPath(target), identity, cached, key, ownEnd, ct).ConfigureAwait(false);
        if (stored is null)
        {
            _recoveryIdentities.Remove(target);
            return false;
        }
        _recoveryIdentities[target] = stored;
        if (!stored.Identities.Contains(key))
            return false;

        // Archives are published durably. Plain bytes can still be in the OS
        // cache and their directory entries can be outstanding after a crash.
        if (!stored.Compressed)
        {
            await _writers.GetOrAdd(target, _writerFactory).Value
                .RequireFsyncAsync(stored, _options.RootPath, ct).ConfigureAwait(false);
        }
        return true;
    }

    /// <inheritdoc />
    public void EndRecovery() => _recoveryIdentities.Clear();

    private async Task RunRetentionLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await RunRetentionCleanupAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Periodic retention cleanup failed");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    internal Task RunRetentionCleanupAsync(CancellationToken ct = default) =>
        _retention?.RunWriterAsync(ct) ?? Task.CompletedTask;

    public async Task FlushAsync(CancellationToken ct = default)
    {
        _fileSync.ThrowIfFailed();
        // First flush all buffers (if batching enabled)
        if (_batchOptions.Enabled)
        {
            await FlushAllBuffersAsync(ct, explicitFlush: true).ConfigureAwait(false);
        }

        // Then flush all writers to disk (only those that have been realized)
        foreach (var kv in _writers)
        {
            if (kv.Value.IsValueCreated)
                await kv.Value.Value.FlushAsync(ct).ConfigureAwait(false);
        }
        await RecordOwnFilesAsync(ct).ConfigureAwait(false);
        await CloseIdleWritersAsync().ConfigureAwait(false);
        _fileSync.ThrowIfFailed();
    }

    /// <inheritdoc />
    public async Task<bool> ReclaimUnflushedAsync(
        Func<MarketEvent, CancellationToken, Task> takeOver, CancellationToken ct = default)
    {
        // The gate keeps the periodic flush from writing an event while it changes hands.
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var (path, buffer) in _buffers)
            {
                var events = buffer.DrainAll();
                var taken = 0;
                try
                {
                    for (; taken < events.Count; taken++)
                        await takeOver(events[taken], ct).ConfigureAwait(false);
                }
                catch
                {
                    buffer.RestoreToFront(events.Skip(taken).ToArray());
                    throw;
                }
                finally
                {
                    Interlocked.Add(ref _eventsBuffered, -taken);
                }

                if (buffer.TryRetireWhenEmpty())
                    _buffers.TryRemove(new KeyValuePair<string, MarketEventBuffer>(path, buffer));
            }
        }
        finally
        {
            _flushGate.Release();
        }

        // A failed write is cut back out of its file, so what left the buffer is in the file whole.
        // Whether it survives a power loss depends on this last step.
        try
        {
            if (_fileSync.Failed)
                return false;

            var confirmed = true;
            foreach (var writer in _writers.Values)
            {
                if (!writer.IsValueCreated)
                    continue;
                confirmed &= !writer.Value.LastDirectorySyncFailed;
                await writer.Value.FlushAsync(ct).ConfigureAwait(false);
            }

            return confirmed && !_fileSync.Failed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "JSONL events already written could not be confirmed on disk; they stay recorded for redelivery");
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // 1. Signal disposal to timer callbacks
        _disposalCts.Cancel();

        // 2. Dispose timers first — waits for any in-flight callback to complete
        if (_flushTimer != null)
        {
            await _flushTimer.DisposeAsync().ConfigureAwait(false);
        }

        if (_retentionLoop != null)
        {
            await _retentionLoop.ConfigureAwait(false);
        }

        if (_compressionLoop != null)
        {
            await _compressionLoop.ConfigureAwait(false);
        }

        Exception? firstError = null;
        // 3. Final flush — guaranteed no concurrent timer flushes after timer disposal
        if (_batchOptions.Enabled)
        {
            try
            {
                // Wait for the gate without a timeout: once _disposed is set and the timers are
                // disposed, AppendAsync throws so no new flush can start — the gate is only ever
                // held by an in-flight flush that will complete. Waiting unbounded (as
                // WriterState.DisposeAsync already does) guarantees the final flush runs instead of
                // timing out and then clearing _buffers with still-unwritten events. Release lives
                // in the inner finally so a semaphore that was never acquired is never released.
                await _flushGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await FlushBufferedBatchesUnderGateAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    _flushGate.Release();
                }
            }
            catch (Exception ex)
            {
                // Retrying an already reported failure (for example a
                // truncated archive) must not mask the caller's exception.
                if (_bufferedSinceExplicitFlush || _reportedBatchFailure != (ex.GetType(), ex.Message))
                    firstError = ex;
                _logger.LogWarning(ex, "Final buffer flush during disposal failed");
            }
        }

        // Release every writer even if the first physical sync failure occurs at shutdown.
        foreach (var kv in _writers)
        {
            if (!kv.Value.IsValueCreated)
                continue;
            try
            {
                await kv.Value.Value.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                firstError ??= ex;
            }
        }

        _writers.Clear();
        _buffers.Clear();

        // 5. Dispose remaining resources
        _flushGate.Dispose();
        _disposalCts.Dispose();
        if (firstError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
    }

    /// <summary>
    /// Returns a diagnostics snapshot for buffered JSONL persistence.
    /// </summary>
    public JsonlStorageSinkStatistics GetStatistics()
    {
        long fsyncCount = 0;
        var openHandles = 0;
        foreach (var kv in _writers)
        {
            if (!kv.Value.IsValueCreated)
                continue;
            fsyncCount += kv.Value.Value.FsyncCount;
            if (kv.Value.Value.HasOpenHandle)
                openHandles++;
        }

        return new JsonlStorageSinkStatistics(
            IsBatchingEnabled: IsBatchingEnabled,
            BatchSize: BatchSize,
            FlushInterval: FlushInterval,
            EventsBuffered: EventsBuffered,
            EventsWritten: EventsWritten,
            BatchesWritten: BatchesWritten,
            WriterCount: _writers.Count,
            BufferCount: _buffers.Count,
            Timestamp: DateTimeOffset.UtcNow,
            FsyncCount: fsyncCount,
            OpenWriterHandles: openHandles);
    }
}

public sealed record JsonlStorageSinkStatistics(
    bool IsBatchingEnabled,
    int BatchSize,
    TimeSpan FlushInterval,
    long EventsBuffered,
    long EventsWritten,
    long BatchesWritten,
    int WriterCount,
    int BufferCount,
    DateTimeOffset Timestamp,
    long FsyncCount = 0,
    int OpenWriterHandles = 0);
