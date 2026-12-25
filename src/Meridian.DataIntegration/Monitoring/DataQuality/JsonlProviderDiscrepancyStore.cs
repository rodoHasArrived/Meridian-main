using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Meridian.Contracts.DataQuality;
using Meridian.Core.Logging;
using Meridian.Storage.Archival;
using Serilog;

namespace Meridian.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// Durable, bounded retention of live cross-provider discrepancies, plus a short in-memory index of
/// the most recent ones per symbol for the dispute query.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Record(ProviderDiscrepancy)"/> runs on the market-data path (it is attached to
/// <see cref="CrossProviderComparisonService.OnDiscrepancyDetected"/>) and never blocks or throws: it
/// stamps <see cref="ProviderDiscrepancyRecord.RecordedAt"/> from the store clock, updates the in-memory
/// index and offers the record to a bounded queue. A single background writer appends queued records to
/// one JSONL file per UTC day of receipt with <see cref="JsonlAppendWriter"/>, which fsyncs each batch and
/// repairs a torn final line.
/// </para>
/// <para>
/// One clock: day files, retention, throttling, index pruning and the dispute window all use the receipt
/// time from the injected <see cref="TimeProvider"/>. <see cref="ProviderDiscrepancyRecord.ObservedAt"/> is
/// the provider's event time and is kept as evidence only. Lines written before receipt time was stamped
/// have no <c>recordedAt</c>; they are read with <see cref="ProviderDiscrepancyRecordTime.ReceivedAt"/>,
/// which falls back to <c>observedAt</c>, the clock those lines were filed by.
/// </para>
/// <para>
/// Coverage: while attached to a comparison and writing, the store records which part of each UTC day it
/// covered, how many discrepancies it dropped and in which hours, and when the day cap first dropped one.
/// A covered interval only advances once every discrepancy received before its end has been written or
/// counted as dropped: receipt time is stamped under the index lock together with an "unsettled" entry,
/// which the writer clears once the record is appended (or counted against the day cap or a failed write)
/// and the drop path clears in the same lock that counts the drop, and coverage is clamped to the oldest
/// receipt time still unsettled. It is checkpointed atomically to a <c>yyyy-MM-dd.coverage.json</c> sidecar on a
/// fixed interval, on <see cref="FlushAsync"/> and on dispose, so after a crash the persisted coverage
/// ends at the last checkpoint rather than overstating it.
/// </para>
/// <para>
/// Bounds: a full queue drops and counts records; each day file stops at
/// <see cref="ProviderDiscrepancyRetentionOptions.MaxRecordsPerDay"/>; repeat discrepancies for the same
/// symbol, field and provider pair are persisted at most once per
/// <see cref="ProviderDiscrepancyRetentionOptions.MinRecordIntervalMilliseconds"/>; day files older than
/// <see cref="ProviderDiscrepancyRetentionOptions.RetentionDays"/> are deleted. The in-memory index is not
/// throttled and is not restored after a restart.
/// </para>
/// </remarks>
public sealed class JsonlProviderDiscrepancyStore : IAsyncDisposable, IDisposable
{
    /// <summary>Most recent discrepancies kept in memory per symbol for the dispute query.</summary>
    internal const int MaxRecentPerSymbol = 512;

    /// <summary>How often coverage is checkpointed to disk while the store runs.</summary>
    internal static readonly TimeSpan CoverageCheckpointInterval = TimeSpan.FromSeconds(30);

    private const int MaxBatch = 512;
    private const string CoverageSuffix = ".coverage.json";
    private static readonly ILogger Log = LoggingSetup.ForContext<JsonlProviderDiscrepancyStore>();

    private readonly string _root;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _recentHorizon;
    private readonly TimeSpan _minRecordInterval;
    private readonly Channel<ProviderDiscrepancyRecord> _queue;
    private readonly Task _writer;
    private readonly object _indexLock = new();
    private readonly Dictionary<string, List<ProviderDiscrepancyRecord>> _recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastQueued = new(StringComparer.Ordinal);
    private readonly Dictionary<DateOnly, int> _dayCounts = new();
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _checkpoints;

