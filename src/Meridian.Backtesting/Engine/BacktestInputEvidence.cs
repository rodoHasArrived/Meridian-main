using System.Security.Cryptography;
using System.Text;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Ledger;
using Meridian.Platform.Scheduling;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;

namespace Meridian.Backtesting.Engine;

/// <summary>Records replayed session dates and bar sources and verifies optional ingestion receipts.</summary>
internal sealed class BacktestInputEvidence(
    string dataRoot, HistoricalSessionScheduleResolver scheduleResolver,
    DateTimeOffset? receivedThrough = null, ResearchWorkingSetManifest? workingSet = null,
    ReplayBarFingerprint? replayBars = null)
{
    private static readonly TimeZoneInfo UsEquitiesTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>
    /// First day the run reads, including the warm-up it kept. A download of a whole adjusted series
    /// replaces the stored bars only when it covers every session from this day.
    /// </summary>
    internal DateOnly? ReplayFrom { get; set; }

    /// <summary>The selected range has a partial restatement on an undeclared price basis.</summary>
    internal bool HasUnresolvedPriceBasis { get; private set; }

    /// <summary>
    /// The name a recorded source is counted and matched under: trimmed and upper-cased, with a
    /// missing source reading as <see cref="MarketDataSources.Unknown"/>.
    /// </summary>
    internal static string SourceLabel(string? source) =>
        MarketDataSources.IsMissing(source) ? MarketDataSources.Unknown : source!.Trim().ToUpperInvariant();

    private readonly BackfillBatchStore _batches = new BackfillStatusStore(dataRoot).Batches;
    private readonly DateTimeOffset _capturedAt = DateTimeOffset.UtcNow;
    private readonly Dictionary<string, VerifiedBatch?> _batchCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<DateOnly>> _observedDates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Symbol, string Source), long> _sourceCounts = new();
    private readonly Dictionary<(string Symbol, string Source), long> _warmupSourceCounts = new();
    private readonly HashSet<string> _unverified = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BackfillBatchReceipt> _consumedRevisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset At, JournalEvidenceReference Reference)?> _lastPriceEvidence = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<MarketDataInputEvidence> Inputs)> _lastPriceInputs = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<MarketDataInputEvidence> _currentInputs = [];
    private MarketEvent? _currentEvent;
    private JournalEvidenceReference? _currentEvidence;

    /// <summary>One sentence per instrument and granularity of stored bars the replay left out.</summary>
    public IReadOnlyList<string> ExclusionWarnings => _otherVersions.Count == 0 && _afterCutoff.Count == 0 && _undated.Count == 0 ? _exclusions :
    [
        .. _exclusions,
        .. _afterCutoff.Select(row => FormattableString.Invariant(
            $"{row.Value} stored records for {row.Key} were left out: they were received after the data cutoff, {receivedThrough:u}.")),
        .. _undated.Select(static row => FormattableString.Invariant(
            $"{row.Value} stored records for {row.Key} have no receipt time. They were read, but may have been stored after the data cutoff.")),
        .. _otherVersions.OrderBy(static row => row.Key.Symbol, StringComparer.Ordinal).ThenBy(static row => row.Key.Reason)
            .Select(static row => row.Key.Reason switch
            {
                BarVersionSetAside.Superseded => FormattableString.Invariant($"{row.Value} stored bars for {row.Key.Symbol} were set aside: the source later reported other values, and the latest were used."),
                BarVersionSetAside.OpenSession => FormattableString.Invariant($"{row.Value} observations for {row.Key.Symbol} were received while the daily window was open and cannot supply a daily close."),
                BarVersionSetAside.SeriesReplaced => FormattableString.Invariant($"{row.Value} earlier versions of stored bars for {row.Key.Symbol} were set aside: the whole adjusted series was downloaded again, and the new values were used for every session."),
                BarVersionSetAside.NotInSeries => FormattableString.Invariant($"{row.Value} stored bars for {row.Key.Symbol} were left out: the whole adjusted series was downloaded again, and the source did not return them."),
                _ => FormattableString.Invariant($"{row.Value} later versions of stored bars for {row.Key.Symbol} were set aside: adjusted or undeclared prices keep their original version, so that one series does not mix two price scales.")
            })
    ];

    private readonly List<string> _exclusions = [];
    private SeriesDownloads? _downloads;
    private readonly Dictionary<(string Symbol, BarVersionSetAside Reason), long> _otherVersions = [];
    private readonly SortedDictionary<string, long> _afterCutoff = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, long> _undated = new(StringComparer.Ordinal);
    private DateTimeOffset _latestReceipt;
    private DateTimeOffset? _sharedReadAt;
    private readonly SortedSet<string> _excludedSymbols = new(StringComparer.OrdinalIgnoreCase);

    public void RecordExcluded(IEnumerable<NonDailyBarExclusion> exclusions)
    {
        foreach (var row in exclusions)
        {
            _excludedSymbols.Add(row.Symbol);
            _exclusions.Add(FormattableString.Invariant(
                $"{row.Bars} {row.Granularity.ToDisplayName()} bars stored for {row.Symbol} were left out: the replay reads daily bars."));
        }
    }

    /// <summary>A study reads its bars once, so a later run of it knows only what was stored by then.</summary>
    public void RecordSharedRead(DateTimeOffset readAt)
    {
        if (_sharedReadAt is null || readAt < _sharedReadAt)
            _sharedReadAt = readAt;
    }

    /// <summary>What the run's data reached. Bars downloaded while it was reading may fall on either side.</summary>
    internal DateTimeOffset ReceivedThrough()
    {
        if (receivedThrough is { } cutoff)
            return cutoff.ToUniversalTime();
        return _latestReceipt > ReadAt ? _latestReceipt : ReadAt;
    }

    private DateTimeOffset ReadAt => _sharedReadAt < _capturedAt ? _sharedReadAt.Value : _capturedAt;

    /// <summary>Leaves out what was received after the data cutoff, before any version of a bar is chosen.</summary>
    public async IAsyncEnumerable<MarketEvent> ReceivedByCutoffAsync(
        IAsyncEnumerable<MarketEvent> events, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in events.WithCancellation(ct).ConfigureAwait(false))
        {
            if (receivedThrough is { } cutoff)
            {
                var counts = item.ReceivedAtUtc > cutoff ? _afterCutoff : item.ReceivedAtUtc == default ? _undated : null;
                if (counts is not null)
                {
                    var symbol = item.EffectiveSymbol.ToUpperInvariant();
                    counts[symbol] = counts.GetValueOrDefault(symbol) + 1;
                }

                if (item.ReceivedAtUtc > cutoff)
                    continue;
            }

            if (item.ReceivedAtUtc > _latestReceipt)
                _latestReceipt = item.ReceivedAtUtc;
            yield return item;
        }
    }

    // Only completed downloads can name values that this run could have captured.
    private SeriesDownloads Downloads => _downloads ??= workingSet?.OpenSeriesDownloads(dataRoot, receivedThrough ?? ReadAt)
        ?? new SeriesDownloads(dataRoot, receivedThrough ?? ReadAt);

    // A new Monday can belong to the job that repriced Tuesday. Discover
    // conflicts in the pinned observations before the strategy sees Monday.
    // The normal pass records the exclusions and receipt counters exactly once.
    internal async Task InspectAdjustedVersionsAsync(IAsyncEnumerable<MarketEvent> rows, CancellationToken ct)
    {
        var window = new List<MarketEvent>();
        await foreach (var item in rows.WithCancellation(ct).ConfigureAwait(false))
        {
            if (!HistoricalBarVersions.RequiresSeriesEvidence(item)
                || receivedThrough is { } cutoff && item.ReceivedAtUtc > cutoff)
                continue;
            if (window.Count > 0 && window[0].Timestamp != item.Timestamp)
            {
                await InspectWindowAsync().ConfigureAwait(false);
                window.Clear();
            }
            window.Add(item);
        }
        await InspectWindowAsync().ConfigureAwait(false);

        async Task InspectWindowAsync()
        {
            if (window.Count > 1)
                await HistoricalBarVersions.SelectAsync(window, Downloads, ReplayFrom ?? DateOnly.MinValue, null, ct).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<MarketEvent> VerifyAsync(
        IAsyncEnumerable<MarketEvent> events, [EnumeratorCancellation] CancellationToken ct)
    {
        // All equal-time candidates are known before choosing a retained revision. Otherwise
        // file enumeration order decides which quality assessment accompanies an identical bar.
        var window = new List<MarketEvent>();
        DateTimeOffset? timestamp = null;
        await foreach (var item in events.WithCancellation(ct).ConfigureAwait(false))
        {
            if (timestamp.HasValue && timestamp != item.Timestamp)
            {
                await foreach (var verified in VerifyWindowAsync(window, ct).ConfigureAwait(false))
                    yield return verified;
                window.Clear();
            }
            timestamp = item.Timestamp;
            window.Add(item);
        }
        if (window.Count > 0)
            await foreach (var verified in VerifyWindowAsync(window, ct).ConfigureAwait(false))
                yield return verified;
    }

    private async IAsyncEnumerable<MarketEvent> VerifyWindowAsync(IReadOnlyList<MarketEvent> window,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Without a start date nothing shows that a download covers the whole replay.
        window = await HistoricalBarVersions.SelectAsync(window, Downloads, ReplayFrom ?? DateOnly.MinValue, (item, reason) =>
        {
            if (reason == BarVersionSetAside.PartialRestatement && item.Payload is HistoricalBar { PriceBasis: HistoricalPriceBasis.Unknown })
                HasUnresolvedPriceBasis = true;
            var key = (item.EffectiveSymbol.ToUpperInvariant(), reason);
            _otherVersions[key] = _otherVersions.GetValueOrDefault(key) + 1;
        }, ct).ConfigureAwait(false);
        // A daily session often has just one bar. After version selection, a lone bar
        // without a batch receipt has neither a receipt to verify nor a duplicate to resolve.
        if (window.Count == 1 && window[0] is { Payload: HistoricalBar, BackfillRevisionId: null } bar)
        {
            yield return bar;
            yield break;
        }

        var selected = new Dictionary<(string Source, string Feed, string Instrument, string Hash), MarketEvent>();
        var order = new List<(MarketEvent Item, (string Source, string Feed, string Instrument, string Hash)? Key)>();
        var streaming = window.Where(AggregateRevision.IsStreaming).ToArray();
        var current = streaming.Length == 0 ? null : AggregateRevision.Current(streaming).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var item in window)
        {
            if (current is not null && AggregateRevision.IsStreaming(item) && !current.Remove(item))
                continue;
            if (item.BackfillRevisionId is not { } id)
            {
                order.Add((item, null));
                continue;
            }
            var retained = await ReadBatchAsync(id, ct).ConfigureAwait(false);
            if (retained is not null &&
                string.Equals(retained.Receipt.Instrument, item.Symbol, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(retained.Receipt.ServingProvider, item.Source, StringComparison.OrdinalIgnoreCase) &&
                item.Payload is HistoricalBar or AggregateBarPayload)
            {
                var hash = BackfillBatchRevision.HashRow(item);
                if (retained.RowHashes.Contains(hash))
                {
                    var key = (retained.Receipt.ServingProvider!, retained.Receipt.Feed, retained.Receipt.Instrument, hash);
                    if (!selected.TryGetValue(key, out var previous))
                    {
                        selected.Add(key, item);
                        order.Add((item, key));
                    }
                    else
                    {
                        var earlier = await ReadBatchAsync(previous.BackfillRevisionId!, ct).ConfigureAwait(false);
                        if (earlier?.Receipt.TickerWindow != retained.Receipt.TickerWindow)
                            throw new InvalidDataException($"Conflicting ticker windows for {item.Symbol}. Replay requires the original acquisition revision.");
                        if (StringComparer.Ordinal.Compare(item.BackfillRevisionId, previous.BackfillRevisionId) < 0)
                            selected[key] = item;
                    }
                    continue;
                }
            }
            _unverified.Add(item.EffectiveSymbol);
            // Never re-label a rejected historical aggregate as an ordinary stream publication.
            if (item.Payload is not AggregateBarPayload)
                order.Add((item with { BackfillRevisionId = null }, null));
        }
        // The same bar can be stored by a scheduled backfill and by another load of the same source.
        // An identical copy is one observation; different sources stay separate, because choosing
        // between them is the caller's decision. Versions of one bar were resolved above.
        var resolved = order.Select(item => item.Key is { } key ? selected[key] : item.Item).ToArray();
        if (resolved.Length > 1)
        {
            foreach (var source in resolved.Where(static item => item.Payload is HistoricalBar)
                .GroupBy(static item => (item.EffectiveSymbol.ToUpperInvariant(), SourceLabel(item.Source))))
            {
                if (HistoricalBarVersions.ProjectionProblem(source.Select(static item => (HistoricalBar)item.Payload)) is { } problem)
                    throw new InvalidDataException(problem);
            }
        }
        var seen = resolved.Length > 1
            ? resolved.Where(static item => item.BackfillRevisionId is not null).Select(BarContent).OfType<BarIdentity>().ToHashSet()
            : [];
        foreach (var item in resolved)
        {
            if (resolved.Length > 1 && item.BackfillRevisionId is null && BarContent(item) is { } content && !seen.Add(content))
                continue;
            yield return item;
        }
    }

    private sealed record BarIdentity(string Symbol, string Source, DateOnly Session, decimal Open, decimal High,
        decimal Low, decimal Close, long Volume, HistoricalPriceBasis Basis, bool? IsAdjusted, string Measurements);

    private static BarIdentity? BarContent(MarketEvent item) => item.Payload is HistoricalBar bar
        ? new(item.EffectiveSymbol.ToUpperInvariant(), SourceLabel(item.Source), bar.SessionDate, bar.Open, bar.High,
            bar.Low, bar.Close, bar.Volume, bar.PriceBasis, bar.IsAdjusted, bar.MeasurementIdentitySuffix())
        : null;

    public void InvalidatePrice(string symbol)
    {
        _lastPriceInputs.Remove(symbol);
        _lastPriceEvidence.Remove(symbol);
    }

    /// <param name="warmup">The event precedes the window: its source is counted, but it covers no session of the run.</param>
    public void Observe(MarketEvent item, bool revision = false, bool marksPrice = true, bool warmup = false)
    {
        _currentEvent = item;
        _currentEvidence = null;
        var symbol = item.EffectiveSymbol;
        var input = new MarketDataInputEvidence(ProviderId: item.Source,
            EventReference: FormattableString.Invariant($"{item.Source}:{symbol}:{item.Type}:{item.Sequence}:{item.Timestamp:O}"),
            ObservedAt: item.Timestamp);
        DateOnly? date = item.Payload switch
        {
            HistoricalBar bar => bar.SessionDate,
            AggregateBarPayload { Feed: "crypto:live" or "forex:live" } bar when item.Source == MarketDataSources.Polygon
                => DateOnly.FromDateTime(bar.StartTime.UtcDateTime),
            AggregateBarPayload { Feed: "stocks" or "stocks:live" or "stocks:delayed" or null } bar when item.Source == MarketDataSources.Polygon
                => UsEquityTradeDate.Resolve(bar.StartTime),
            AggregateBarPayload { Timeframe: AggregateTimeframe.Minute } bar when
                item.Source == MarketDataSources.Alpaca && UsEquityTradeDate.IsAlpacaStockFeed(bar.Feed)
                => UsEquityTradeDate.ResolveAlpaca(bar.StartTime),
            AggregateBarPayload bar => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.StartTime, UsEquitiesTimeZone).DateTime),
            _ => null
        };
        if (date is { } session)
        {
            if (!warmup)
            {
                if (!_observedDates.TryGetValue(symbol, out var dates))
                    _observedDates.Add(symbol, dates = []);
                dates.Add(session);
            }

            var source = SourceLabel(item.Source);
            var key = (Symbol: symbol.Trim().ToUpperInvariant(), Source: source);
            replayBars?.Observe(item, key.Symbol, source, warmup ? "warmup" : "strategy", revision);
            if (!revision)
            {
                _sourceCounts[key] = _sourceCounts.GetValueOrDefault(key) + 1;
                if (warmup)
                    _warmupSourceCounts[key] = _warmupSourceCounts.GetValueOrDefault(key) + 1;
            }
        }

        if (item.Payload is Trade { Origin: { AmendmentId: { } amendment } origin })
        {
            input = input with
            {
                EventReference = $"corrected-trade://{item.Source}/{symbol}/{amendment}",
                ContentHash = amendment,
                DatasetId = origin.Feed,
                // An early amendment is unresolved until its original has arrived.
                ObservedAt = origin.AmendmentKnownAt is { } known && known > item.Timestamp ? known : item.Timestamp
            };
        }

        if (AggregateRevision.IsStreaming(item))
        {
            var publication = AggregateRevision.From(item);
            input = input with
            {
                EventReference = $"aggregate://{publication.WindowId}/{publication.RevisionId}/{publication.RetainedEventId}",
                ContentHash = publication.ContentHash,
                DatasetId = ((AggregateBarPayload)item.Payload).Feed,
                ObservedAt = publication.ObservedAt == default ? item.Timestamp : publication.ObservedAt
            };
        }

        if (item.BackfillRevisionId is { } id && _batchCache.GetValueOrDefault(id) is { } batch)
        {
            var receipt = batch.Receipt;
            input = (receipt.InputEvidence ?? input) with
            {
                ProviderId = receipt.ServingProvider,
                EventReference = input.EventReference,
                ObservedAt = item.Timestamp,
                BackfillRevisionId = receipt.RevisionId,
                ContentHash = receipt.ContentHash,
                DatasetId = receipt.Feed
            };
            _consumedRevisions.TryAdd(id, receipt);
            _currentEvidence = new JournalEvidenceReference(
                id, $"backfill://batches/{id}", "Backfill batch", receipt.ServingProvider!,
                _capturedAt, "Meridian backtest", SubjectId: symbol, ContentHash: receipt.ContentHash,
                SourceReference: id, EffectiveDate: date, SubjectType: "Instrument");
        }

        input = MarketDataInputEvidenceTags.ForObservation(input, date ??
            (item.Payload as Trade)?.Origin?.TradingDate ?? DateOnly.FromDateTime(item.Timestamp.UtcDateTime));
        _currentInputs = MarketDataInputEvidenceTags.Freeze([input])!;
        if (marksPrice && item.Payload is (HistoricalBar or Trade or BboQuotePayload { IsTwoSided: true } or AggregateBarPayload or LOBSnapshot))
        {
            _lastPriceInputs[symbol] = (item.Timestamp, _currentInputs);
            // A later unstamped mark cannot inherit evidence from a previous backfilled price.
            _lastPriceEvidence[symbol] = _currentEvidence is { } evidence ? (item.Timestamp, evidence) : null;
        }
    }

    public IReadOnlyList<JournalEvidenceReference> PriceEvidence(string symbol, DateTimeOffset priceTimestamp)
    {
        if (_currentEvent is { } observed && observed.Timestamp == priceTimestamp &&
            string.Equals(observed.EffectiveSymbol, symbol, StringComparison.OrdinalIgnoreCase))
            return _currentEvidence is { } evidence ? [evidence] : [];

        return _lastPriceEvidence.GetValueOrDefault(symbol) is { } item && item.At <= priceTimestamp
            ? [item.Reference] : [];
    }

    public IReadOnlyList<MarketDataInputEvidence> PriceInputEvidence(string symbol, DateTimeOffset priceTimestamp)
    {
        if (_currentEvent is { } observed && observed.Timestamp == priceTimestamp &&
            string.Equals(observed.EffectiveSymbol, symbol, StringComparison.OrdinalIgnoreCase))
            return _currentInputs;
        return _lastPriceInputs.TryGetValue(symbol, out var mark) && mark.At <= priceTimestamp ? mark.Inputs : [];
    }

    public async Task<BacktestInputCoverage> CompleteAsync(
        IReadOnlyCollection<string> requiredInstruments, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var instruments = new List<BacktestInstrumentCoverage>();
        foreach (var instrument in requiredInstruments.Where(static symbol => !string.IsNullOrWhiteSpace(symbol))
                     .Select(static symbol => symbol.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var schedule = await scheduleResolver.ResolveAsync(instrument, from, to, ct).ConfigureAwait(false);
            var dates = _observedDates.GetValueOrDefault(instrument) ?? [];
            var missing = schedule?.Sessions.Where(date => !dates.Contains(date)).ToArray() ?? [];
            var status = missing.Length > 0 ? "Incomplete"
                : schedule is null || _unverified.Contains(instrument) ? "Unknown"
                : "Complete";
            instruments.Add(new BacktestInstrumentCoverage(instrument, status, schedule?.Calendar,
                schedule is null ? dates.Count : schedule.Sessions.Count - missing.Length,
                schedule?.Sessions.Count, missing));
        }

        return new BacktestInputCoverage(1m, instruments,
            _consumedRevisions.Values.OrderBy(static receipt => receipt.RevisionId, StringComparer.Ordinal)
                .Select(static receipt => new BacktestDataRevision(receipt.RevisionId, receipt.ContentHash,
                    receipt.ServingProvider!, receipt.Instrument, receipt.Granularity)).ToArray())
        {
            SourceMix = _sourceCounts.Count > 0
                ? _sourceCounts.OrderBy(static item => item.Key.Symbol, StringComparer.Ordinal)
                    .ThenBy(static item => item.Key.Source, StringComparer.Ordinal)
                    .Select(static item => new BacktestSourceCount(item.Key.Symbol, item.Key.Source, item.Value)).ToArray()
                : null,
            DataReceivedThroughUtc = ReceivedThrough(),
            WarmupSourceMix = _warmupSourceCounts
                .Select(static item => new BacktestSourceCount(item.Key.Symbol, item.Key.Source, item.Value)).ToArray(),
            NonDailyBarSymbols = _excludedSymbols.ToArray()
        };
    }

    private async Task<VerifiedBatch?> ReadBatchAsync(string id, CancellationToken ct)
    {
        if (_batchCache.TryGetValue(id, out var retained))
            return retained;

        VerifiedBatch? verified = null;
        try
        {
            if (Sha256Digest.IsCanonical(id) && await _batches.ReadAsync(id, ct).ConfigureAwait(false) is { } batch)
                verified = new VerifiedBatch(batch.Receipt, batch.RowHashes.ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Availability of a receipt is separate from availability of the bar itself.
        }

        _batchCache[id] = verified;
        return verified;
    }

    private sealed record VerifiedBatch(BackfillBatchReceipt Receipt, HashSet<string> RowHashes);
}

/// <summary>
/// Optional, bounded-memory evidence for project attempts. Source counts and ingestion
/// receipts alone cannot identify a changed value in an unversioned local import.
/// Bind the exact replay order, role, effective symbol and provider to the storage row hash.
/// </summary>
internal sealed class ReplayBarFingerprint : IDisposable
{
    private readonly IncrementalHash _digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _observed;

    // Populated by the engine's existing mixed-basis check. The shared SDK coverage contract
    // remains round-trippable and ordinary backtests need no additional collection.
    internal Dictionary<string, HistoricalPriceBasis> PriceBases { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal void Observe(MarketEvent item, string symbol, string source, string role, bool revision = false)
    {
        if (!_observed)
        {
            _digest.AppendData("meridian.replay-bars.v1|"u8);
            _observed = true;
        }
        var row = BackfillBatchRevision.HashRow(item);
        var entry = FormattableString.Invariant(
            $"{role}|{revision}|{item.Timestamp.UtcTicks}|{symbol.Length}:{symbol}|{source.Length}:{source}|{row}|");
        _digest.AppendData(Encoding.UTF8.GetBytes(entry));
    }

    internal string? Current => _observed ? Convert.ToHexStringLower(_digest.GetCurrentHash()) : null;

    public void Dispose() => _digest.Dispose();
}
