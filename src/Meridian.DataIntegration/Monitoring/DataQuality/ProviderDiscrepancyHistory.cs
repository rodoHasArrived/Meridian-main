using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api.Quality;
using Meridian.Core.Logging;
using Serilog;

namespace Meridian.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// Saves the differences found between live providers so they survive a restart.
/// </summary>
/// <remarks>
/// A lasting disagreement repeats on every tick, so each write interval saves one row per symbol,
/// provider pair and field: how often it was seen and its largest difference. A crash can lose up
/// to one interval. The files are evidence only; a failed write is logged and retried, and never
/// affects market data. They are named <c>.ndjson</c> and kept under an internal directory because
/// several scanners treat every <c>.jsonl</c> file below the data root as market data.
/// <para>
/// It also keeps the price differences received in the last <see cref="RecentWindow"/> in memory, each
/// with the time this host received it, so the order path can ask whether a symbol was in dispute when an
/// order was sent (<see cref="ProviderDisagreementMonitor"/>). That memory is not saved and starts empty
/// after a restart.
/// </para>
/// </remarks>
public sealed class ProviderDiscrepancyHistory : IAsyncDisposable
{
    /// <summary>Most rows returned by one read; the count always covers every matching row.</summary>
    public const int MaxRows = 250;

    /// <summary>How long a received price difference stays in memory for <see cref="GetRecent"/>.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromSeconds(60);

    /// <summary>Most price differences kept in memory per symbol; the oldest go first.</summary>
    internal const int MaxRecentPerSymbol = 512;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly ILogger Log = LoggingSetup.ForContext<ProviderDiscrepancyHistory>();

    private readonly string _directory;
    private readonly Lock _pendingLock = new();
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private Dictionary<Key, SourceAgreementSavedDifference> _pending = [];
    // Guarded by _pendingLock: price differences received in the last RecentWindow, oldest first.
    private readonly Dictionary<string, Queue<RecentProviderDifference>> _recent = new(StringComparer.Ordinal);
    private readonly int _daysKept;
    private readonly TimeProvider _time;
    private DateOnly _cleanedOn;
    private int _disposed;

    public ProviderDiscrepancyHistory(string directory, int daysKept, TimeSpan? writeInterval = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(daysKept, 1);
        _directory = directory;
        _daysKept = daysKept;
        _time = timeProvider ?? TimeProvider.System;
        _loop = WriteLoopAsync(writeInterval ?? TimeSpan.FromMinutes(1), _time);
    }

    /// <summary>The clock receipt times in <see cref="GetRecent"/> are read from.</summary>
    internal TimeProvider Clock => _time;

    /// <summary>Adds a difference to the current interval and to the in-memory window. Does no file work.</summary>
    public void Record(ProviderDiscrepancy discrepancy)
    {
        ArgumentNullException.ThrowIfNull(discrepancy);
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(discrepancy.Symbol))
            return;