    // Guarded by _indexLock: drops counted on the market-data path until the writer folds them in.
    private readonly Dictionary<(DateOnly Day, int Hour), long> _pendingDrops = new();
    // Guarded by _indexLock: the current attachment run and runs that ended but are not yet folded in.
    private readonly List<(DateTimeOffset From, DateTimeOffset To)> _endedRuns = [];
    // Guarded by _indexLock: receipt times (UTC ticks, with multiplicity) of persisted records that have
    // been stamped but not yet appended or counted as dropped. Coverage never advances past the oldest.
    private readonly SortedDictionary<long, int> _unsettled = new();
    private DateTimeOffset? _runFrom;
    private int _attachments;

    // Guarded by _fileGate.
    private readonly Dictionary<DateOnly, DayCoverage> _coverage = new();
    private volatile bool _writerFailed;
    private DateOnly _lastRetentionSweep;
    private long _dropped;
    private long _written;
    private long _writeFailures;
    private int _disposed;

    public JsonlProviderDiscrepancyStore(
        string root,
        ProviderDiscrepancyRetentionOptions? options = null,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Options = options ?? ProviderDiscrepancyRetentionOptions.Default;
        Options.Validate();
        _root = Path.GetFullPath(root);
        _clock = clock ?? TimeProvider.System;
        _recentHorizon = TimeSpan.FromSeconds(Options.DisputeWindowSeconds);
        _minRecordInterval = TimeSpan.FromMilliseconds(Options.MinRecordIntervalMilliseconds);
        _queue = Channel.CreateBounded<ProviderDiscrepancyRecord>(new BoundedChannelOptions(Options.MaxPendingRecords)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _writer = Options.Enabled ? Task.Run(WriteLoopAsync) : Task.CompletedTask;
        _checkpoints = Options.Enabled ? Task.Run(CheckpointLoopAsync) : Task.CompletedTask;
    }

    /// <summary>Test seam: runs on the recording thread after receipt time is stamped and before the record is queued.</summary>
    internal Action<DateTimeOffset>? AfterStampForTesting { get; set; }

    /// <summary>The receipt clock every retained time, window and retention decision uses.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>Options this store was created with.</summary>
    public ProviderDiscrepancyRetentionOptions Options { get; }

    /// <summary>Directory holding the per-day JSONL files.</summary>
    public string RootDirectory => _root;

    /// <summary>Records dropped because the queue or a day file was full.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>Records durably appended since start.</summary>
    public long WrittenCount => Interlocked.Read(ref _written);

    /// <summary>Batches that failed to append.</summary>
    public long WriteFailureCount => Interlocked.Read(ref _writeFailures);

    /// <summary>Subscribes this store to a running comparison monitor.</summary>
    /// <remarks>Coverage starts at the first attachment: before it, nothing was listening.</remarks>
    public void Attach(CrossProviderComparisonService comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        lock (_indexLock)
        {
            if (_attachments++ == 0)
                _runFrom = _clock.GetUtcNow();
        }

        comparison.OnDiscrepancyDetected += Record;
    }

    /// <summary>Detaches this store from a comparison monitor. Coverage ends when the last one detaches.</summary>
    public void Detach(CrossProviderComparisonService comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        comparison.OnDiscrepancyDetected -= Record;
        lock (_indexLock)
        {
            if (_attachments == 0 || --_attachments > 0 || _runFrom is not { } from)
                return;
            _endedRuns.Add((from, _clock.GetUtcNow()));
            _runFrom = null;
        }
    }

    /// <summary>Retains a detected discrepancy. Discrepancies without a symbol are ignored.</summary>
    public void Record(ProviderDiscrepancy discrepancy)
    {
        if (discrepancy is null || ToRecord(discrepancy) is not { } record)
            return;
        Record(record);
    }

    /// <summary>
    /// Retains one discrepancy record, stamping <see cref="ProviderDiscrepancyRecord.RecordedAt"/> with the
    /// store clock (any supplied value is replaced: receipt time is this store's). Never blocks and never throws.
    /// </summary>
    public void Record(ProviderDiscrepancyRecord record)
    {
        if (record is null || string.IsNullOrWhiteSpace(record.Symbol) || Volatile.Read(ref _disposed) != 0)
            return;

        DateTimeOffset now;
        var persist = false;
        lock (_indexLock)
        {
            // Stamped under the lock so coverage cannot be marked past a receipt time that is not yet tracked.
            now = _clock.GetUtcNow();
            record = record with { RecordedAt = now };
            if (!_recent.TryGetValue(record.Symbol, out var list))
                _recent[record.Symbol] = list = [];
            list.Add(record);
            var horizon = now - _recentHorizon;
            list.RemoveAll(item => item.ReceivedAt() < horizon);
            if (list.Count > MaxRecentPerSymbol)
                list.RemoveRange(0, list.Count - MaxRecentPerSymbol);

            if (Options.Enabled)
            {
                var key = ThrottleKey(record);
                if (!_lastQueued.TryGetValue(key, out var last) || now - last >= _minRecordInterval || now < last)
                {
                    _lastQueued[key] = now;
                    persist = true;
                }

                if (_lastQueued.Count > 50_000)
                    _lastQueued.Clear();
                if (persist)
                    AddUnsettledLocked(now);
            }
        }

        if (!persist)
            return;
        AfterStampForTesting?.Invoke(now);
        if (_queue.Writer.TryWrite(record))
            return;
        Interlocked.Increment(ref _dropped);
        lock (_indexLock)
        {
            // Counted and settled in one step, so a coverage mark sees either the pending drop or the
            // unsettled receipt time, never neither.
            var slot = (DateOnly.FromDateTime(now.UtcDateTime), now.UtcDateTime.Hour);
            _pendingDrops[slot] = _pendingDrops.GetValueOrDefault(slot) + 1;
            RemoveUnsettledLocked(now);
        }
    }

    private void AddUnsettledLocked(DateTimeOffset receivedAt)
    {
        var key = receivedAt.UtcTicks;
        _unsettled[key] = _unsettled.GetValueOrDefault(key) + 1;
    }

    private void RemoveUnsettledLocked(DateTimeOffset receivedAt)
    {
        var key = receivedAt.UtcTicks;
        if (!_unsettled.TryGetValue(key, out var count))
            return;
        if (count <= 1)
            _unsettled.Remove(key);
        else
            _unsettled[key] = count - 1;
    }

    private void SettleLocked(List<ProviderDiscrepancyRecord> batch)
    {
        if (batch.Count == 0)
            return;
        lock (_indexLock)
        {
            foreach (var record in batch)
                RemoveUnsettledLocked(record.ReceivedAt());
        }
    }

    /// <summary>
    /// In-memory discrepancies for <paramref name="symbol"/> received in <c>(from, to]</c> on the store
    /// clock, oldest first. Only the dispute window behind the store clock's current time is held.
    /// </summary>
    public IReadOnlyList<ProviderDiscrepancyRecord> GetRecent(string symbol, DateTimeOffset from, DateTimeOffset to)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return [];
        lock (_indexLock)
        {
            return _recent.TryGetValue(symbol.Trim(), out var list)
                ? list.Where(item => item.ReceivedAt() > from && item.ReceivedAt() <= to)
                    .OrderBy(static item => item.ReceivedAt()).ToArray()
                : [];
        }
    }

