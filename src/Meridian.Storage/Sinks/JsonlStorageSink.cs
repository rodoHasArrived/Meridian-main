using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Meridian.Contracts.Integrity;
using Meridian.Core.Serialization;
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
public sealed class JsonlStorageSink : ICheckpointedStorageSink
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
    private readonly Dictionary<string, HashSet<string>> _recoveryIdentities = new(StringComparer.Ordinal);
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
            () => WriterState.Create(p, compress, copyOnWrite, _logger, ArchiveChecksumFault),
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

    private async Task FlushAllBuffersAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || _disposalCts.IsCancellationRequested)
            return;

        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await FlushBufferedBatchesUnderGateAsync(ct).ConfigureAwait(false);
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
        _checkpointFile?.SaveAsync(checkpoint, ct) ?? Task.CompletedTask;

    /// <inheritdoc />
    public async ValueTask<bool> HoldsSinceCheckpointAsync(
        MarketEvent evt, Func<MarketEvent, string?> identity, CancellationToken ct = default)
    {
        if (_checkpointFile is null || identity(evt) is not { } key)
            return false;

        // The writer is looked up by the same spelling the append path uses; a second writer for one
        // file would keep its own position and overwrite the first one's bytes.
        var target = await _seals.WritablePathAsync(_policy.GetPath(evt), ct).ConfigureAwait(false);
        if (!_recoveryIdentities.TryGetValue(target, out var stored))
        {
            stored = await _checkpointFile.ReadIdentitiesAsync(Path.GetFullPath(target), identity, ct).ConfigureAwait(false);
            _recoveryIdentities[target] = stored;
        }

        if (!stored.Contains(key))
            return false;

        // The crash may have left these bytes only in the operating system's cache. Recovery is about
        // to acknowledge them, so the next flush has to force the file to disk.
        await _writers.GetOrAdd(target, _writerFactory).Value.RequireFsyncAsync(ct).ConfigureAwait(false);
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
        // First flush all buffers (if batching enabled)
        if (_batchOptions.Enabled)
        {
            await FlushAllBuffersAsync(ct).ConfigureAwait(false);
        }

        // Then flush all writers to disk (only those that have been realized)
        foreach (var kv in _writers)
        {
            if (kv.Value.IsValueCreated)
                await kv.Value.Value.FlushAsync(ct).ConfigureAwait(false);
        }
        await RecordOwnFilesAsync(ct).ConfigureAwait(false);
        await CloseIdleWritersAsync().ConfigureAwait(false);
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
                _logger.LogWarning(ex, "Final buffer flush during disposal failed");
            }
        }

        // 4. Dispose all writers (only those that have been realized)
        foreach (var kv in _writers)
        {
            if (kv.Value.IsValueCreated)
                await kv.Value.Value.DisposeAsync().ConfigureAwait(false);
        }

        _writers.Clear();
        _buffers.Clear();

        // 5. Dispose remaining resources
        _flushGate.Dispose();
        _disposalCts.Dispose();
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
        private bool _dirtySinceFsync;
        // Directories whose entries are not yet durable: the day file's own directory when this
        // writer created the file, plus the parent of every directory created for it. Fsynced
        // with the file at the next durability barrier, then cleared. Guarded by _gate.
        private List<string>? _pendingDirectorySyncs;
        private bool _compressedFileValidated;
        private long _fsyncCount;
        private DateTimeOffset _lastWriteUtc;

        private readonly ILogger _logger;
        private readonly Action? _archiveChecksumFault;

        private WriterState(
            string path, bool compressed, bool copyOnWrite, ILogger logger, Action? archiveChecksumFault,
            List<string>? pendingDirectorySyncs)
        {
            _pendingDirectorySyncs = pendingDirectorySyncs;
            _path = path;
            _compressed = compressed;
            _copyOnWrite = copyOnWrite;
            _logger = logger;
            _archiveChecksumFault = archiveChecksumFault;
        }

        public static WriterState Create(string path, bool compress, bool copyOnWrite, ILogger logger, Action? archiveChecksumFault)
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
            return new WriterState(path, compress, copyOnWrite, logger, archiveChecksumFault, pendingDirectorySyncs);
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

        /// <summary>Makes the next flush fsync the plain file although this process has not written to it.</summary>
        public async Task RequireFsyncAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Archives are replaced atomically and are already on disk.
                if (!_copyOnWrite && File.Exists(_path))
                    await WriteAppendStreamAsync(static _ => Task.CompletedTask, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public bool HasOpenHandle => _stream is not null;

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

            if (_dirtySinceFsync)
            {
                _stream.Flush(flushToDisk: true);
                SyncPendingDirectories();
                _dirtySinceFsync = false;
                Interlocked.Increment(ref _fsyncCount);
            }

            await _stream.DisposeAsync().ConfigureAwait(false);
            _stream = null;
            ReleaseWriteLeases();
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
        private async Task WriteAppendStreamAsync(Func<Stream, Task> write, CancellationToken ct)
        {
            if (_stream is null)
            {
                _fenceLease ??= await JsonlWriteFence.EnterWriteAsync(_path, ct).ConfigureAwait(false);
                try
                {
                    // Waits out a compression of this source in another process; the archive check
                    // below then sees its outcome, so a late write never recreates a compressed source.
                    _writerLock ??= await JsonlWriterLock.AcquireSharedAsync(_path, WriterLockTimeout, ct).ConfigureAwait(false);
                    if (await TryAppendToPublishedArchiveAsync(write, ct).ConfigureAwait(false))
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
            var stream = await PositionAtEndAsync().ConfigureAwait(false);
            var startPosition = stream.Position;
            try
            {
                await write(stream).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                _dirtySinceFsync = true;
                Interlocked.Exchange(ref _writtenLength, stream.Position);
                _lastWriteUtc = DateTimeOffset.UtcNow;
            }
            catch
            {
                stream.SetLength(startPosition);
                stream.Position = startPosition;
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
                if (_stream is { } open)
                {
                    var published = new FileInfo(_path);
                    if (published.Exists && published.Length == open.Length)
                    {
                        if (open.Position != open.Length)
                        {
                            JsonlAppendWriter.RepairTornTail(open);
                            open.Position = open.Length;
                        }

                        return open;
                    }

                    await open.DisposeAsync().ConfigureAwait(false);
                    _stream = null;
                }

                return EnsureStream();
            }
            catch
            {
                if (_stream is null)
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

            RequireReadableGzip(_path);
            _compressedFileValidated = true;
        }

        private static void RequireReadableGzip(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            var buffer = new byte[64 * 1024];
            while (gzip.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        }

        // Caller holds this path's write fence. Maintenance compression publishes x.jsonl.gz and
        // deletes x.jsonl; a later write to the same plain path must extend that archive with a
        // gzip member rather than recreate x.jsonl beside it, which replay would reject as two
        // conflicting representations of one archive. Returns false when no archive applies.
        // Copy-on-write costs O(archive size) per call; that is acceptable only because scheduled
        // compression selects closed partition periods, so this path serves rare late writes.
        // Bounded by the copy of one archive plus a competing appender's; a holder wedged longer
        // than this is a storage fault to surface, not contention to wait out.
        private static readonly TimeSpan ArchiveAppendLockTimeout = TimeSpan.FromMinutes(5);

        private async Task<bool> TryAppendToPublishedArchiveAsync(Func<Stream, Task> writePlain, CancellationToken ct)
        {
            var archive = _path + ".gz";
            if (_compressed || !File.Exists(archive))
                return false;

            // Another sink instance, in this process or another sharing the data root, may be
            // appending to the same archive; serialize the whole read-copy-replace (the in-process
            // fence, then the OS lock) and re-check, since that appender may have changed the state.
            using var appendLease = await JsonlWriteFence.EnterArchiveAppendAsync(archive, ct).ConfigureAwait(false);
            await using var processLease = await ArchiveAppendLock.AcquireAsync(archive, ArchiveAppendLockTimeout, ct).ConfigureAwait(false);
            if (!File.Exists(archive))
                return false;
            // A crash between gzip publication and source deletion leaves both complete, equal
            // representations. Appending to the plain one would make the pair unequal and block
            // replay, so finish that interrupted cleanup first and extend the archive instead.
            if (File.Exists(_path) && !await JsonlArchiveFiles.TryRetireEqualSourceAsync(_path, ct).ConfigureAwait(false))
                return false;

            RequireReadableGzip(archive);
            // Retire the archive's checksum before changing its bytes and publish a fresh one
            // after: a crash in between loses coverage rather than reporting false corruption.
            var sidecar = archive + ".sha256";
            await RequireRetainedChecksumAsync(archive, sidecar, ct).ConfigureAwait(false);
            if (File.Exists(sidecar))
                File.Delete(sidecar);
            await AtomicFileWriter.AppendAsync(archive, async stream =>
            {
                await using var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
                await writePlain(gzip).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            _lastWriteUtc = DateTimeOffset.UtcNow;
            // The member is committed: from here nothing may report failure, or the caller would
            // retry (or the WAL would replay) and append the same events again. The checksum is
            // published whether or not one existed before: an archive whose compression was
            // interrupted before its sidecar was written must not stay uncovered on every append.
            await RepublishArchiveChecksumAsync(archive, sidecar).ConfigureAwait(false);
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
            await using var processLease = await ArchiveAppendLock.AcquireAsync(_path, ArchiveAppendLockTimeout, ct).ConfigureAwait(false);
            var sidecar = _path + ".sha256";
            await RequireRetainedChecksumAsync(_path, sidecar, ct).ConfigureAwait(false);
            if (File.Exists(sidecar))
                File.Delete(sidecar);
            await AtomicFileWriter.AppendAsync(_path, write, ct).ConfigureAwait(false);
            // Committed: as for a published archive, nothing after this may report failure.
            await RepublishArchiveChecksumAsync(_path, sidecar).ConfigureAwait(false);
        }

        // Caller holds the archive lock. An archive that lost a complete trailing gzip member still
        // decompresses, so readability alone cannot prove it holds every committed event; its retained
        // checksum can. Retiring a mismatched sidecar and republishing one over the shortened archive
        // would conceal that loss for good, so the append is refused and the evidence left in place.
        private static async Task RequireRetainedChecksumAsync(string archive, string sidecar, CancellationToken ct)
        {
            if (!File.Exists(sidecar))
                return;
            // Sidecars are written in sha256sum format ("{checksum}  {filename}").
            var expected = (await File.ReadAllTextAsync(sidecar, ct).ConfigureAwait(false)).Split(' ', 2)[0].Trim();
            string actual;
            await using (var archiveStream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                actual = await Sha256Digest.ComputeAsync(archiveStream, ct).ConfigureAwait(false);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Refusing to append to {archive}: it no longer matches its retained checksum and may have lost committed events.");
        }

        // Best effort and uncancellable. On failure the sidecar stays retired, so health checks
        // report IssueType.MissingChecksum for the archive rather than corruption of committed bytes.
        private async Task RepublishArchiveChecksumAsync(string archive, string sidecar)
        {
            try
            {
                _archiveChecksumFault?.Invoke();
                await using var archiveStream = File.OpenRead(archive);
                var checksum = await Sha256Digest.ComputeAsync(archiveStream, CancellationToken.None).ConfigureAwait(false);
                await AtomicFileWriter.WriteAsync(sidecar, $"{checksum}  {Path.GetFileName(archive)}", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Appended to compressed archive {ArchivePath} but could not republish its checksum; it is left without a checksum sidecar",
                    archive);
            }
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

            await WriteEventsToTargetStreamAsync(stream, events, ct).ConfigureAwait(false);
        }

        private static async Task WriteEventToTargetStreamAsync(Stream stream, MarketEvent evt, CancellationToken ct)
        {
            using var writer = new Utf8JsonWriter(stream, JsonWriterOptions);
            HighPerformanceJson.WriteTo(writer, evt);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            await stream.WriteAsync(NewlineBytes, ct).ConfigureAwait(false);
        }

        private static async Task WriteEventsToTargetStreamAsync(Stream stream, IReadOnlyList<MarketEvent> events, CancellationToken ct)
        {
            using var writer = new Utf8JsonWriter(stream, JsonWriterOptions);

            for (var i = 0; i < events.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                HighPerformanceJson.WriteTo(writer, events[i]);
                await writer.FlushAsync(ct).ConfigureAwait(false);
                await stream.WriteAsync(NewlineBytes, ct).ConfigureAwait(false);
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
                if (_stream is not null && _dirtySinceFsync)
                {
                    _stream.Flush(flushToDisk: true);
                    SyncPendingDirectories();
                    _dirtySinceFsync = false;
                    Interlocked.Increment(ref _fsyncCount);
                }
            }
            finally
            {
                _gate.Release();
            }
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
                _gate.Release();
                _gate.Dispose();
            }
        }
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
