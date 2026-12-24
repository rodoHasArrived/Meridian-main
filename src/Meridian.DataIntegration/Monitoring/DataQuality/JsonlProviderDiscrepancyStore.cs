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
/// updates the in-memory index and offers the record to a bounded queue. A single background writer
/// appends queued records to one JSONL file per UTC day of <see cref="ProviderDiscrepancyRecord.ObservedAt"/>
/// with <see cref="JsonlAppendWriter"/>, which fsyncs each batch and repairs a torn final line.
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

    private const int MaxBatch = 512;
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
    }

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
    public void Attach(CrossProviderComparisonService comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        comparison.OnDiscrepancyDetected += Record;
    }

    /// <summary>Detaches this store from a comparison monitor.</summary>
    public void Detach(CrossProviderComparisonService comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        comparison.OnDiscrepancyDetected -= Record;
    }

    /// <summary>Retains a detected discrepancy. Discrepancies without a symbol are ignored.</summary>
    public void Record(ProviderDiscrepancy discrepancy)
    {
        if (discrepancy is null || ToRecord(discrepancy) is not { } record)
            return;
        Record(record);
    }

    /// <summary>Retains one discrepancy record. Never blocks and never throws.</summary>
    public void Record(ProviderDiscrepancyRecord record)
    {
        if (record is null || string.IsNullOrWhiteSpace(record.Symbol) || Volatile.Read(ref _disposed) != 0)
            return;

        var persist = false;
        lock (_indexLock)
        {
            if (!_recent.TryGetValue(record.Symbol, out var list))
                _recent[record.Symbol] = list = [];
            list.Add(record);
            var newest = list.Max(static item => item.ObservedAt);
            list.RemoveAll(item => item.ObservedAt < newest - _recentHorizon);
            if (list.Count > MaxRecentPerSymbol)
                list.RemoveRange(0, list.Count - MaxRecentPerSymbol);

            if (Options.Enabled)
            {
                var key = ThrottleKey(record);
                if (!_lastQueued.TryGetValue(key, out var last) || record.ObservedAt - last >= _minRecordInterval
                    || record.ObservedAt < last)
                {
                    _lastQueued[key] = record.ObservedAt;
                    persist = true;
                }

                if (_lastQueued.Count > 50_000)
                    _lastQueued.Clear();
            }
        }

        if (persist && !_queue.Writer.TryWrite(record))
            Interlocked.Increment(ref _dropped);
    }

    /// <summary>
    /// In-memory discrepancies for <paramref name="symbol"/> observed in <c>(from, to]</c>, oldest first.
    /// Only the dispute window behind each symbol's newest record is held.
    /// </summary>
    public IReadOnlyList<ProviderDiscrepancyRecord> GetRecent(string symbol, DateTimeOffset from, DateTimeOffset to)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return [];
        lock (_indexLock)
        {
            return _recent.TryGetValue(symbol.Trim(), out var list)
                ? list.Where(item => item.ObservedAt > from && item.ObservedAt <= to).OrderBy(static item => item.ObservedAt).ToArray()
                : [];
        }
    }

    /// <summary>Waits until every record queued so far has been written or dropped.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (!Options.Enabled)
            return;
        while (_queue.Reader.Count > 0 && !_writer.IsCompleted)
            await Task.Delay(10, ct).ConfigureAwait(false);
        // The reader may hold a batch it has taken but not yet appended.
        await _fileGate.WaitAsync(ct).ConfigureAwait(false);
        _fileGate.Release();
    }

    /// <summary>
    /// Durably retained records for one symbol and UTC day, oldest first. A missing file is an empty day;
    /// unreadable lines (for example a torn tail) are skipped.
    /// </summary>
    public async Task<(IReadOnlyList<ProviderDiscrepancyRecord> Records, bool Truncated)> ReadAsync(
        string symbol, DateOnly utcDate, int limit, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var path = DayPath(utcDate);
        var records = new List<ProviderDiscrepancyRecord>();
        var truncated = false;
        var wanted = symbol.Trim();
        // Streamed under the file gate so a read never observes a batch mid-append.
        await _fileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
                return ([], false);
            await foreach (var line in File.ReadLinesAsync(path, ct).ConfigureAwait(false))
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
        finally
        {
            _fileGate.Release();
        }

        return (records.OrderBy(static item => item.ObservedAt).ToArray(), truncated);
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
                    batch.Clear();
                    while (batch.Count < MaxBatch && _queue.Reader.TryRead(out var record))
                        batch.Add(record);
                    await WriteBatchLockedAsync(batch).ConfigureAwait(false);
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
            Log.Error(ex, "Provider discrepancy writer stopped; later discrepancies are held in memory only");
        }
    }

    private async Task WriteBatchLockedAsync(List<ProviderDiscrepancyRecord> batch)
    {
        foreach (var day in batch.GroupBy(static record => DateOnly.FromDateTime(record.ObservedAt.UtcDateTime)))
        {
            var path = DayPath(day.Key);
            var count = CountLines(day.Key, path);
            var room = Math.Max(0, Options.MaxRecordsPerDay - count);
            var lines = day.Take(room)
                .Select(static record => JsonSerializer.Serialize(record, ProviderDiscrepancyJsonContext.Default.ProviderDiscrepancyRecord))
                .ToArray();
            var overflow = day.Count() - lines.Length;
            if (overflow > 0)
                Interlocked.Add(ref _dropped, overflow);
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
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _queue.Writer.TryComplete();
        try
        {
            await _writer.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Provider discrepancy writer did not drain cleanly");
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProviderDiscrepancyRecord))]
internal sealed partial class ProviderDiscrepancyJsonContext : JsonSerializerContext;