    /// <summary>
    /// Waits until every record queued so far has been written or dropped, then advances and checkpoints
    /// coverage to the instant the flush began.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (!Options.Enabled)
            return;
        var through = _clock.GetUtcNow();
        while (_queue.Reader.Count > 0 && !_writer.IsCompleted)
            await Task.Delay(10, ct).ConfigureAwait(false);
        // The reader may hold a batch it has taken but not yet appended; it appends under the gate.
        await _fileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            MarkCoveredLocked(through);
            await PersistCoverageLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    /// <summary>
    /// What is recorded about the store's coverage of one UTC day. <see cref="RetainedDiscrepancyCoverage.Known"/>
    /// is false when nothing is: the store was not running then, or the day predates coverage records.
    /// </summary>
    public async Task<RetainedDiscrepancyCoverage> ReadCoverageAsync(DateOnly utcDate, CancellationToken ct = default)
    {
        if (!Options.Enabled)
            return RetainedDiscrepancyCoverage.Unknown;
        await _fileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            FoldPendingDropsLocked();
            if (!_coverage.TryGetValue(utcDate, out var day))
            {
                day = LoadCoverageLocked(utcDate);
                if (day is null)
                    return RetainedDiscrepancyCoverage.Unknown;
                _coverage[utcDate] = day;
            }

            return day.ToContract();
        }
        finally
        {
            _fileGate.Release();
        }
    }

    /// <summary>
    /// Durably retained records for one symbol and UTC day of receipt, oldest first. A missing file is an
    /// empty day; unreadable lines (for example a torn tail) are skipped.
    /// </summary>
    /// <remarks>
    /// The writer gate is held only to capture the file's length, so a long read never stalls the writer.
    /// Only that prefix is read: it ends on a batch boundary, so a read never observes a batch mid-append.
    /// </remarks>
    public async Task<(IReadOnlyList<ProviderDiscrepancyRecord> Records, bool Truncated)> ReadAsync(
        string symbol, DateOnly utcDate, int limit, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var path = DayPath(utcDate);
        var records = new List<ProviderDiscrepancyRecord>();
        var truncated = false;
        var wanted = symbol.Trim();
        long length;
        await _fileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return ([], false);
            length = info.Length;
        }
        finally
        {
            _fileGate.Release();
        }

        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024, useAsync: true);
        }
        catch (FileNotFoundException)
        {
            // Retention removed the day between the length snapshot and the open.
            return ([], false);
        }

        await using (file.ConfigureAwait(false))
        using (var reader = new StreamReader(new PrefixReadStream(file, length), System.Text.Encoding.UTF8))
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                ProviderDiscrepancyRecord? record;
                try
                {
                    record = JsonSerializer.Deserialize(line, ProviderDiscrepancyJsonContext.Default.ProviderDiscrepancyRecord);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (record is null || !string.Equals(record.Symbol, wanted, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (records.Count == limit)
                {
                    truncated = true;
                    break;
                }

                records.Add(record);
            }
        }

        return (records.OrderBy(static item => item.ReceivedAt()).ToArray(), truncated);
    }

    /// <summary>Deletes day files older than the retention window relative to the store clock.</summary>
    public async Task ApplyRetentionAsync(CancellationToken ct = default)
    {
        await _fileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ApplyRetentionLocked();
        }
        finally
        {
            _fileGate.Release();
        }
    }

    /// <summary>Maps a comparison discrepancy to its retained shape; null when it carries no symbol.</summary>
    public static ProviderDiscrepancyRecord? ToRecord(ProviderDiscrepancy discrepancy)
    {
        ArgumentNullException.ThrowIfNull(discrepancy);
        if (string.IsNullOrWhiteSpace(discrepancy.Symbol))
            return null;
        return new ProviderDiscrepancyRecord(
            Symbol: discrepancy.Symbol.Trim().ToUpperInvariant(),
            EventType: discrepancy.EventType ?? "Unknown",
            Field: discrepancy.Field,
            DiscrepancyType: discrepancy.DiscrepancyType,
            Provider1: discrepancy.Provider1,
            Provider2: discrepancy.Provider2,
            Value1: discrepancy.Value1,
            Value2: discrepancy.Value2,
            RelativeDifferencePercent: discrepancy.RelativeDifferencePercent,
            TolerancePercent: ToleranceFor(discrepancy),
            AssetClass: discrepancy.PolicyResolution?.AssetClass,
            IsInformational: discrepancy.IsInformational,
            Severity: discrepancy.Severity.ToString(),
            ObservedAt: discrepancy.Timestamp);
    }

    private static double? ToleranceFor(ProviderDiscrepancy discrepancy)
    {
        if (discrepancy.PolicyResolution is not { } resolution)
            return null;
        return ProviderDisagreementMonitor.ToleranceForField(discrepancy.Field, resolution.Tolerances)
            ?? (string.Equals(discrepancy.Field, "Volume", StringComparison.OrdinalIgnoreCase)
                ? resolution.Tolerances.VolumeTolerancePercent
                : null);
    }

    private static string ThrottleKey(ProviderDiscrepancyRecord record)
    {
        var (first, second) = string.CompareOrdinal(record.Provider1, record.Provider2) <= 0
            ? (record.Provider1, record.Provider2)
            : (record.Provider2, record.Provider1);
        return string.Join('\u001f', record.Symbol.ToUpperInvariant(), record.EventType, record.Field, first, second);
    }

    private string DayPath(DateOnly utcDate)
        => Path.Combine(_root, utcDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

    private async Task WriteLoopAsync()
    {
        var batch = new List<ProviderDiscrepancyRecord>(MaxBatch);
        try
        {
            await _fileGate.WaitAsync().ConfigureAwait(false);
            try
            {
                ApplyRetentionLocked();
                _lastRetentionSweep = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
            }
            finally
            {
                _fileGate.Release();
            }

            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                await _fileGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var through = _clock.GetUtcNow();
                    batch.Clear();
                    while (batch.Count < MaxBatch && _queue.Reader.TryRead(out var record))
                        batch.Add(record);
                    try
                    {
                        await WriteBatchLockedAsync(batch).ConfigureAwait(false);
                    }
                    finally
                    {
                        // Appended, or counted as dropped (day cap or failed write): either way settled.
                        SettleLocked(batch);
                    }

                    // Clamped to the oldest record still queued or in flight, so a long queue only holds
                    // coverage back to that record instead of stalling it.
                    MarkCoveredLocked(through);
                    var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
                    if (today != _lastRetentionSweep)
                    {
                        ApplyRetentionLocked();
                        _lastRetentionSweep = today;
                    }
                }
                finally
                {
                    _fileGate.Release();
                }
            }
        }
        catch (Exception ex)
        {
            _writerFailed = true;
            Log.Error(ex, "Provider discrepancy writer stopped; later discrepancies are held in memory only");
        }
    }

    private async Task CheckpointLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(CoverageCheckpointInterval, _clock);
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
            {
                var through = _clock.GetUtcNow();
                await _fileGate.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    // Clamped to the oldest receipt time not yet appended or counted as dropped.
                    MarkCoveredLocked(through);
                    await PersistCoverageLockedAsync(_stopping.Token).ConfigureAwait(false);
                }
                finally
                {
                    _fileGate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Provider discrepancy coverage checkpoints stopped; coverage is persisted on flush and dispose only");
        }
    }

    private async Task WriteBatchLockedAsync(List<ProviderDiscrepancyRecord> batch)
    {
        foreach (var day in batch.GroupBy(static record => DateOnly.FromDateTime(record.ReceivedAt().UtcDateTime)))
        {
            var path = DayPath(day.Key);
            var count = CountLines(day.Key, path);
            var room = Math.Max(0, Options.MaxRecordsPerDay - count);
            var kept = day.Take(room).ToArray();
            var lines = kept
                .Select(static record => JsonSerializer.Serialize(record, ProviderDiscrepancyJsonContext.Default.ProviderDiscrepancyRecord))
                .ToArray();
            var overflow = day.Skip(room).ToArray();
            if (overflow.Length > 0)
            {
                Interlocked.Add(ref _dropped, overflow.Length);
                var coverage = CoverageForLocked(day.Key);
                var firstCapped = overflow.Min(static record => record.ReceivedAt());
                if (coverage.DayCapReachedAt is not { } reached || firstCapped < reached)
                    coverage.DayCapReachedAt = firstCapped;
                foreach (var record in overflow)
                    NoteDroppedLocked(record.ReceivedAt(), 1);
            }

            if (lines.Length == 0)
                continue;
            try
            {
                Directory.CreateDirectory(_root);
                await JsonlAppendWriter.AppendLinesAsync(path, lines, CancellationToken.None).ConfigureAwait(false);
                _dayCounts[day.Key] = count + lines.Length;
                Interlocked.Add(ref _written, lines.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref _writeFailures);
                Interlocked.Add(ref _dropped, lines.Length);
                foreach (var record in kept)
                    NoteDroppedLocked(record.ReceivedAt(), 1);
                Log.Warning(ex, "Could not retain {Count} provider discrepancies for {UtcDate}", lines.Length, day.Key);
            }
        }
    }

    private int CountLines(DateOnly day, string path)
    {
        if (_dayCounts.TryGetValue(day, out var known))
            return known;
        var count = 0;
        try
        {
            if (File.Exists(path))
                count = File.ReadLines(path).Count(static line => !string.IsNullOrWhiteSpace(line));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not count retained provider discrepancies for {UtcDate}", day);
        }

        _dayCounts[day] = count;
        return count;
    }

    private void ApplyRetentionLocked()
    {
        if (!Directory.Exists(_root))
            return;
        var oldest = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime).AddDays(-(Options.RetentionDays - 1));
        string[] files;
        try
        {
            files = Directory.GetFiles(_root, "*.jsonl");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not list provider discrepancy files for retention");
            return;
        }

        foreach (var file in files)
        {
            if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day >= oldest)
                continue;
            try
            {
                File.Delete(file);
                _dayCounts.Remove(day);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not delete expired provider discrepancy file for {UtcDate}", day);
            }
        }

        foreach (var expired in _coverage.Keys.Where(day => day < oldest).ToArray())
            _coverage.Remove(expired);
        string[] sidecars;
        try
        {
            sidecars = Directory.GetFiles(_root, "*" + CoverageSuffix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not list provider discrepancy coverage files for retention");
            return;
        }

        foreach (var file in sidecars)
        {
            var name = Path.GetFileName(file);
            if (!DateOnly.TryParseExact(name[..^CoverageSuffix.Length], "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day >= oldest)
                continue;
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not delete expired provider discrepancy coverage for {UtcDate}", day);
            }
        }
    }

    private string CoveragePath(DateOnly utcDate)
        => Path.Combine(_root, utcDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + CoverageSuffix);

    private DayCoverage CoverageForLocked(DateOnly day)
    {
        if (!_coverage.TryGetValue(day, out var coverage))
            _coverage[day] = coverage = LoadCoverageLocked(day) ?? new DayCoverage(day);
        return coverage;
    }

    private DayCoverage? LoadCoverageLocked(DateOnly day)
    {
        var path = CoveragePath(day);
        try
        {
            if (!File.Exists(path))
                return null;
            var document = JsonSerializer.Deserialize(File.ReadAllText(path), ProviderDiscrepancyJsonContext.Default.DiscrepancyCoverageDocument);
            return document is null ? null : DayCoverage.From(day, document);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning(ex, "Could not read provider discrepancy coverage for {UtcDate}; the day is reported as not covered", day);
            return null;
        }
    }

    private void NoteDroppedLocked(DateTimeOffset receivedAt, long count)
    {
        var coverage = CoverageForLocked(DateOnly.FromDateTime(receivedAt.UtcDateTime));
        coverage.Dropped += count;
        coverage.DroppedHours.Add(receivedAt.UtcDateTime.Hour);
        coverage.Dirty = true;
    }

    private void FoldPendingDropsLocked()
    {
        KeyValuePair<(DateOnly Day, int Hour), long>[] drops;
        lock (_indexLock)
        {
            if (_pendingDrops.Count == 0)
                return;
            drops = _pendingDrops.ToArray();
            _pendingDrops.Clear();
        }

        foreach (var ((day, hour), count) in drops)
            NoteDroppedHourLocked(day, hour, count);
    }

    /// <summary>
    /// Records that the store covered its attachment runs up to <paramref name="through"/>, clamped to the
    /// oldest receipt time that is still queued or in flight, so every discrepancy received before the
    /// covered end has been appended or counted as dropped. <paramref name="through"/> must have been read
    /// from the store clock before the call: records stamped later carry a later receipt time.
    /// </summary>
    private void MarkCoveredLocked(DateTimeOffset through)
    {
        if (_writerFailed)
        {
            FoldPendingDropsLocked();
            return;
        }

        List<(DateTimeOffset From, DateTimeOffset To)> covered = [];
        KeyValuePair<(DateOnly Day, int Hour), long>[] drops;
        lock (_indexLock)
        {
            // Drops and the unsettled clamp are read in one lock: a drop counted after this point is
            // still unsettled here, so it holds coverage back instead of being missed.
            drops = _pendingDrops.ToArray();
            _pendingDrops.Clear();
            if (_unsettled.Count > 0)
            {
                var oldest = new DateTimeOffset(_unsettled.Keys.First(), TimeSpan.Zero);
                if (oldest < through)
                    through = oldest;
            }

            for (var index = _endedRuns.Count - 1; index >= 0; index--)
            {
                var run = _endedRuns[index];
                if (run.To > through)
                {
                    if (run.From < through)
                    {
                        covered.Add((run.From, through));
                        _endedRuns[index] = (through, run.To);
                    }

                    continue;
                }

                covered.Add(run);
                _endedRuns.RemoveAt(index);
            }

            if (_runFrom is { } from && from < through)
            {
                covered.Add((from, through));
                _runFrom = through;
            }
        }

        foreach (var ((day, hour), count) in drops)
            NoteDroppedHourLocked(day, hour, count);
        foreach (var (from, to) in covered)
            AddCoveredLocked(from, to);
    }

    private void NoteDroppedHourLocked(DateOnly day, int hour, long count)
    {
        var coverage = CoverageForLocked(day);
        coverage.Dropped += count;
        coverage.DroppedHours.Add(hour);
        coverage.Dirty = true;
    }

    private void AddCoveredLocked(DateTimeOffset from, DateTimeOffset to)
    {
        var cursor = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        while (cursor < end)
        {
            var day = DateOnly.FromDateTime(cursor.UtcDateTime);
            var nextMidnight = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            var segmentEnd = end < nextMidnight ? end : nextMidnight;
            CoverageForLocked(day).Add(cursor, segmentEnd);
            cursor = segmentEnd;
        }
    }

    private async Task PersistCoverageLockedAsync(CancellationToken ct)
    {
        FoldPendingDropsLocked();
        foreach (var coverage in _coverage.Values.Where(static item => item.Dirty).ToArray())
        {
            try
            {
                Directory.CreateDirectory(_root);
                var json = JsonSerializer.Serialize(coverage.ToDocument(), ProviderDiscrepancyJsonContext.Default.DiscrepancyCoverageDocument);
                await AtomicFileWriter.WriteAsync(CoveragePath(coverage.Day), json, ct).ConfigureAwait(false);
                coverage.Dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not checkpoint provider discrepancy coverage for {UtcDate}", coverage.Day);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _queue.Writer.TryComplete();
        _stopping.Cancel();
        try
        {
            await _writer.ConfigureAwait(false);
            await _checkpoints.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Provider discrepancy writer did not drain cleanly");
        }

        if (Options.Enabled)
        {
            // The writer has drained the completed queue, so coverage may advance to now.
            await _fileGate.WaitAsync().ConfigureAwait(false);
            try
            {
                MarkCoveredLocked(_clock.GetUtcNow());
                await PersistCoverageLockedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Provider discrepancy coverage was not checkpointed at shutdown");
            }
            finally
            {
                _fileGate.Release();
            }
        }

        _stopping.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>Persisted coverage of one UTC day (<c>yyyy-MM-dd.coverage.json</c>).</summary>
internal sealed record DiscrepancyCoverageDocument(
    int Version,
    string UtcDate,
    IReadOnlyList<RetainedDiscrepancyCoverageInterval> Intervals,
    long DroppedCount,
    IReadOnlyList<int> DroppedHoursUtc,
    DateTimeOffset? DayCapReachedAt);

/// <summary>Mutable coverage of one UTC day; touched only under the store's file gate.</summary>
internal sealed class DayCoverage(DateOnly day)
{
    public DateOnly Day { get; } = day;
    public List<RetainedDiscrepancyCoverageInterval> Intervals { get; } = [];
    public SortedSet<int> DroppedHours { get; } = [];
    public long Dropped { get; set; }
    public DateTimeOffset? DayCapReachedAt { get; set; }
    public bool Dirty { get; set; }

    public static DayCoverage From(DateOnly day, DiscrepancyCoverageDocument document)
    {
        var coverage = new DayCoverage(day) { Dropped = Math.Max(0, document.DroppedCount), DayCapReachedAt = document.DayCapReachedAt };
        foreach (var interval in document.Intervals ?? [])
            coverage.Add(interval.From, interval.To);
        foreach (var hour in document.DroppedHoursUtc ?? [])
            if (hour is >= 0 and < 24)
                coverage.DroppedHours.Add(hour);
        coverage.Dirty = false;
        return coverage;
    }

    /// <summary>Adds <c>[from, to]</c> and merges it with any interval it overlaps or touches.</summary>
    public void Add(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from)
            return;
        var start = from;
        var end = to;
        Intervals.RemoveAll(existing =>
        {
            if (existing.To < start || existing.From > end)
                return false;
            if (existing.From < start)
                start = existing.From;
            if (existing.To > end)
                end = existing.To;
            return true;
        });
        Intervals.Add(new RetainedDiscrepancyCoverageInterval(start, end));
        Intervals.Sort(static (left, right) => left.From.CompareTo(right.From));
        Dirty = true;
    }

    public DiscrepancyCoverageDocument ToDocument() => new(1, Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        Intervals.ToArray(), Dropped, DroppedHours.ToArray(), DayCapReachedAt);

    public RetainedDiscrepancyCoverage ToContract() => new(
        Known: true,
        FirstCoveredAt: Intervals.Count == 0 ? null : Intervals[0].From,
        LastCoveredAt: Intervals.Count == 0 ? null : Intervals.Max(static interval => interval.To),
        Intervals: Intervals.ToArray(),
        DroppedCount: Dropped,
        DroppedHoursUtc: DroppedHours.ToArray(),
        DayCapReached: DayCapReachedAt is not null,
        DayCapReachedAt: DayCapReachedAt);
}

/// <summary>Read-only view of the first <c>length</c> bytes of a stream.</summary>
internal sealed class PrefixReadStream(Stream inner, long length) : Stream
{
    private long _remaining = length;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => length - _remaining; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_remaining <= 0)
            return 0;
        var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
        _remaining -= read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining <= 0)
            return 0;
        var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
        _remaining -= read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProviderDiscrepancyRecord))]
[JsonSerializable(typeof(DiscrepancyCoverageDocument))]
internal sealed partial class ProviderDiscrepancyJsonContext : JsonSerializerContext;
