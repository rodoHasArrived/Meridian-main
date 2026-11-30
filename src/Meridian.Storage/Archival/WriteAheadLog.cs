using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading;
using Meridian.Core.IO;
using Meridian.Core.Logging;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Prometheus;
using Serilog;

namespace Meridian.Storage.Archival;

/// <summary>
/// Write-Ahead Log (WAL) for durable, crash-safe storage operations.
/// All market events are first written to the WAL before being committed to primary storage.
/// </summary>
public sealed class WriteAheadLog : IAsyncDisposable
{
    /// <summary>
    /// Name of the lock file that marks a WAL directory as owned by one live instance. Its
    /// extension is not <c>.wal</c>, so segment listings, recovery and retention never see it.
    /// </summary>
    public const string OwnerLockFileName = ".owner.lock";

    private readonly ILogger _log = LoggingSetup.ForContext<WriteAheadLog>();
    private readonly string _walDirectory;
    private readonly WalOptions _options;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _truncateLock = new(1, 1);

    // Prometheus counters for WAL recovery observability (2.3)
    private static readonly Counter WalRecoveryEventsTotal = Metrics.CreateCounter(
        "mdc_wal_recovery_events_total",
        "Total number of valid events recovered from WAL on startup");

    private static readonly Counter WalRecoveryCorruptedTotal = Metrics.CreateCounter(
        "mdc_wal_recovery_corrupted_records_total",
        "Total number of corrupted WAL records encountered during recovery");

    private static readonly Gauge WalRecoveryDurationSeconds = Metrics.CreateGauge(
        "mdc_wal_recovery_duration_seconds",
        "Duration of the most recent WAL recovery pass in seconds");

    private FileStream? _currentWalFile;
    private StreamWriter? _currentWriter;
    private string? _currentWalPath;
    private string? _lastRecoveredWalPath;
    private long _currentSequence;
    private long _currentFileSize;
    private DateTime _currentFileCreationTime;
    private int _uncommittedRecords;
    private DateTime _lastFlushTime = DateTime.UtcNow;
    private bool _disposed;
    private CancellationTokenSource? _flushLoopCts;
    private Task? _flushLoopTask;
    // A write or flush on the active segment failed. The handle may have dropped buffered
    // records or left a torn tail, so it is never written again: the next write-path call
    // abandons it, opens a fresh segment, and rewrites every record not yet confirmed flushed.
    // Guarded by _writeLock.
    private Exception? _segmentFault;
    // Records written since the last successful flush, retained so a faulted segment can be
    // rebuilt without losing records whose sequences were already handed to callers.
    // Guarded by _writeLock.
    private readonly List<WalRecord> _unflushedRecords = new();
    private readonly bool _walDirectoryCreated;
    private bool _walDirectoryParentSynced;
    private long _corruptedRecordCount;
    private long _skippedRecordCount;

    // Exclusive handle on OwnerLockFileName, held from the first InitializeAsync/RepairAsync
    // until dispose. Recovery, rotation and truncation all assume no other instance writes or
    // deletes segments in this directory; without it, a second instance treats the live segment
    // as closed and archives it away. A crashed holder releases when the OS closes its handles.
    private FileStream? _ownerLock;
    private readonly object _ownerLockGate = new();

    // WAL file header constants
    private const string LegacyWalMagic = "MDCWAL01";
    private const string WalMagic = "MDCWAL02";
    private const int WalVersion = WalChecksum.CurrentVersion;

    private static int _checksumPathWarmed;

    public WriteAheadLog(string walDirectory, WalOptions? options = null)
    {
        _walDirectory = walDirectory;
        _options = options ?? new WalOptions();
        _walDirectoryCreated = !Directory.Exists(_walDirectory);
        // Not locked here: a host may compose a WAL it never initializes (for example the UI
        // host's pipeline graph). Ownership is taken by InitializeAsync and RepairAsync.
        Directory.CreateDirectory(_walDirectory);
        WarmChecksumPath();
    }

    /// <summary>
    /// Gets the number of valid events recovered during the last initialization.
    /// </summary>
    public long LastRecoveryEventCount { get; private set; }

    /// <summary>
    /// Gets the duration of the last recovery in milliseconds.
    /// </summary>
    public double LastRecoveryDurationMs { get; private set; }

    /// <summary>
    /// Gets the total number of corrupted records encountered across all reads and recoveries.
    /// </summary>
    public long CorruptedRecordCount => Interlocked.Read(ref _corruptedRecordCount);

    /// <summary>
    /// Gets the total number of records skipped due to corruption across all reads and recoveries.
    /// </summary>
    public long SkippedRecordCount => Interlocked.Read(ref _skippedRecordCount);

    /// <summary>
    /// Gets the configured corruption response mode so replay consumers can apply the same
    /// policy to records whose checksum validates but whose payload cannot be deserialized.
    /// </summary>
    public WalCorruptionMode CorruptionMode => _options.CorruptionMode;

    /// <summary>
    /// Records a checksum-valid record whose payload a replay consumer could not deserialize,
    /// applying the same corruption counters and Alert-mode signal as record-level corruption
    /// so semantic payload failures are never dropped without a monitoring signal.
    /// Callers enforcing <see cref="WalCorruptionMode.Halt"/> should report with
    /// <paramref name="recordSkip"/> set to <see langword="false"/> before throwing, so the
    /// corruption is counted without claiming the record was skipped.
    /// </summary>
    public void ReportUnreadablePayload(bool recordSkip = true)
    {
        Interlocked.Increment(ref _corruptedRecordCount);
        if (recordSkip)
            Interlocked.Increment(ref _skippedRecordCount);

        // Keep metric-based alerting in step with the Alert-mode event: semantic payload
        // corruption counts toward the same Prometheus series as record-level corruption.
        // Monotonicity with InitializeAsync's IncTo is preserved — the instance counter
        // incremented above feeds any later IncTo, which only ever raises the metric.
        WalRecoveryCorruptedTotal.Inc();

        if (_options.CorruptionMode == WalCorruptionMode.Alert)
        {
            try
            { CorruptionDetected?.Invoke(1); }
            catch (Exception ex)
            {
                _log.Error(ex, "Exception in CorruptionDetected event handler; ignoring to continue recovery");
            }
        }
    }

    /// <summary>
    /// Raised when a corrupted WAL record is detected during recovery, provided
    /// <see cref="WalOptions.CorruptionMode"/> is <see cref="WalCorruptionMode.Alert"/>.
    /// The argument is the number of corrupted records found in the current recovery pass.
    /// Subscribe to this event to forward alerts to your monitoring infrastructure.
    /// </summary>
    public event Action<long>? CorruptionDetected;

    /// <summary>The directory this instance owns.</summary>
    public string WalDirectory => _walDirectory;

    /// <summary>
    /// Initialize the WAL, recovering any uncommitted transactions.
    /// </summary>
    /// <exception cref="WalDirectoryInUseException">Another live instance owns the directory.</exception>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        AcquireOwnership();
        _log.Information("Initializing WAL in {WalDirectory}", _walDirectory);

        if (!string.IsNullOrWhiteSpace(_options.LegacySegmentDirectory))
        {
            await AdoptLegacySegmentsAsync(_options.LegacySegmentDirectory, ct).ConfigureAwait(false);
        }

        var recoveryStopwatch = System.Diagnostics.Stopwatch.StartNew();
        long totalRecoveredEvents = 0;

        // Find and recover any existing WAL files
        // Ordinal, like every other segment listing: a culture-aware sort can order segment
        // names differently on another host and replay records out of sequence.
        var walFiles = Directory.GetFiles(_walDirectory, "*.wal")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        if (walFiles.Count > 0)
        {
            _log.Information("Found {Count} existing WAL files, recovering...", walFiles.Count);
            foreach (var walFile in walFiles)
            {
                totalRecoveredEvents += await RecoverWalFileAsync(walFile, ct);
            }
            // Track the last file that was open at crash time; RepairAsync must not
            // rewrite it in-place because it may still be partially open / active.
            _lastRecoveredWalPath = walFiles[walFiles.Count - 1];
        }

        recoveryStopwatch.Stop();
        LastRecoveryEventCount = totalRecoveredEvents;
        LastRecoveryDurationMs = recoveryStopwatch.Elapsed.TotalMilliseconds;

        var totalCorrupted = CorruptedRecordCount;

