using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.RuleEvaluation;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Services;

/// <summary>
/// Retains one run's decision trace in an <see cref="IStrategyDecisionTraceStore"/> as the
/// strategy records it. Each <see cref="CaptureAsync"/> appends only the decisions that are new or
/// changed since the last capture, so a host that captures after every strategy callback keeps
/// the trace up to its last decision when it crashes.
/// </summary>
/// <remarks>
/// <para>
/// The history is bounded twice: by <see cref="MaxLines"/> decision lines and by
/// <see cref="MaxBytes"/> bytes of history, both counted across activations. Each line re-states
/// the whole record version, so the line count alone would not bound the file. When either cap is
/// reached, one truncation marker is appended and nothing later is retained. The marker is what
/// tells a reader the trace is incomplete; there is no silent cap. A host can also stop the
/// capture with <see cref="AbandonAsync"/>, which appends the same marker with its reason.
/// </para>
/// <para>Not thread-safe; the run's event loop owns it.</para>
/// </remarks>
public sealed class StrategyDecisionTraceCapture
{
    /// <summary>Decision lines retained per run before the truncation marker.</summary>
    public const int DefaultMaxLines = 20_000;

    /// <summary>Bytes of decision history retained per run before the truncation marker.</summary>
    public const long DefaultMaxBytes = 64L * 1024 * 1024;

    private readonly IStrategyDecisionTraceStore _store;
    private readonly Func<Guid, (string? ClientOrderId, Guid? IntentId)>? _orderLink;
    private readonly TimeProvider _time;
    private readonly Dictionary<Guid, StrategyDecisionRecord> _retained = [];
    private long _sequence;
    private int _decisionLines;
    private long _bytes;
    private bool _truncated;

    private StrategyDecisionTraceCapture(
        IStrategyDecisionTraceStore store,
        string runId,
        Func<Guid, (string? ClientOrderId, Guid? IntentId)>? orderLink,
        int maxLines,
        long maxBytes,
        TimeProvider time,
        StrategyDecisionTraceLoad existing)
    {
        _store = store;
        RunId = runId;
        _orderLink = orderLink;
        MaxLines = maxLines;
        MaxBytes = maxBytes;
        _time = time;
        _decisionLines = Math.Max(0, existing.RetainedLines - (existing.IsTruncated ? 1 : 0));
        _sequence = existing.RetainedLines + existing.UnreadableLines;
        _bytes = Math.Max(0L, existing.RetainedBytes);
        _truncated = existing.IsTruncated;
    }

    /// <summary>The run whose trace this capture retains.</summary>
    public string RunId { get; }

    /// <summary>Decision lines retained for the run before the truncation marker.</summary>
    public int MaxLines { get; }

    /// <summary>Bytes of decision history retained for the run before the truncation marker.</summary>
    public long MaxBytes { get; }

    /// <summary>
    /// True once the run reached a cap or the capture was abandoned, and the marker was appended
    /// (or its append was attempted).
    /// </summary>
    public bool IsTruncated => _truncated;