        var row = ToRow(discrepancy);
        var receivedAt = _time.GetUtcNow();
        lock (_pendingLock)
        {
            Merge(_pending, row);
            Remember(row, discrepancy.Timestamp, receivedAt);
        }
    }

    /// <summary>
    /// Price, bid and ask differences for one symbol that this host received between <paramref name="from"/>
    /// and <paramref name="to"/> (inclusive, on <see cref="Clock"/>), oldest first. Only the last
    /// <see cref="RecentWindow"/> is kept, and informational differences never are. Reads memory only.
    /// </summary>
    internal IReadOnlyList<RecentProviderDifference> GetRecent(string symbol, DateTimeOffset from, DateTimeOffset to)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var wanted = symbol.Trim().ToUpperInvariant();
        lock (_pendingLock)
        {
            return _recent.TryGetValue(wanted, out var queue)
                ? queue.Where(item => item.ReceivedAt >= from && item.ReceivedAt <= to).ToArray()
                : [];
        }
    }

    /// <summary>Writes the current interval now. Rows that could not be written stay pending.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _fileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DeleteOldDays();
            Dictionary<Key, SourceAgreementSavedDifference> batch;
            lock (_pendingLock)
            {
                ForgetOldRecent(_time.GetUtcNow());
                if (_pending.Count == 0)
                    return;
                batch = _pending;
                _pending = [];
            }

            foreach (var day in batch.Values.GroupBy(static row => UtcDate(row.LastAt)))
            {
                try
                {
                    await AppendAsync(PathFor(day.Key), day.OrderBy(static row => row.FirstAt)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(ex, "Could not save {Count} provider difference row(s) for {Date}; they will be retried", day.Count(), day.Key);
                    lock (_pendingLock)
                    {
                        foreach (var row in day)
                            Merge(_pending, row);
                    }
                }
            }
        }
        finally
        {
            _fileGate.Release();
        }
    }

    /// <summary>Reads the saved and still-pending differences for one symbol, event type and UTC date, newest first.</summary>
    public async Task<SourceAgreementSavedHistory> ReadAsync(
        string symbol, DateOnly utcDate, string eventType, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var wanted = symbol.Trim().ToUpperInvariant();
        var marker = $"\"symbol\":\"{JsonEncodedText.Encode(wanted)}\"";
        var rows = new List<SourceAgreementSavedDifference>();
        var unreadable = 0;

        await _fileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = PathFor(utcDate);
            if (File.Exists(path))
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.Asynchronous);
                using var reader = new StreamReader(stream, Utf8);
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (line.Length == 0)
                        continue;

                    // Rows are complete JSON objects; anything else was cut short by a crash.
                    if (line[^1] != '}')
                    {
                        unreadable++;
                        continue;
                    }

                    if (!line.Contains(marker, StringComparison.Ordinal))
                        continue;

                    try
                    {
                        if (JsonSerializer.Deserialize(line, ProviderDiscrepancyHistoryJsonContext.Default.SourceAgreementSavedDifference) is { } row)
                            rows.Add(row);
                    }
                    catch (JsonException)
                    {
                        unreadable++;
                    }
                }
            }

            lock (_pendingLock)
            {
                rows.AddRange(_pending.Values.Where(row => row.Symbol == wanted && UtcDate(row.LastAt) == utcDate));
            }
        }
        finally
        {
            _fileGate.Release();
        }

        var matching = rows.Where(row => EventTypeOf(row.Field) == eventType).OrderByDescending(static row => row.LastAt).ToArray();
        return new SourceAgreementSavedHistory(matching.Length, unreadable, matching.Take(MaxRows).ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        await FlushAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    private async Task WriteLoopAsync(TimeSpan interval, TimeProvider timeProvider)
    {
        using var timer = new PeriodicTimer(interval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                try
                {
                    await FlushAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error(ex, "Saving provider differences failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal writes what is still pending.
        }
    }

    /// <summary>Once a UTC day, deletes the day files past the period kept. Other files are left alone.</summary>
    private void DeleteOldDays()
    {
        var today = UtcDate(_time.GetUtcNow());
        if (_cleanedOn == today || !Directory.Exists(_directory))
            return;

        _cleanedOn = today;
        foreach (var path in Directory.EnumerateFiles(_directory, "*.ndjson"))
        {
            if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                day > today.AddDays(-_daysKept))
                continue;

            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not delete the provider differences saved for {Date}", day);
            }
        }
    }

    private async Task AppendAsync(string path, IEnumerable<SourceAgreementSavedDifference> rows)
    {
        Directory.CreateDirectory(_directory);
        var text = new StringBuilder();
        await using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (stream.Length > 0)
        {
            // A line cut short by a crash must not swallow the next row.
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n')
                text.Append('\n');
        }

        foreach (var row in rows)
            text.Append(JsonSerializer.Serialize(row, ProviderDiscrepancyHistoryJsonContext.Default.SourceAgreementSavedDifference)).Append('\n');

        var start = stream.Length;
        stream.Seek(0, SeekOrigin.End);
        try
        {
            await stream.WriteAsync(Utf8.GetBytes(text.ToString())).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The caller retries these rows, so a partial write must not leave some of them behind.
            stream.SetLength(start);
            throw;
        }
    }

    private void Remember(SourceAgreementSavedDifference row, DateTimeOffset observedAt, DateTimeOffset receivedAt)
    {
        if (row.Informational || row.RelativeDifferencePercent is not { } difference || row.Field is not ("Price" or "BidPrice" or "AskPrice"))
            return;

        if (!_recent.TryGetValue(row.Symbol, out var queue))
            _recent[row.Symbol] = queue = new Queue<RecentProviderDifference>();
        queue.Enqueue(new RecentProviderDifference(row.Field, row.Provider1, row.Provider2, difference, observedAt.ToUniversalTime(), receivedAt));
        while (queue.Count > MaxRecentPerSymbol || queue.Peek().ReceivedAt < receivedAt - RecentWindow)
            queue.Dequeue();
    }

    /// <summary>Drops what fell out of the window for symbols that have gone quiet. Called under the lock.</summary>
    private void ForgetOldRecent(DateTimeOffset now)
    {
        foreach (var (symbol, queue) in _recent.ToArray())
        {
            while (queue.Count > 0 && queue.Peek().ReceivedAt < now - RecentWindow)
                queue.Dequeue();
            if (queue.Count == 0)
                _recent.Remove(symbol);
        }
    }

    private static void Merge(Dictionary<Key, SourceAgreementSavedDifference> rows, SourceAgreementSavedDifference next)
    {
        var key = new Key(next.Symbol, next.Field, next.Provider1, next.Provider2, next.Informational, UtcDate(next.LastAt));
        if (!rows.TryGetValue(key, out var held))
        {
            rows[key] = next;
            return;
        }

        var larger = (next.RelativeDifferencePercent ?? 0m) > (held.RelativeDifferencePercent ?? 0m) ? next : held;
        rows[key] = larger with
        {
            FirstAt = held.FirstAt < next.FirstAt ? held.FirstAt : next.FirstAt,
            LastAt = held.LastAt > next.LastAt ? held.LastAt : next.LastAt,
            Occurrences = held.Occurrences + next.Occurrences
        };
    }

    private static SourceAgreementSavedDifference ToRow(ProviderDiscrepancy discrepancy)
    {
        // Provider order follows arrival, so the same pair can appear either way round.
        var swap = string.CompareOrdinal(discrepancy.Provider1, discrepancy.Provider2) > 0;
        var first = discrepancy.Inputs?.FirstValue.ToString(CultureInfo.InvariantCulture) ?? discrepancy.Value1;
        var second = discrepancy.Inputs?.SecondValue.ToString(CultureInfo.InvariantCulture) ?? discrepancy.Value2;
        var at = discrepancy.Timestamp.ToUniversalTime();
        return new SourceAgreementSavedDifference(
            Symbol: discrepancy.Symbol.Trim().ToUpperInvariant(),
            Field: discrepancy.Field,
            Provider1: swap ? discrepancy.Provider2 : discrepancy.Provider1,
            Provider2: swap ? discrepancy.Provider1 : discrepancy.Provider2,
            FirstAt: at,
            LastAt: at,
            Occurrences: 1,
            LargestAt: at,
            Value1: swap ? second : first,
            Value2: swap ? first : second,
            RelativeDifferencePercent: discrepancy.RelativeDifferencePercent is { } relative
                ? Math.Round(relative, 6, MidpointRounding.ToEven) : null,
            TolerancePercent: discrepancy.PolicyResolution is { } resolution
                ? SourceAgreementProjector.ToleranceFor(discrepancy.Field, resolution.Tolerances) : null,
            Severity: discrepancy.Severity.ToString(),
            Informational: discrepancy.IsInformational);
    }

    private static string EventTypeOf(string field) => field is "BidPrice" or "AskPrice" ? "Quote" : "Trade";

    private static DateOnly UtcDate(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime);

    private string PathFor(DateOnly date) =>
        Path.Combine(_directory, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".ndjson");

    private readonly record struct Key(
        string Symbol, string Field, string Provider1, string Provider2, bool Informational, DateOnly UtcDate);
}

/// <summary>One price difference held in memory for the order path.</summary>
/// <param name="Field">Price, BidPrice or AskPrice.</param>
/// <param name="Provider1">First provider, in ordinal order.</param>
/// <param name="Provider2">Second provider, in ordinal order.</param>
/// <param name="RelativeDifferencePercent">Absolute difference over the larger value, in percent.</param>
/// <param name="ObservedAt">The compared observation's time on the provider's clock; evidence only.</param>
/// <param name="ReceivedAt">When this host received the difference, on <see cref="ProviderDiscrepancyHistory.Clock"/>.</param>
internal readonly record struct RecentProviderDifference(
    string Field, string Provider1, string Provider2, decimal RelativeDifferencePercent, DateTimeOffset ObservedAt, DateTimeOffset ReceivedAt);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SourceAgreementSavedDifference))]
internal sealed partial class ProviderDiscrepancyHistoryJsonContext : JsonSerializerContext;