        // Emit Prometheus recovery metrics (2.3). This series is the scan tally — every
        // checksum-valid record found — and every WAL consumer gets it, including the ones
        // that replay records themselves without going through EventPipeline. It deliberately
        // does not claim durable replay: a record counted here can still fail payload
        // deserialization and be dropped as corruption during replay. Consumers that replay
        // report what actually reached storage through mdc_wal_replayed_events_total, which is
        // a separate series precisely because this one cannot answer that question.
        WalRecoveryEventsTotal.IncTo(totalRecoveredEvents);
        WalRecoveryCorruptedTotal.IncTo(totalCorrupted);
        WalRecoveryDurationSeconds.Set(recoveryStopwatch.Elapsed.TotalSeconds);

        if (totalRecoveredEvents > 0 || totalCorrupted > 0)
        {
            _log.Information(
                "WAL recovery complete: {RecoveredCount} valid events, {CorruptedCount} corrupted records, {DurationMs:F1}ms elapsed",
                totalRecoveredEvents,
                totalCorrupted,
                LastRecoveryDurationMs);
        }

        // Get the highest sequence number
        _currentSequence = await GetLastSequenceNumberAsync(ct);

        // Start a new WAL file
        await StartNewWalFileAsync(ct);
        StartDelayedFlushLoop();