    /// <summary>
    /// Opens the capture for <paramref name="runId"/>, continuing a history earlier activations of
    /// the run retained.
    /// </summary>
    /// <param name="orderLink">
    /// The OMS identities the host uses for a strategy order id: its client order id and, when the
    /// host submits governed intents, the intent id. Null for a host without an OMS (a backtest).
    /// </param>
    public static async Task<StrategyDecisionTraceCapture> OpenAsync(
        IStrategyDecisionTraceStore store,
        string runId,
        Func<Guid, (string? ClientOrderId, Guid? IntentId)>? orderLink = null,
        int maxLines = DefaultMaxLines,
        TimeProvider? time = null,
        CancellationToken ct = default,
        long maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLines, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1L);
        var existing = await store.LoadAsync(runId, ct).ConfigureAwait(false);
        return new StrategyDecisionTraceCapture(
            store, runId, orderLink, maxLines, maxBytes, time ?? TimeProvider.System, existing);
    }

    /// <summary>
    /// Retains the decision trace of a finished run in one append. Returns false, retaining
    /// nothing, when <paramref name="strategy"/> records no decisions.
    /// </summary>
    public static async Task<bool> RetainCompletedAsync(
        IStrategyDecisionTraceStore store,
        string runId,
        object strategy,
        int maxLines = DefaultMaxLines,
        CancellationToken ct = default,
        long maxBytes = DefaultMaxBytes)
    {
        if (strategy is not IStrategyDecisionTraceSource source)
            return false;
        var capture = await OpenAsync(store, runId, orderLink: null, maxLines, ct: ct, maxBytes: maxBytes).ConfigureAwait(false);
        await capture.CaptureAsync(source, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Appends every decision of <paramref name="source"/> that is new or changed since the last
    /// capture, oldest first. Returns the number of decision lines appended.
    /// </summary>
    /// <remarks>
    /// Nothing is marked retained until the append succeeds, so a failed capture is retried in
    /// full by the next one.
    /// </remarks>
    public async Task<int> CaptureAsync(IStrategyDecisionTraceSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_truncated)
            return 0;

        List<StrategyDecisionRecord>? changed = null;
        foreach (var record in source.DecisionTraces)
        {
            // A recorder replaces a record when it changes, so reference identity is exact.
            if (_retained.TryGetValue(record.SignalId, out var previous) && ReferenceEquals(previous, record))
                continue;
            (changed ??= []).Add(record);
        }

        if (changed is null)
            return 0;

        var room = Math.Max(0, MaxLines - _decisionLines);
        var capturedAt = _time.GetUtcNow();
        var lines = new List<StoredStrategyDecisionTrace>(Math.Min(room, changed.Count) + 1);
        var sequence = _sequence;
        var bytes = _bytes;
        string? capReached = null;
        foreach (var record in changed)
        {
            if (lines.Count >= room)
            {
                capReached = string.Create(CultureInfo.InvariantCulture, $"{MaxLines} decision line(s)");
                break;
            }

            var (clientOrderId, intentId) = record.OrderId is { } orderId && _orderLink is not null
                ? _orderLink(orderId)
                : (null, null);
            var line = new StoredStrategyDecisionTrace(
                StoredStrategyDecisionTraceKinds.Decision, RunId, sequence + 1, capturedAt, record, clientOrderId, intentId);
            var size = MeasureLine(line);
            if (bytes + size > MaxBytes)
            {
                capReached = string.Create(CultureInfo.InvariantCulture, $"{MaxBytes} byte(s) of decision history");
                break;
            }

            lines.Add(line);
            sequence++;
            bytes += size;
        }

        var take = lines.Count;
        if (capReached is not null)
        {
            var marker = Marker(sequence + 1, capturedAt, _decisionLines + take,
                $"The run reached its retention cap of {capReached}. Decisions and decision changes recorded after this point are not retained.");
            lines.Add(marker);
            sequence++;
            bytes += MeasureLine(marker);
        }

        await _store.AppendAsync(RunId, lines, ct).ConfigureAwait(false);

        _sequence = sequence;
        _bytes = bytes;
        _decisionLines += take;
        for (var index = 0; index < take; index++)
            _retained[changed[index].SignalId] = changed[index];
        if (capReached is not null)
        {
            _truncated = true;
            _retained.Clear();
        }

        return take;
    }

    /// <summary>
    /// Stops the capture: appends a truncation marker carrying <paramref name="reason"/> and retains
    /// nothing later. For a host that cannot keep capturing (a record that cannot be serialized, a
    /// trace source that throws), so the history says it is incomplete instead of ending silently.
    /// </summary>
    /// <remarks>The capture is stopped even when the marker cannot be appended.</remarks>
    public async Task AbandonAsync(string reason, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (_truncated)
            return;

        _truncated = true;
        _retained.Clear();
        var marker = Marker(_sequence + 1, _time.GetUtcNow(), _decisionLines,
            $"Decision trace capture stopped: {reason.Trim().TrimEnd('.')}. Decisions and decision changes recorded after this point are not retained.");
        await _store.AppendAsync(RunId, [marker], ct).ConfigureAwait(false);
        _sequence++;
        _bytes += MeasureLine(marker);
    }

    private StoredStrategyDecisionTrace Marker(long sequence, DateTimeOffset capturedAt, int retainedLines, string note) =>
        new(StoredStrategyDecisionTraceKinds.Truncated, RunId, sequence, capturedAt, Cap: retainedLines, Note: note);

    /// <summary>UTF-8 bytes the line takes in the history, its newline included.</summary>
    internal static long MeasureLine(StoredStrategyDecisionTrace line) =>
        JsonSerializer.SerializeToUtf8Bytes(line, StrategyDecisionTraceJsonContext.Default.StoredStrategyDecisionTrace).LongLength
        + Environment.NewLine.Length;
}