        _log.Information("WAL initialized, current sequence: {Sequence}", _currentSequence);
    }

    /// <summary>
    /// Append a record to the WAL.
    /// </summary>
    public Task<WalRecord> AppendAsync<T>(T data, string recordType, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordType);
        ct.ThrowIfCancellationRequested();

        var payload = data is MarketEvent marketEvent
            ? JsonSerializer.Serialize(marketEvent, MarketDataJsonContext.Default.MarketEvent)
            : JsonSerializer.Serialize(data, MarketDataJsonContext.HighPerformanceOptions);
        return AppendSerializedPayloadAsync(payload, recordType, ct);
    }

    private async Task<WalRecord> AppendSerializedPayloadAsync(string payload, string recordType, CancellationToken ct)
    {
        // Records are stored one per line as pipe-separated fields; the record type is a middle
        // field and the payload the last. A separator or line break there would be written but
        // could never be parsed back on recovery, so refuse it before it is acknowledged.
        if (recordType.AsSpan().IndexOfAny('|', '\r', '\n') >= 0)
        {
            throw new ArgumentException("A WAL record type cannot contain '|' or a line break.", nameof(recordType));
        }

        if (payload.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("A WAL payload cannot contain a raw line break.", nameof(payload));
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RecoverFaultedSegmentAsync(ct).ConfigureAwait(false);

            // Check if we need to rotate the WAL file
            if (ShouldRotate())
            {
                await RotateWalFileAsync(ct).ConfigureAwait(false);
            }

            var sequence = ++_currentSequence;
            var timestamp = DateTime.UtcNow;

            // Create record with checksum
            var record = new WalRecord
            {
                Sequence = sequence,
                Timestamp = timestamp,
                RecordType = recordType,
                Payload = payload,
                Checksum = ComputeChecksum(sequence, timestamp, recordType, payload)
            };

            // Write to WAL
            await WriteRecordAsync(record, ct).ConfigureAwait(false);

            _uncommittedRecords++;

            // Check if we should flush (use internal method since we already hold _writeLock)
            if (_options.SyncMode == WalSyncMode.EveryWrite ||
                (_options.SyncMode == WalSyncMode.BatchedSync && _uncommittedRecords >= _options.SyncBatchSize) ||
                (DateTime.UtcNow - _lastFlushTime) >= _options.MaxFlushDelay)
            {
                try
                {
                    await FlushInternalAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    // The caller is told this append failed and will retry it, so it must not
                    // also be carried into the segment rebuild. Earlier unflushed records were
                    // acknowledged to their callers and stay retained.
                    if (_unflushedRecords.Count > 0 && ReferenceEquals(_unflushedRecords[^1], record))
                        _unflushedRecords.RemoveAt(_unflushedRecords.Count - 1);
                    throw;
                }
            }

            return record;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Commit a batch of records, marking them as successfully persisted.
    /// </summary>
    public async Task CommitAsync(long throughSequence, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await RecoverFaultedSegmentAsync(ct).ConfigureAwait(false);

            // Write a commit marker
            var commitRecord = new WalRecord
            {
                Sequence = ++_currentSequence,
                Timestamp = DateTime.UtcNow,
                RecordType = "COMMIT",
                Payload = throughSequence.ToString(),
                Checksum = string.Empty // Computed below
            };
            commitRecord.Checksum = ComputeChecksum(
                commitRecord.Sequence,
                commitRecord.Timestamp,
                commitRecord.RecordType,
                commitRecord.Payload);

            await WriteRecordAsync(commitRecord, ct);
            await FlushInternalAsync(ct);

            _log.Debug("Committed through sequence {Sequence}", throughSequence);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Flush any buffered writes to disk.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await RecoverFaultedSegmentAsync(ct).ConfigureAwait(false);
            await FlushInternalAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Test seam: invoked at the start of every flush of the active segment so tests can inject
    /// the I/O failure a full or failing disk would raise. Never set in production.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal Action? FlushFault { get; set; }

    /// <summary>
    /// Internal flush that assumes the caller already holds <see cref="_writeLock"/>.
    /// Called from <see cref="AppendAsync{T}"/> and <see cref="CommitAsync"/> which
    /// acquire the lock before invoking flush, avoiding a deadlock on the non-reentrant
    /// <see cref="SemaphoreSlim"/>.
    /// </summary>
    private async Task FlushInternalAsync(CancellationToken ct = default)
    {
        if (_currentWriter == null || _currentWalFile == null)
            return;

        try
        {
            FlushFault?.Invoke();
            await _currentWriter.FlushAsync().ConfigureAwait(false);

            if (_options.SyncMode != WalSyncMode.NoSync)
            {
                // The underlying FileStream was opened with FileOptions.WriteThrough, which bypasses
                // the .NET managed buffer and pushes data to the OS kernel buffer on each write.
                // FlushAsync submits any remaining OS buffer data without the millisecond-level
                // blocking of a synchronous fsync(2) — sufficient for BatchedSync's balanced guarantee.
                await _currentWalFile.FlushAsync(ct).ConfigureAwait(false);

                if (_options.SyncMode == WalSyncMode.EveryWrite)
                {
                    // EveryWrite is documented as the "most durable" mode, so it must force contents to
                    // physical disk (fsync) rather than trusting WriteThrough + async flush. There is no
                    // async flush-to-disk API, so this synchronous call is intentional: it is the cost
                    // callers accept when they opt into the strongest durability guarantee.
                    _currentWalFile.Flush(flushToDisk: true);
                }
            }
        }
        catch (Exception ex)
        {
            // A failed or interrupted flush leaves the handle in an unknown state: StreamWriter
            // discards its character buffer before the stream write that failed. Never trust
            // this handle again — the next write-path call rebuilds from _unflushedRecords.
            _segmentFault ??= ex;
            throw;
        }

        _uncommittedRecords = 0;
        _unflushedRecords.Clear();
        _lastFlushTime = DateTime.UtcNow;
    }

    /// <summary>
    /// Replaces a faulted active segment. Assumes the caller holds <see cref="_writeLock"/>.
    /// The broken handle is abandoned, a fresh segment is opened, and every record written
    /// since the last successful flush is rewritten and flushed into it, so a transient I/O
    /// failure costs one segment rotation instead of blocking the WAL until restart.
    /// </summary>
    /// <remarks>
    /// Part of the faulted flush may have reached disk, so a rewritten record can appear in
    /// both segments under the same sequence. Replay is at-least-once already; a duplicate is
    /// the safe outcome and a missing record is not. The abandoned segment sorts before its
    /// replacement and every sequence in it is at or below the replacement's embedded base, so
    /// name-derived truncation bounds stay valid.
    /// </remarks>
    private async Task RecoverFaultedSegmentAsync(CancellationToken ct)
    {
        if (_segmentFault is null)
            return;

        ct.ThrowIfCancellationRequested();
        var fault = _segmentFault;
        string? replacementPath = null;
        try
        {
            AbandonCurrentSegment();
            await StartNewWalFileAsync(ct).ConfigureAwait(false);
            replacementPath = _currentWalPath;

            var writer = _currentWriter!;
            foreach (var record in _unflushedRecords)
            {
                await WriteRecordCoreAsync(writer, record).ConfigureAwait(false);
            }

            await writer.FlushAsync().ConfigureAwait(false);
            if (_options.SyncMode != WalSyncMode.NoSync)
            {
                // Rewritten records were already acknowledged to callers; force them down
                // regardless of the batched mode before declaring the segment healthy.
                await _currentWalFile!.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                _currentWalFile.Flush(flushToDisk: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Still faulted: the next call tries again. Remove a replacement that never became
            // durable so a long outage cannot litter the directory with one stub per attempt.
            replacementPath ??= _currentWalFile is not null ? _currentWalPath : null;
            AbandonCurrentSegment();
            if (replacementPath is not null)
            {
                try
                { File.Delete(replacementPath); }
                catch (Exception deleteEx)
                {
                    _log.Debug(deleteEx, "Could not remove unusable replacement WAL segment {File}", replacementPath);
                }
            }

            throw new IOException(
                "The WAL segment faulted and could not be replaced yet; the write will be retried.", ex);
        }

        var rewritten = _unflushedRecords.Count;
        _segmentFault = null;
        _uncommittedRecords = 0;
        _unflushedRecords.Clear();
        _lastFlushTime = DateTime.UtcNow;
        _log.Warning(
            fault,
            "Recovered from a WAL segment fault: rewrote {RecordCount} unflushed records into {File}",
            rewritten, _currentWalPath);
    }

    // Caller holds _writeLock. The file handle is closed first on purpose: that makes the
    // writer's own dispose-time flush fail, discarding its buffered characters instead of
    // appending them to the abandoned segment. Everything in that buffer is either retained in
    // _unflushedRecords (and rewritten to the replacement) or belongs to an append the caller was
    // told had failed, so writing it here could only produce duplicates or resurrect a rejected
    // record. Bytes the file stream already accepted are complete records or a torn tail that
    // recovery skips.
    private void AbandonCurrentSegment()
    {
        var writer = _currentWriter;
        var file = _currentWalFile;
        _currentWriter = null;
        _currentWalFile = null;

        try
        { file?.Dispose(); }
        catch (Exception ex)
        {
            _log.Debug(ex, "Ignoring failure while closing a faulted WAL file");
        }

        try
        { writer?.Dispose(); }
        catch (Exception ex)
        {
            _log.Debug(ex, "Ignoring failure while closing a faulted WAL writer");
        }
    }

    private void StartDelayedFlushLoop()
    {
        if (_flushLoopTask is not null ||
            _options.SyncMode != WalSyncMode.BatchedSync ||
            _options.MaxFlushDelay <= TimeSpan.Zero)
        {
            return;
        }

        _flushLoopCts = new CancellationTokenSource();
        _flushLoopTask = RunDelayedFlushLoopAsync(_flushLoopCts.Token);
    }

    private async Task RunDelayedFlushLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.MaxFlushDelay);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Also heals a segment faulted by an earlier tick or a foreground write, so
                    // an idle WAL does not sit on unflushed records until the next append.
                    await RecoverFaultedSegmentAsync(ct).ConfigureAwait(false);

                    if (_uncommittedRecords > 0 &&
                        DateTime.UtcNow - _lastFlushTime >= _options.MaxFlushDelay)
                    {
                        await FlushInternalAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One failed tick must not end the loop or block writers: the fault is
                    // recorded on the segment and retried here and by the next write-path call.
                    _log.Error(ex, "Lifecycle-owned delayed WAL flush failed; it will be retried");
                }
                finally
                {
                    _writeLock.Release();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Get uncommitted records for replay/recovery using streaming reads.
    /// Processes records in batches to avoid loading entire WAL into memory.
    /// </summary>
    public async IAsyncEnumerable<WalRecord> GetUncommittedRecordsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        // First pass: find the last committed sequence across all WAL files
        long lastCommittedSequence = 0;

        // Ordinal, matching TruncateAsync and RecoveryEnumerationIsSequenceOrdered: a
        // culture-sensitive comparison could order segment names differently than the
        // ordering those paths prove, and enumeration order is what they reason about.
        var walFiles = Directory.GetFiles(_walDirectory, "*.wal")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        // Warn if total uncommitted WAL size is large
        var totalSize = walFiles.Sum(f => new FileInfo(f).Length);
        if (totalSize > _options.UncommittedSizeWarningThreshold)
        {
            _log.Warning(
                "WAL uncommitted data size is {SizeMB:F1}MB (threshold: {ThresholdMB:F1}MB). Recovery may be slow",
                totalSize / (1024.0 * 1024.0),
                _options.UncommittedSizeWarningThreshold / (1024.0 * 1024.0));
        }

        foreach (var walFile in walFiles)
        {
            await foreach (var record in ReadWalFileAsync(walFile, ct))
            {
                if (record.RecordType == "COMMIT" && long.TryParse(record.Payload, out var seq))
                {
                    lastCommittedSequence = Math.Max(lastCommittedSequence, seq);
                }
            }
        }

        // Second pass: stream uncommitted records without loading all into memory
        const int batchSize = 10_000;
        var batch = new List<WalRecord>(batchSize);

        foreach (var walFile in walFiles)
        {
            await foreach (var record in ReadWalFileAsync(walFile, ct))
            {
                if (record.RecordType == "COMMIT")
                    continue;
                if (record.Sequence <= lastCommittedSequence)
                    continue;

                batch.Add(record);

                if (batch.Count >= batchSize)
                {
                    foreach (var r in batch)
                    {
                        yield return r;
                    }
                    batch.Clear();
                }
            }
        }

        // Yield remaining records in the last batch
        foreach (var r in batch)
        {
            yield return r;
        }
    }

    /// <summary>
    /// Truncate WAL files that have been fully committed.
    /// Eligibility normally comes from segment-name metadata alone: file names embed the
    /// monotonic sequence counter at creation, so a completed segment's records are bounded
    /// by its successor's embedded base and no record scan is needed. Segments whose names
    /// do not parse (or whose ordering cannot be trusted) fall back to a full record scan.
    /// Runs under its own lock so appends and commits are never stalled behind truncation
    /// I/O such as archive compression.
    /// </summary>
    public async Task TruncateAsync(long throughSequence, CancellationToken ct = default)
    {
        await _truncateLock.WaitAsync(ct);
        try
        {
            // List first, then snapshot the active path. The active path only ever moves to
            // newly created files, so every listed file that is not the snapshot-active one
            // is provably closed: it is either already-rotated, or the snapshot-active file
            // itself (skipped below). Snapshotting before listing would allow a rotation in
            // between to slip a still-open, near-empty segment into the listing under a
            // stale active path — and the scan fallback would see it as fully committed.
            var walFiles = Directory.GetFiles(_walDirectory, "*.wal")
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();

            var activeWalPath = _currentWalPath;

            var inferredBounds = TryInferSegmentUpperBounds(walFiles, activeWalPath);

            foreach (var walFile in walFiles)
            {
                if (string.Equals(walFile, activeWalPath, StringComparison.Ordinal))
                    continue;

                bool fullyCommitted;
                if (inferredBounds != null && inferredBounds.TryGetValue(walFile, out var upperBound))
                {
                    // Name-derived bound: every record in this segment has a sequence at or
                    // below the successor segment's embedded base, so committed-ness is a
                    // metadata comparison. Record scanning is not required, but deletion still
                    // requires a valid header so corrupt segments remain available for recovery.
                    fullyCommitted = upperBound <= throughSequence;
                }
                else
                {
                    // Fallback: scan the records to find the segment's max sequence.
                    long maxSequence = 0;
                    await foreach (var record in ReadWalFileAsync(walFile, ct))
                    {
                        maxSequence = Math.Max(maxSequence, record.Sequence);
                    }

                    fullyCommitted = maxSequence <= throughSequence;
                }

                // A corrupt header can make the scan fallback enumerate zero records, and segment
                // metadata cannot prove that a corrupt file is safe to remove. Never delete such
                // a file — it may still hold the only copy of unreplayed records.
                if (fullyCommitted && !await HasValidHeaderAsync(walFile, ct))
                {
                    _log.Error(
                        "Refusing to truncate WAL file {File}: header is invalid; file preserved for inspection",
                        walFile);
                    continue;
                }

                if (fullyCommitted)
                {
                    // Archive or delete the WAL file
                    if (_options.ArchiveAfterTruncate)
                    {
                        var archiveDir = Path.Combine(_walDirectory, "archive");
                        Directory.CreateDirectory(archiveDir);
                        var archivePath = Path.Combine(archiveDir, Path.GetFileName(walFile) + ".gz");

                        // Fully write, flush, and close the compressed archive before touching the
                        // original. Disposing the GZipStream flushes its trailer; fsyncing the output
                        // guarantees the bytes reach disk.
                        await using (var input = File.OpenRead(walFile))
                        await using (var output = new FileStream(
                            archivePath,
                            FileMode.Create,
                            FileAccess.Write,
                            FileShare.None,
                            bufferSize: 64 * 1024,
                            FileOptions.WriteThrough | FileOptions.Asynchronous))
                        {
                            // leaveOpen so disposing the GZipStream (which flushes its trailer)
                            // does not close 'output' before we fsync it below.
                            await using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                            {
                                await input.CopyToAsync(gzip, ct);
                            }

                            await output.FlushAsync(ct);
                            // Force an OS-level fsync so the archive is durable on every OS/filesystem
                            // before the original WAL file is removed.
                            output.Flush(flushToDisk: true);
                        }

                        // Persist the archive rename and verify the archive actually landed before
                        // deleting the only remaining copy of the records.
                        await AtomicFileWriter.SyncDirectoryOrThrowAsync(archiveDir, ct);

                        var archiveInfo = new FileInfo(archivePath);
                        if (!archiveInfo.Exists || archiveInfo.Length == 0)
                        {
                            _log.Error(
                                "Refusing to delete WAL file {File}: archive {Archive} is missing or empty",
                                walFile, archivePath);
                            continue;
                        }
                    }

                    File.Delete(walFile);
                    // post-commit (the WAL file is already gone): must not observe cancellation.
                    await AtomicFileWriter.SyncDirectoryAsync(_walDirectory, CancellationToken.None);
                    _log.Information("Truncated WAL file {File}", walFile);
                }
            }
        }
        finally
        {
            _truncateLock.Release();
        }
    }

    /// <summary>
    /// Reports whether segment names prove that <see cref="GetUncommittedRecordsAsync"/> yields
    /// records in non-decreasing sequence order.
    /// </summary>
    /// <remarks>
    /// Enumeration walks segments in ordinal name order, and names embed the monotonic sequence
    /// counter's value at creation. Every record in a segment was appended before the next
    /// segment was created, so when the embedded bases are non-decreasing in name order, no
    /// later-enumerated record can carry a lower sequence than an earlier one. A clock rollback
    /// across a rotation (or a foreign <c>*.wal</c> file) breaks that correspondence and is
    /// reported here as unordered.
    /// <para>
    /// Consumers that durably acknowledge a cumulative horizon <em>mid-enumeration</em> must
    /// check this first: committing through a high sequence while lower-sequence records are
    /// still unreplayed would let the next pass filter those records as already committed and
    /// lose them. A single commit issued after the enumeration completes is always safe.
    /// </para>
    /// </remarks>
    public bool RecoveryEnumerationIsSequenceOrdered()
    {
        var walFiles = Directory.GetFiles(_walDirectory, "*.wal")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var previousBase = -1L;
        foreach (var walFile in walFiles)
        {
            if (!TryParseSegmentBaseSequence(walFile, out var baseSequence) || baseSequence < previousBase)
                return false;

            previousBase = baseSequence;
        }

        return true;
    }

    /// <summary>
    /// Derives, from segment names alone, an upper bound on each completed segment's max
    /// record sequence: names embed the value of the monotonic sequence counter at creation
    /// ("wal_{utcstamp}_{sequence:D12}"), so every record in a segment has a sequence at or
    /// below the base embedded in the next-created segment's name.
    /// Returns null — sending every file down the record-scan fallback — unless every name
    /// parses, the bases are non-decreasing in sorted order, and the active segment sorts
    /// last (all three fail together only when foreign files or clock anomalies make name
    /// order untrustworthy as creation order).
    /// </summary>
    private static Dictionary<string, long>? TryInferSegmentUpperBounds(
        List<string> sortedWalFiles,
        string? activeWalPath)
    {
        if (sortedWalFiles.Count == 0
            || activeWalPath == null
            || !string.Equals(sortedWalFiles[^1], activeWalPath, StringComparison.Ordinal))
        {
            return null;
        }

        var baseSequences = new long[sortedWalFiles.Count];
        for (var i = 0; i < sortedWalFiles.Count; i++)
        {
            if (!TryParseSegmentBaseSequence(sortedWalFiles[i], out baseSequences[i])
                || (i > 0 && baseSequences[i] < baseSequences[i - 1]))
            {
                return null;
            }
        }

        var bounds = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < sortedWalFiles.Count - 1; i++)
        {
            bounds[sortedWalFiles[i]] = baseSequences[i + 1];
        }

        return bounds;
    }

    /// <summary>
    /// Parses the creation-time base sequence out of a segment file name of the form
    /// "wal_yyyyMMdd_HHmmss_############.wal" with an optional "_N" disambiguator.
    /// </summary>
    private static bool TryParseSegmentBaseSequence(string walFilePath, out long baseSequence)
    {
        baseSequence = 0;
        var parts = Path.GetFileNameWithoutExtension(walFilePath).Split('_');
        if (parts.Length is not (4 or 5)
            || !string.Equals(parts[0], "wal", StringComparison.Ordinal)
            || parts[3].Length != 12)
        {
            return false;
        }

        if (parts.Length == 5 && !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }

        return long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out baseSequence);
    }

    private async Task StartNewWalFileAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var baseName = $"wal_{now:yyyyMMdd_HHmmss}_{_currentSequence:D12}";

        // Guard against the rare case where two WAL files would share the same timestamp+sequence
        // (e.g. rapid rotation within the same second, or re-initialization immediately after
        // a session whose only valid sequence was 0).  Append a monotonically-increasing suffix
        // until a unique path is found.
        var disambiguator = 0;
        do
        {
            var fileName = disambiguator == 0
                ? $"{baseName}.wal"
                : $"{baseName}_{disambiguator}.wal";
            _currentWalPath = Path.Combine(_walDirectory, fileName);
            disambiguator++;
        }
        while (File.Exists(_currentWalPath));

        _currentWalFile = new FileStream(
            _currentWalPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.WriteThrough | FileOptions.Asynchronous);

        _currentWriter = new StreamWriter(_currentWalFile, Encoding.UTF8, bufferSize: 32 * 1024);

        // Write header
        await _currentWriter.WriteLineAsync($"{WalMagic}|{WalVersion}|{now:O}").ConfigureAwait(false);
        await _currentWriter.FlushAsync().ConfigureAwait(false);

        if (_options.SyncMode != WalSyncMode.NoSync)
        {
            // Creating a file only updates the directory in memory. Until the directory itself
            // is fsynced, power loss can drop the new entry — and with it every record later
            // fsynced into this segment. Sync the header and the entry once per segment;
            // post-create, so it must not observe cancellation.
            await _currentWalFile.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            _currentWalFile.Flush(flushToDisk: true);
            // Strict: records are acknowledged against this segment, so an unconfirmed entry must
            // fault it (rotation/fault recovery then delete the stub and retry) rather than pass.
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(_walDirectory, CancellationToken.None).ConfigureAwait(false);

            if (_walDirectoryCreated && !_walDirectoryParentSynced)
            {
                // The WAL directory was created by this instance: its own entry needs the same
                // treatment or the whole directory can vanish.
                var parent = Path.GetDirectoryName(Path.GetFullPath(_walDirectory));
                if (!string.IsNullOrEmpty(parent))
                    await AtomicFileWriter.SyncDirectoryOrThrowAsync(parent, CancellationToken.None).ConfigureAwait(false);
                _walDirectoryParentSynced = true;
            }
        }

        _currentFileSize = _currentWalFile.Length;
        _currentFileCreationTime = now;
        _log.Debug("Started new WAL file: {File}", _currentWalPath);
    }

    private async Task RotateWalFileAsync(CancellationToken ct)
    {
        try
        {
            if (_currentWriter != null)
            {
                // Completed segments are never reopened, so their records must be on disk before
                // the handle is closed.
                await FlushInternalAsync(ct).ConfigureAwait(false);
                if (_currentWalFile is not null && _options.SyncMode != WalSyncMode.NoSync)
                {
                    _currentWalFile.Flush(flushToDisk: true);
                }
                await _currentWriter.DisposeAsync().ConfigureAwait(false);
                // _currentWriter.DisposeAsync() already closes the underlying _currentWalFile stream
                _currentWriter = null;
                _currentWalFile = null;
            }

            await StartNewWalFileAsync(ct);
        }
        catch (Exception ex)
        {
            // A half-finished rotation leaves either an untrusted old handle or a partial new
            // segment; both are replaced by the fault recovery on the next write-path call.
            _segmentFault ??= ex;
            throw;
        }
    }

    private bool ShouldRotate()
    {
        return _currentFileSize >= _options.MaxWalFileSizeBytes ||
               (_options.MaxWalFileAge.HasValue &&
                _currentFileCreationTime + _options.MaxWalFileAge.Value < DateTime.UtcNow);
    }

    private async Task WriteRecordAsync(WalRecord record, CancellationToken ct)
    {
        if (_currentWriter == null)
        {
            throw new InvalidOperationException("WAL not initialized");
        }

        try
        {
            await WriteRecordCoreAsync(_currentWriter, record).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _segmentFault ??= ex;
            throw;
        }

        _unflushedRecords.Add(record);
    }

    private async Task WriteRecordCoreAsync(StreamWriter writer, WalRecord record)
    {
        // Write fields directly to avoid allocating a single large interpolated string.
        // The StreamWriter buffers internally, so multiple Write calls are coalesced.
        writer.Write(record.Sequence);
        writer.Write('|');
        writer.Write(record.Timestamp.ToString("O"));
        writer.Write('|');
        writer.Write(record.RecordType);
        writer.Write('|');
        writer.Write(record.Checksum);
        writer.Write('|');
        await writer.WriteLineAsync(record.Payload).ConfigureAwait(false);

        // Approximate size tracking — avoids expensive UTF-8 measurement on every write.
        // Payload dominates; the fixed-format prefix is typically ~80 ASCII bytes.
        _currentFileSize += 80 + Encoding.UTF8.GetByteCount(record.Payload) + Environment.NewLine.Length;
    }

    private async Task<long> RecoverWalFileAsync(string walFile, CancellationToken ct)
    {
        _log.Information("Recovering WAL file: {File}", walFile);

        // Capture corruption counter before reading so we can determine
        // how many records were corrupted in this specific file.
        var corruptedBefore = Interlocked.Read(ref _corruptedRecordCount);

        long validRecords = 0;

        await foreach (var record in ReadWalFileAsync(walFile, ct))
        {
            // ReadWalFileAsync already validates checksums and only yields valid records.
            // Corrupted records are logged and counted within ReadWalFileAsync.
            validRecords++;
        }

        var corruptedInFile = Interlocked.Read(ref _corruptedRecordCount) - corruptedBefore;

        if (corruptedInFile > 0)
        {
            _log.Warning(
                "WAL recovery found {CorruptedCount} corrupted records in {File}",
                corruptedInFile, walFile);

            // Honour the configured corruption response mode.
            switch (_options.CorruptionMode)
            {
                case WalCorruptionMode.Alert:
                    // Fire the event so monitoring infrastructure can alert operators.
                    // We continue recovery — the valid records are still usable.
                    try
                    { CorruptionDetected?.Invoke(corruptedInFile); }
                    catch (Exception ex)
                    {
                        _log.Error(ex, "Exception in CorruptionDetected event handler; ignoring to continue recovery");
                    }
                    break;

                case WalCorruptionMode.Halt:
                    throw new InvalidDataException(
                        $"WAL recovery halted: {corruptedInFile} corrupted record(s) found in '{walFile}'. " +
                        "Inspect the file and either repair it or change WalOptions.CorruptionMode to Skip to bypass.");

                case WalCorruptionMode.Skip:
                default:
                    // Legacy behaviour: log the warning above and continue silently.
                    break;
            }
        }

        _log.Information(
            "Recovered {ValidCount} valid records, {CorruptedCount} corrupted from {File}",
            validRecords, corruptedInFile, walFile);

        return validRecords;
    }

    private async IAsyncEnumerable<WalRecord> ReadWalFileAsync(
        string walFile,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = new FileStream(
            walFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // A record is framed by a newline. A crash can leave a partial final write;
        // distinguish that uncommitted suffix from corruption of a complete record.
        var terminatedTail = IsTailTerminated(stream);
        using var reader = new StreamReader(stream);

        // Skip header
        var header = await reader.ReadLineAsync(ct);
        if (header == null)
        {
            // Zero-byte file from a crash immediately after creation: nothing to recover.
            _log.Warning("Empty WAL file {File}", walFile);
            yield break;
        }

        if (!TryParseWalHeader(header, out var version))
        {
            // A recognized format family with an unsupported/malformed version must stop even
            // in Skip mode: ignoring it could restart sequence numbering over retained records.
            if (header.StartsWith("MDCWAL", StringComparison.Ordinal))
                throw new InvalidDataException($"Unsupported or malformed WAL format in '{walFile}'. File preserved.");
            // A non-empty file with the wrong magic may still hold records. Header corruption
            // follows the same policy as record corruption; TruncateAsync independently refuses
            // to delete files whose header is invalid, so skipping here cannot cause deletion.
            Interlocked.Increment(ref _corruptedRecordCount);
            Interlocked.Increment(ref _skippedRecordCount);

            switch (_options.CorruptionMode)
            {
                case WalCorruptionMode.Alert:
                    _log.Error(
                        "Invalid WAL header in {File}; skipping the file. It is preserved on disk for inspection",
                        walFile);
                    try
                    { CorruptionDetected?.Invoke(1); }
                    catch (Exception ex)
                    {
                        _log.Error(ex, "Exception in CorruptionDetected event handler; ignoring to continue recovery");
                    }
                    break;

                case WalCorruptionMode.Halt:
                    throw new InvalidDataException(
                        $"Invalid WAL header in '{walFile}'; refusing to treat the file as empty. " +
                        "Inspect the file or run RepairAsync before recovery can proceed.");

                case WalCorruptionMode.Skip:
                default:
                    _log.Warning("Invalid WAL header in {File}; skipping the file", walFile);
                    break;
            }

            yield break;
        }

        while (!reader.EndOfStream)
        {
            // Cancellation must throw rather than silently end the enumeration: callers
            // treat a completed scan as a full read of the file — TruncateAsync deletes
            // files and sequence recovery picks the next sequence number based on it.
            ct.ThrowIfCancellationRequested();

            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var incompleteTail = !terminatedTail && reader.EndOfStream;
            var parts = line.Split('|', 5);
            if (parts.Length < 5)
            {
                if (incompleteTail)
                {
                    _log.Information("Incomplete final WAL write ignored in {File}; complete preceding records remain recoverable", walFile);
                    yield break;
                }
                _log.Warning(
                    "Malformed WAL record skipped in {File}: expected 5 fields but found {FieldCount}",
                    walFile, parts.Length);
                Interlocked.Increment(ref _corruptedRecordCount);
                Interlocked.Increment(ref _skippedRecordCount);
                continue;
            }

            if (!long.TryParse(parts[0], out var sequence))
            {
                if (incompleteTail)
                {
                    _log.Information("Incomplete final WAL write ignored in {File}; complete preceding records remain recoverable", walFile);
                    yield break;
                }
                _log.Warning("Malformed WAL record skipped in {File}: unable to parse sequence", walFile);
                Interlocked.Increment(ref _corruptedRecordCount);
                Interlocked.Increment(ref _skippedRecordCount);
                continue;
            }

            if (!DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
            {
                if (incompleteTail)
                {
                    _log.Information("Incomplete final WAL write ignored in {File}; complete preceding records remain recoverable", walFile);
                    yield break;
                }
                _log.Warning(
                    "Malformed WAL record skipped in {File}: unable to parse timestamp for sequence {Sequence}",
                    walFile, sequence);
                Interlocked.Increment(ref _corruptedRecordCount);
                Interlocked.Increment(ref _skippedRecordCount);
                continue;
            }

            var recordType = parts[2];
            var checksum = parts[3];
            var payload = parts[4];

            // Validate checksum
            var expectedChecksum = WalChecksum.Compute(sequence, timestamp, recordType, payload, version);
            if (!string.Equals(checksum, expectedChecksum, StringComparison.Ordinal))
            {
                if (incompleteTail)
                {
                    _log.Information("Incomplete final WAL write ignored in {File}; complete preceding records remain recoverable", walFile);
                    yield break;
                }
                _log.Warning(
                    "Invalid checksum for WAL record with sequence {Sequence} in {File}, skipping",
                    sequence, walFile);
                Interlocked.Increment(ref _corruptedRecordCount);
                Interlocked.Increment(ref _skippedRecordCount);
                continue;
            }

            yield return new WalRecord
            {
                Sequence = sequence,
                Timestamp = timestamp,
                RecordType = recordType,
                Checksum = checksum,
                Payload = payload
            };
        }
    }

    /// <summary>
    /// Checks whether a WAL file starts with the expected magic header.
    /// An empty (zero-record) file counts as valid: it holds nothing to lose.
    /// </summary>
    private static async Task<bool> HasValidHeaderAsync(string walFile, CancellationToken ct)
    {
        await using var stream = new FileStream(
            walFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var header = await reader.ReadLineAsync(ct);
        return header == null || TryParseWalHeader(header, out _);
    }

    // The highest sequence any segment can have used, so new records never reuse one.
    // Checksum-valid records give the exact answer for healthy segments. A damaged segment may
    // have held higher sequences in lines that no longer validate, and their content cannot be
    // trusted to say which, so it is bounded structurally instead: a segment's records are
    // numbered consecutively after the base sequence in its name, hence none can exceed
    // base + number of record lines. A damaged segment with a foreign name has no base, so its
    // line count is added on top of everything else. Healthy segments never take this path, so
    // an undamaged WAL keeps contiguous numbering.
    private async Task<long> GetLastSequenceNumberAsync(CancellationToken ct)
    {
        long maxSequence = 0;
        long unanchoredLines = 0;

        var walFiles = Directory.GetFiles(_walDirectory, "*.wal");
        foreach (var walFile in walFiles)
        {
            var hasBase = TryParseSegmentBaseSequence(walFile, out var baseSequence);
            if (hasBase)
                maxSequence = Math.Max(maxSequence, baseSequence);

            var corruptedBefore = CorruptedRecordCount;
            await foreach (var record in ReadWalFileAsync(walFile, ct))
            {
                maxSequence = Math.Max(maxSequence, record.Sequence);
            }

            if (CorruptedRecordCount == corruptedBefore)
                continue;

            var recordLines = await CountRecordLinesAsync(walFile, ct).ConfigureAwait(false);
            if (hasBase)
                maxSequence = Math.Max(maxSequence, baseSequence + recordLines);
            else
                unanchoredLines += recordLines;
        }

        return maxSequence + unanchoredLines;
    }

    // Non-empty lines after the first: every line that is, or once was, a record. For a file
    // whose header is unreadable the first line is still not counted, which is the safe side
    // only by one; such a file's line count is an upper bound in every other respect.
    // Non-empty lines after the first: every line that is, or once was, a record. For a file
    // whose header is unreadable the first line is still not counted, which is the safe side
    // only by one; such a file's line count is an upper bound in every other respect.
    private static async Task<long> CountRecordLinesAsync(string walFile, CancellationToken ct)
    {
        await using var stream = new FileStream(
            walFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);

        long lines = 0;
        var first = true;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (first)
            {
                first = false;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(line))
                lines++;
        }

        return lines;
    }

    private static bool TryParseWalHeader(string header, out int version)
    {
        version = 0;
        var parts = header.Split('|');
        return parts.Length == 3 &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out version) &&
            DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) &&
            ((parts[0] == LegacyWalMagic && version == WalChecksum.LegacyVersion) ||
             (parts[0] == WalMagic && version == WalVersion));
    }

    private static string ComputeChecksum(long sequence, DateTime timestamp, string recordType, string payload) =>
        WalChecksum.Compute(sequence, timestamp, recordType, payload);

    private static void ComputeChecksumCore(long sequence, DateTime timestamp, string recordType, string payload,
        Span<byte> destination) => WalChecksum.ComputeCore(sequence, timestamp, recordType, payload, destination);

    // Whether the file ends on a record boundary. Records are newline-framed, so a file whose
    // last byte is not a newline ends in a write the crash interrupted. Leaves the stream at 0.
    private static bool IsTailTerminated(FileStream stream)
    {
        var terminated = true;
        if (stream.Length > 0)
        {
            stream.Position = stream.Length - 1;
            terminated = stream.ReadByte() == '\n';
            stream.Position = 0;
        }

        return terminated;
    }

    private const string QuarantineDirectoryName = "quarantine";
    private const string RepairTempSuffix = ".repair";
    private const int MaxRepairFindings = 1000;

    /// <summary>
    /// Repairs all WAL files by scanning every record, validating checksums,
    /// and rewriting segments that contain corrupted records with only their valid records.
    /// The original of every rewritten segment is first copied to the <c>quarantine</c>
    /// subdirectory, so the corrupt bytes stay available for inspection.
    /// </summary>
    /// <remarks>
    /// An interrupted final write (an unterminated, unparseable last line) is reported as an
    /// incomplete tail, not as corruption, and does not cause a rewrite: recovery already
    /// ignores it.
    /// </remarks>
    /// <exception cref="WalDirectoryInUseException">Another live instance owns the directory.</exception>
    public async Task<WalRepairResult> RepairAsync(CancellationToken ct = default)
    {
        // A repair rewrites segments in place, which is only safe when no other process can be
        // writing them; an instance that never initialized cannot tell which segment is live.
        AcquireOwnership();
        // Truncation deletes and rewrites committed segments. Rewriting a segment while a
        // truncation runs could restore records it has just removed, so they would replay.
        await _truncateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RepairCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _truncateLock.Release();
        }
    }

    private async Task<WalRepairResult> RepairCoreAsync(CancellationToken ct)
    {
        _log.Information("Starting WAL repair in {WalDirectory}", _walDirectory);

        // A repair that died between writing its temp file and the rename leaves the temp
        // behind. The original segment is intact, so the leftover is only clutter.
        foreach (var stale in Directory.GetFiles(_walDirectory, "*.wal" + RepairTempSuffix))
            File.Delete(stale);

        var walFiles = Directory.GetFiles(_walDirectory, "*.wal")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        int totalRecords = 0;
        int validRecords = 0;
        int corruptedRecords = 0;
        int incompleteTails = 0;
        int repairedFiles = 0;
        var quarantined = new List<string>();
        var findings = new List<WalRepairFinding>();

        void AddFinding(string file, int lineNumber, WalRepairFindingKind kind, long? sequence)
        {
            if (findings.Count < MaxRepairFindings)
                findings.Add(new WalRepairFinding(Path.GetFileName(file), lineNumber, kind, sequence));
        }

        foreach (var walFile in walFiles)
        {
            ct.ThrowIfCancellationRequested();

            // Skip the currently active WAL file entirely; it may still be open for writes.
            if (string.Equals(walFile, _currentWalPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The file that was open at crash time is still worth scanning so callers get an
            // accurate corruption/retention report, but it is not eligible for in-place rewrite.
            var canRewriteInPlace = !string.Equals(
                walFile,
                _lastRecoveredWalPath,
                StringComparison.OrdinalIgnoreCase);

            var fileValidRecords = new List<WalRecord>();
            int fileCorruptedCount = 0;
            var retainedHeader = string.Empty;

            // Read the raw file directly to count both valid and corrupted records,
            // rather than going through ReadWalFileAsync which filters corrupted ones out.
            await using (var stream = new FileStream(
                walFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var terminatedTail = IsTailTerminated(stream);
                using var reader = new StreamReader(stream);

                // Read and validate header
                var header = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (header == null || !TryParseWalHeader(header, out var version))
                {
                    _log.Warning("Skipping WAL file with invalid or unsupported header during repair: {File}", walFile);
                    AddFinding(walFile, 1, WalRepairFindingKind.InvalidHeader, null);
                    continue;
                }
                retainedHeader = header;

                var lineNumber = 1;
                while (!reader.EndOfStream)
                {
                    // Cancellation must throw, never end the scan early: a partial list of
                    // valid records would otherwise be written back as the whole segment.
                    ct.ThrowIfCancellationRequested();

                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    lineNumber++;
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    // Same rule as recovery: an invalid, unterminated final line is a write the
                    // crash interrupted before it was acknowledged, not a damaged record.
                    var incompleteTail = !terminatedTail && reader.EndOfStream;

                    long? parsedSequence = null;
                    WalRecord? record = null;
                    var parts = line.Split('|', 5);
                    if (parts.Length >= 5 &&
                        long.TryParse(parts[0], out var sequence) &&
                        DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
                    {
                        parsedSequence = sequence;
                        var expectedChecksum = WalChecksum.Compute(sequence, timestamp, parts[2], parts[4], version);
                        if (string.Equals(parts[3], expectedChecksum, StringComparison.Ordinal))
                        {
                            record = new WalRecord
                            {
                                Sequence = sequence,
                                Timestamp = timestamp,
                                RecordType = parts[2],
                                Checksum = parts[3],
                                Payload = parts[4]
                            };
                        }
                    }

                    if (record is not null)
                    {
                        totalRecords++;
                        validRecords++;
                        fileValidRecords.Add(record);
                        continue;
                    }

                    if (incompleteTail)
                    {
                        incompleteTails++;
                        AddFinding(walFile, lineNumber, WalRepairFindingKind.IncompleteTail, null);
                        _log.Information(
                            "Repair: incomplete final write in {File} is not corruption and is left in place",
                            walFile);
                        continue;
                    }

                    totalRecords++;
                    fileCorruptedCount++;
                    corruptedRecords++;
                    AddFinding(walFile, lineNumber, WalRepairFindingKind.CorruptRecord, parsedSequence);
                    _log.Warning(
                        "Repair: corrupted record at line {Line} (sequence {Sequence}) in {File}",
                        lineNumber, parsedSequence, walFile);
                }
            }

            // Only rewrite files that are eligible for in-place repair and actually contain corruption.
            if (fileCorruptedCount > 0 && canRewriteInPlace)
            {
                var tempPath = walFile + RepairTempSuffix;

                await using (var outStream = new FileStream(
                    tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 64 * 1024, FileOptions.WriteThrough | FileOptions.Asynchronous))
                {
                    await using var writer = new StreamWriter(outStream, Encoding.UTF8, bufferSize: 32 * 1024);

                    // Write header
                    await writer.WriteLineAsync(retainedHeader);

                    // Write valid records
                    foreach (var record in fileValidRecords)
                    {
                        ct.ThrowIfCancellationRequested();
                        var recordLine = $"{record.Sequence}|{record.Timestamp:O}|{record.RecordType}|{record.Checksum}|{record.Payload}";
                        await writer.WriteLineAsync(recordLine);
                    }

                    await writer.FlushAsync();

                    // Force the repaired contents to physical disk before the atomic rename, so a
                    // crash immediately after the rename cannot surface a temp file whose bytes
                    // never left the OS cache. Mirrors the truncate path's flush-to-disk.
                    await outStream.FlushAsync(ct).ConfigureAwait(false);
                    outStream.Flush(flushToDisk: true);
                }

                // The rename below destroys the corrupt lines. Keep the original first, as
                // recovery and truncation do for files they cannot trust; if the copy cannot be
                // made durable the segment is left exactly as it was.
                string quarantinePath;
                try
                {
                    quarantinePath = await QuarantineOriginalAsync(walFile, ct).ConfigureAwait(false);
                }
                catch
                {
                    File.Delete(tempPath);
                    throw;
                }
                quarantined.Add(quarantinePath);

                // Replace the original with the repaired file in a single atomic rename.
                // A prior File.Delete + File.Move sequence had a crash window between the two
                // calls in which the WAL file could be lost entirely; File.Move(overwrite: true)
                // is an atomic replace on the same volume.
                File.Move(tempPath, walFile, overwrite: true);

                // Make the rename durable so the repaired file survives a crash or power loss.
                // post-commit (the repaired file is already in place): must not observe cancellation.
                await AtomicFileWriter.SyncDirectoryAsync(
                    Path.GetDirectoryName(walFile) ?? _walDirectory, CancellationToken.None);

                repairedFiles++;

                _log.Information(
                    "Repaired WAL file {File}: kept {ValidCount} records, removed {CorruptedCount} corrupted; original kept at {QuarantinePath}",
                    walFile, fileValidRecords.Count, fileCorruptedCount, quarantinePath);
            }
            else if (fileCorruptedCount > 0)
            {
                _log.Information(
                    "Scanned WAL file {File}: kept {ValidCount} records and found {CorruptedCount} corrupted, but skipped in-place rewrite because it was the last recovered file",
                    walFile, fileValidRecords.Count, fileCorruptedCount);
            }
        }

        var result = new WalRepairResult(totalRecords, validRecords, corruptedRecords, repairedFiles)
        {
            IncompleteTailRecords = incompleteTails,
            QuarantinedFiles = quarantined,
            Findings = findings
        };

        _log.Information(
            "WAL repair complete: {TotalRecords} total, {ValidRecords} valid, {CorruptedRecords} corrupted, {IncompleteTails} incomplete tails, {RepairedFiles} files repaired",
            result.TotalRecords, result.ValidRecords, result.CorruptedRecords, result.IncompleteTailRecords, result.RepairedFiles);

        return result;
    }

    // Copies a segment that is about to be rewritten into the quarantine subdirectory and makes
    // the copy durable. Top-level "*.wal" listings never see it: it lives one level down and
    // does not carry the segment extension.
    private async Task<string> QuarantineOriginalAsync(string walFile, CancellationToken ct)
    {
        var quarantineDirectory = Path.Combine(_walDirectory, QuarantineDirectoryName);
        var created = !Directory.Exists(quarantineDirectory);
        Directory.CreateDirectory(quarantineDirectory);

        var baseName = $"{Path.GetFileName(walFile)}.{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}";
        var quarantinePath = Path.Combine(quarantineDirectory, baseName + ".quarantined");
        for (var disambiguator = 1; File.Exists(quarantinePath); disambiguator++)
            quarantinePath = Path.Combine(quarantineDirectory, $"{baseName}_{disambiguator}.quarantined");

        await using (var source = new FileStream(
            walFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var destination = new FileStream(
            quarantinePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous))
        {
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);
            await destination.FlushAsync(ct).ConfigureAwait(false);
            destination.Flush(flushToDisk: true);
        }

        await AtomicFileWriter.SyncDirectoryOrThrowAsync(quarantineDirectory, ct).ConfigureAwait(false);
        if (created)
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(_walDirectory, ct).ConfigureAwait(false);

        return quarantinePath;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        // Fixed acquisition order (write, then truncate) cannot deadlock: truncation never
        // takes the write lock and writers never take the truncate lock. Holding both here
        // guarantees no in-flight truncation observes the disposed semaphores.
        if (_flushLoopCts is not null)
        {
            await _flushLoopCts.CancelAsync().ConfigureAwait(false);
        }

        if (_flushLoopTask is not null)
        {
            await _flushLoopTask.ConfigureAwait(false);
        }

        await _writeLock.WaitAsync();
        await _truncateLock.WaitAsync();
        try
        {
            if (_disposed)
                return;

            _disposed = true;

            if (_segmentFault is not null)
            {
                try
                {
                    // Last chance to persist records still held only in memory.
                    await RecoverFaultedSegmentAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Error(
                        ex,
                        "WAL disposed while its segment was faulted; {RecordCount} unflushed records were not persisted",
                        _unflushedRecords.Count);
                }
            }

            if (_currentWriter != null)
            {
                await FlushInternalAsync(CancellationToken.None).ConfigureAwait(false);
                if (_currentWalFile is not null && _options.SyncMode != WalSyncMode.NoSync)
                {
                    _currentWalFile.Flush(flushToDisk: true);
                }
                await _currentWriter.DisposeAsync();
                // _currentWriter.DisposeAsync() already closes the underlying _currentWalFile stream
                // so we should not attempt to flush or dispose it again
            }

            _log.Information("WAL disposed, last sequence: {Sequence}", _currentSequence);
        }
        finally
        {
            _truncateLock.Release();
            _writeLock.Release();
            _writeLock.Dispose();
            _truncateLock.Dispose();
            _flushLoopCts?.Dispose();
            ReleaseOwnership();
        }
    }

    private void AcquireOwnership()
    {
        lock (_ownerLockGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_ownerLock is not null)
                return;

            _ownerLock = AcquireDirectoryLock(_walDirectory);
        }
    }

    private void ReleaseOwnership()
    {
        lock (_ownerLockGate)
        {
            _ownerLock?.Dispose();
            _ownerLock = null;
        }
    }

    /// <summary>
    /// Takes the owner lock of <paramref name="directory"/> without waiting: a WAL directory is
    /// owned for a process's lifetime, so contention means a second writer, not a brief overlap.
    /// </summary>
    private static FileStream AcquireDirectoryLock(string directory)
    {
        var lockPath = Path.Combine(directory, OwnerLockFileName);
        try
        {
            return ExclusiveFileLock.Acquire(lockPath, TimeSpan.Zero);
        }
        catch (TimeoutException ex)
        {
            throw new WalDirectoryInUseException(directory, ex);
        }
    }

    /// <summary>
    /// Moves segments left by the pre-ownership layout (one shared WAL directory) into this
    /// instance's directory so they are recovered here. Holds the legacy directory's owner lock
    /// while moving so no other adopter, or a WAL still opened directly on that directory, can
    /// race the move. A segment whose name already exists here is left in place and reported.
    /// </summary>
    private async Task AdoptLegacySegmentsAsync(string legacyDirectory, CancellationToken ct)
    {
        if (!Directory.Exists(legacyDirectory) ||
            string.Equals(Path.GetFullPath(legacyDirectory), Path.GetFullPath(_walDirectory), StringComparison.Ordinal))
        {
            return;
        }

        var legacySegments = Directory.GetFiles(legacyDirectory, "*.wal");
        if (legacySegments.Length == 0)
            return;

        using var legacyLock = AcquireDirectoryLock(legacyDirectory);
        var moved = 0;
        foreach (var segment in legacySegments.OrderBy(static f => f, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(_walDirectory, Path.GetFileName(segment));
            if (File.Exists(destination))
            {
                _log.Error(
                    "Legacy WAL segment {Segment} was not adopted because {Destination} already exists; it stays in place and is not recovered",
                    segment,
                    destination);
                continue;
            }

            File.Move(segment, destination, overwrite: false);
            moved++;
        }

        if (moved > 0)
        {
            // Both directory entries changed; make the move durable before recovering from it.
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(_walDirectory, CancellationToken.None).ConfigureAwait(false);
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(legacyDirectory, CancellationToken.None).ConfigureAwait(false);
            _log.Information(
                "Adopted {Count} WAL segments from legacy directory {LegacyDirectory} into {WalDirectory}",
                moved,
                legacyDirectory,
                _walDirectory);
        }
    }

    // -----------------------------------------------------------------------
    // Internal benchmark / test shim.
    // Do NOT remove without updating WalChecksumBenchmarks and
    // AllocationBudgetIntegrationTests in tests/Meridian.Tests/Performance/.
    // -----------------------------------------------------------------------

    /// <summary>
    /// Exposes the private <c>ComputeChecksum</c> method to benchmark and test
    /// assemblies so they can measure the cost of checksum computation in isolation.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal static string ComputeChecksumForBenchmark(long sequence, DateTime timestamp, string recordType, string payload)
    {
        Span<byte> hashBytes = stackalloc byte[32];
        ComputeChecksumCore(sequence, timestamp, recordType, payload, hashBytes);
        return string.Empty;
    }

    /// <summary>
    /// Pre-JITs the hot checksum path so that allocation-measurement tests
    /// (and the first production call) receive clean, zero-allocation baselines.
    /// Idempotent: only runs once per process lifetime.
    /// </summary>
    /// <remarks>
    /// Warms UTF-8 encoding, canonical PackBits scanning and the stateless native BLAKE3
    /// provider before steady-state allocation measurements. No record digests are cached.
    /// </remarks>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal static void WarmChecksumPath()
    {
        if (Interlocked.Exchange(ref _checksumPathWarmed, 1) != 0)
        {
            return;
        }

        Span<byte> dest = stackalloc byte[32];
        // Small payload: warms framing, PackBits and the BLAKE3 one-shot provider.
        ComputeChecksumCore(0, DateTime.UtcNow, "Trade", new string('x', 64), dest);
        // Medium payload: pre-initialises the SIMD UTF-8 GetByteCount/GetBytes
        // code path that triggers ~120 bytes of one-time managed allocation on
        // first use with strings longer than the scalar processing threshold.
        ComputeChecksumCore(0, DateTime.UtcNow, "L2Snapshot", new string('x', 900), dest);
    }
}

/// <summary>
/// A record in the Write-Ahead Log.
/// </summary>
public sealed class WalRecord
{
    public long Sequence { get; set; }
    public DateTime Timestamp { get; set; }
    public string RecordType { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public string Checksum { get; set; } = string.Empty;

    public T? DeserializePayload<T>()
    {
        return JsonSerializer.Deserialize<T>(Payload, MarketDataJsonContext.HighPerformanceOptions);
    }
}

/// <summary>
/// WAL configuration options.
/// </summary>
public sealed class WalOptions
{
    /// <summary>
    /// A directory that held WAL segments under an earlier layout. When set, initialization moves
    /// any <c>*.wal</c> segments found there into this WAL's directory (under that directory's
    /// owner lock) before recovery, so they are replayed rather than stranded. Only one workload
    /// should adopt a given legacy directory.
    /// </summary>
    public string? LegacySegmentDirectory { get; set; }

    /// <summary>
    /// Maximum WAL file size before rotation.
    /// </summary>
    public long MaxWalFileSizeBytes { get; set; } = 100 * 1024 * 1024; // 100MB

    /// <summary>
    /// Maximum WAL file age before rotation.
    /// </summary>
    public TimeSpan? MaxWalFileAge { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Sync mode for durability.
    /// </summary>
    public WalSyncMode SyncMode { get; set; } = WalSyncMode.BatchedSync;

    /// <summary>
    /// Number of records to batch before syncing.
    /// </summary>
    public int SyncBatchSize { get; set; } = 1000;

    /// <summary>
    /// Maximum delay between flushes.
    /// </summary>
    public TimeSpan MaxFlushDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether to archive WAL files after truncation.
    /// </summary>
    public bool ArchiveAfterTruncate { get; set; } = true;

    /// <summary>
    /// Size threshold (bytes) at which a warning is logged about uncommitted WAL data.
    /// Default is 50MB.
    /// </summary>
    public long UncommittedSizeWarningThreshold { get; set; } = 50 * 1024 * 1024;

    /// <summary>
    /// Controls how the WAL behaves when corrupted records are detected during recovery.
    /// Defaults to <see cref="WalCorruptionMode.Alert"/> so corruption is never silent:
    /// the durability backstop must not discard records without an operator signal.
    /// Set to <see cref="WalCorruptionMode.Halt"/> to require manual operator review, or
    /// opt into <see cref="WalCorruptionMode.Skip"/> only when silent-skip is acceptable.
    /// </summary>
    public WalCorruptionMode CorruptionMode { get; set; } = WalCorruptionMode.Alert;
}

/// <summary>
/// WAL synchronization modes.
/// </summary>
public enum WalSyncMode : byte
{
    /// <summary>
    /// No explicit sync - relies on OS buffering (fastest, least durable).
    /// </summary>
    NoSync,

    /// <summary>
    /// Sync after batches of writes (balanced).
    /// </summary>
    BatchedSync,

    /// <summary>
    /// Sync after every write (slowest, most durable).
    /// </summary>
    EveryWrite
}

/// <summary>
/// Controls how the WAL responds when corrupted records are detected during recovery.
/// </summary>
public enum WalCorruptionMode
{
    /// <summary>
    /// Silently skip corrupt records and continue recovery (legacy behaviour).
    /// </summary>
    Skip,

    /// <summary>
    /// Skip corrupt records but fire the <see cref="WriteAheadLog.CorruptionDetected"/> event
    /// so monitoring systems can alert operators. Recommended for production deployments.
    /// </summary>
    Alert,

    /// <summary>
    /// Throw an <see cref="InvalidDataException"/> when any corrupt record is found.
    /// Use this when data integrity is non-negotiable and manual operator review
    /// is required before the application can start.
    /// </summary>
    Halt
}

/// <summary>
/// Result of a WAL repair operation.
/// </summary>
public sealed record WalRepairResult(
    int TotalRecords,
    int ValidRecords,
    int CorruptedRecords,
    int RepairedFiles)
{
    /// <summary>
    /// Interrupted final writes found: an unterminated, unparseable last line. These are not
    /// corruption, are not counted in <see cref="TotalRecords"/>, and are left in place.
    /// </summary>
    public int IncompleteTailRecords { get; init; }

    /// <summary>Full paths of the original segments copied aside before being rewritten.</summary>
    public IReadOnlyList<string> QuarantinedFiles { get; init; } = [];

    /// <summary>Where each problem was found, capped at the first 1000.</summary>
    public IReadOnlyList<WalRepairFinding> Findings { get; init; } = [];
}

/// <summary>What a repair scan found at one location.</summary>
public enum WalRepairFindingKind
{
    /// <summary>A complete line that is malformed or fails its checksum.</summary>
    CorruptRecord,

    /// <summary>An interrupted final write; harmless and ignored by recovery.</summary>
    IncompleteTail,

    /// <summary>The segment header is missing, invalid or an unsupported version; the file was not scanned.</summary>
    InvalidHeader
}

/// <summary>One location reported by a repair scan.</summary>
/// <param name="File">Segment file name.</param>
/// <param name="LineNumber">1-based line number in the segment; the header is line 1.</param>
/// <param name="Kind">What was found.</param>
/// <param name="Sequence">The record's sequence number when it could still be parsed.</param>
public sealed record WalRepairFinding(string File, int LineNumber, WalRepairFindingKind Kind, long? Sequence);

/// <summary>
/// Thrown when a WAL directory is already owned by another live <see cref="WriteAheadLog"/>, in
/// this process or another. Two owners would hand out the same sequence numbers and archive each
/// other's live segments, so the second one is refused instead.
/// </summary>
public sealed class WalDirectoryInUseException : IOException
{
    public WalDirectoryInUseException(string walDirectory, Exception? innerException = null)
        : base(
            $"WAL directory '{walDirectory}' is owned by another running process or WAL instance. " +
            "Stop that process first, or run this workload against a different data root.",
            innerException)
    {
        WalDirectory = walDirectory;
    }

    /// <summary>The directory whose owner lock is held elsewhere.</summary>
    public string WalDirectory { get; }
}
