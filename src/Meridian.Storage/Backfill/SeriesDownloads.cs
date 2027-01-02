using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using DailyRefreshOutcome = Meridian.Infrastructure.Adapters.Core.DailyRefreshOutcome;

namespace Meridian.Storage.Backfill;

/// <summary>What one request of a refreshing download returned for one adjusted series.</summary>
/// <param name="DownloadId">Requests of one download share it.</param>
/// <param name="From">First day asked for.</param>
/// <param name="To">Last day asked for.</param>
/// <param name="ReceivedAtUtc">When the request's bars had been stored.</param>
/// <param name="Rows">The values received per session (yyyy-MM-dd), as a shortened row hash. A bar that repeats the stored values is not stored again, but is listed here.</param>
public sealed record SeriesDownloadPart(
    string DownloadId, string Symbol, string Source, HistoricalPriceBasis PriceBasis, bool? IsAdjusted,
    DateOnly From, DateOnly To, DateTimeOffset ReceivedAtUtc, IReadOnlyDictionary<string, string> Rows)
{
    /// <summary>Legacy records have no feed and can only replace unattributed bars.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Feed { get; init; }

    /// <summary>The response combined populations, so this part establishes no whole-series coverage.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Mixed { get; init; }

    /// <summary>Only a fresh request with observed daily boundaries can establish coverage through the last closed day.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClosedDailyWindows { get; init; }

    /// <summary>A verified prefix can supply initial prices but cannot reprice a series while its tail is open.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OpenTail { get; init; }

    /// <summary>The complete date span requested across partitions, including any pending retry.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DailyRefreshScope? Scope { get; init; }

    /// <summary>
    /// A seal keeps hashes only inside its date range. Keep the last later
    /// date, without its price or hash, so clipping cannot authorize a split.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastReportedDayOutsideSeal { get; init; }

    /// <summary>Start of an incomplete refresh. Earlier copies of the same values predate this job.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? IncompleteSinceUtc { get; init; }

    /// <summary>First possible receipt for this refresh, including other partitions of the same job.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StartedAtUtc { get; init; }
}

/// <summary>An adjusted refresh cannot switch the series until the full requested population is known.</summary>
public sealed record DailyRefreshScope(DateOnly From, DateOnly To)
{
    /// <summary>
    /// A job ending on Saturday or Sunday may have no partition after Friday.
    /// Missing weekdays still require an explicit request, even on holidays.
    /// </summary>
    public bool HasWeekdayAfter(DateOnly through) => SeriesDownloads.UnrequestedWeekday(through, To.DayNumber);
}

/// <summary>
/// The downloads that fetched an adjusted series again, and which of them a reader may use. A source
/// restates a whole adjusted series after a split or dividend, so a reader takes the new values for
/// every session or for none: a download counts only when it covers everything the reader asks for.
/// </summary>
/// <param name="dataRoot">Root the bars are stored under.</param>
/// <param name="receivedThrough">
/// Leaves out downloads finished later: when a reader started reading, because a later download names
/// values it did not read, or the data cutoff of a rerun.
/// </param>
public sealed partial class SeriesDownloads(string dataRoot, DateTimeOffset? receivedThrough = null)
{
    private const int HashPrefixLength = 16;

    private readonly string _directory = Path.Combine(Path.GetFullPath(dataRoot), "_status", "series-downloads");
    private readonly ConcurrentDictionary<string, IReadOnlyList<SeriesDownloadPart>> _parts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(HistoricalSeriesKey Series, DateOnly From), SeriesDownload?> _chosen = new();
    private readonly ConcurrentDictionary<string, ILookup<(HistoricalSeriesKey Series, string Day), UnconfirmedRow>> _unconfirmed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<DateOnly, RejectedRestatements> _pending = new();

    // A chronological replay verifies one window at a time. Keep unresolved
    // scale changes with this reader, scoped to the same requested history.
    internal RejectedRestatements PendingRestatements(DateOnly from) =>
        _pending.GetOrAdd(from, _ => new(this));
    private readonly ILookup<string, SeriesDownloadPart>? _sealed;
    private readonly bool _legacySeal;

    internal SeriesDownloads(string dataRoot, DateTimeOffset receivedThrough, IReadOnlyList<SeriesDownloadPart>? snapshot)
        : this(dataRoot, receivedThrough)
    {
        _legacySeal = snapshot is null;
        _sealed = (snapshot ?? []).Where(part => part.ReceivedAtUtc <= receivedThrough)
            .ToLookup(static part => part.Symbol, StringComparer.Ordinal);
    }

    /// <summary>
    /// Records one request's bars, once they are stored. As-traded bars are left out: their latest
    /// version is always used.
    /// </summary>
    public Task RecordAsync(
        string downloadId, DateOnly from, DateOnly to, DateTimeOffset receivedAtUtc, IEnumerable<MarketEvent> bars, CancellationToken ct = default)
        => RecordPartAsync(downloadId, from, to, receivedAtUtc, bars, null, null, ct);

    /// <summary>Retains the job start so independently written sessions can be linked to this refresh.</summary>
    public Task RecordAsync(
        string downloadId, DateOnly from, DateOnly to, DateTimeOffset startedAtUtc,
        DateTimeOffset receivedAtUtc, IEnumerable<MarketEvent> bars, CancellationToken ct = default)
        => RecordPartAsync(downloadId, from, to, receivedAtUtc, bars, null, startedAtUtc, ct);

    /// <summary>
    /// Records a download with a verified set of closed daily windows. An open
    /// tail cannot switch the adjusted scale. The request still needs to cover
    /// every weekday through the provider's receipt date.
    /// </summary>
    public Task<DailyRefreshOutcome> RecordClosedDailyAsync(
        string downloadId, DateOnly from, DateOnly to, DateTimeOffset startedAtUtc,
        DateTimeOffset receivedAtUtc, IEnumerable<MarketEvent> bars, CancellationToken ct = default)
        => RecordPartAsync(downloadId, from, to, receivedAtUtc, bars, null, startedAtUtc, ct, closedDailyWindows: true);

    /// <summary>Retain the scope of the entire download with this part, before any later partition is known.</summary>
    public Task<DailyRefreshOutcome> RecordClosedDailyAsync(
        string downloadId, DateOnly from, DateOnly to, DateTimeOffset startedAtUtc,
        DateTimeOffset receivedAtUtc, IEnumerable<MarketEvent> bars, DailyRefreshScope scope, CancellationToken ct = default)
        => RecordPartAsync(downloadId, from, to, receivedAtUtc, bars, null, startedAtUtc, ct,
            closedDailyWindows: true, scope: scope);

    /// <summary>Retains the affected adjusted values even for a reader that never sees the conflicting session.</summary>
    public Task RecordIncompleteAsync(
        string downloadId, string symbol, DateOnly from, DateOnly to, DateTimeOffset startedAtUtc,
        DateTimeOffset receivedAtUtc, IEnumerable<MarketEvent> bars, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        return RecordPartAsync(downloadId, from, to, receivedAtUtc, bars, symbol.Trim().ToUpperInvariant(), startedAtUtc, ct);
    }

    private async Task<DailyRefreshOutcome> RecordPartAsync(
        string downloadId, DateOnly from, DateOnly to, DateTimeOffset receivedAtUtc,
        IEnumerable<MarketEvent> bars, string? incompleteSymbol, DateTimeOffset? startedAtUtc, CancellationToken ct,
        bool closedDailyWindows = false, DailyRefreshScope? scope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentNullException.ThrowIfNull(bars);
        if (startedAtUtc is { } started && (started == default || started > receivedAtUtc))
            throw new ArgumentOutOfRangeException(nameof(startedAtUtc));
        var incompleteSince = incompleteSymbol is null ? null : startedAtUtc;
        // A composite request can change serving provider between partitions.
        // The request bounds do not prove a complete download of each subset.
        var groups = bars.Select(static item => (Item: item, Key: HistoricalSeriesKey.Of(item)))
            .Where(static row => row.Key.HasValue)
            .GroupBy(static row => row.Key!.Value, static row => row.Item).ToArray();
        var populations = groups.CountBy(static group => group.Key.Symbol, StringComparer.Ordinal).ToDictionary();
        var marked = false;
        var outcome = DailyRefreshOutcome.Recorded;
        foreach (var series in groups)
        {
            if (series.Key.Basis == HistoricalPriceBasis.Raw || series.Key.Intraday is not null)
                continue;
            var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
            DateOnly? firstOpen = null;
            foreach (var item in series)
            {
                if (item.Payload is HistoricalBar { AggregateWindow.IsPartial: true } partial)
                {
                    if (!firstOpen.HasValue || partial.SessionDate < firstOpen)
                        firstOpen = partial.SessionDate;
                    continue;
                }
                var day = Day(((HistoricalBar)item.Payload).SessionDate);
                var value = ShortHash(item);
                if (!rows.TryAdd(day, value) && rows[day] != value)
                    throw new InvalidDataException("An adjusted download has incompatible values for a single session.");
            }
            var open = firstOpen.HasValue;
            var part = new SeriesDownloadPart(downloadId, series.Key.Symbol, series.Key.Source, series.Key.Basis, series.Key.IsAdjusted, from, to, receivedAtUtc, rows)
            {
                Feed = series.Key.Feed,
                ClosedDailyWindows = closedDailyWindows && !open && incompleteSymbol is null &&
                    series.Key.Source is MarketDataSources.Alpaca or MarketDataSources.Polygon &&
                    series.All(static row => row.Payload is HistoricalBar { AggregateWindow: { Session: "daily", IsPartial: false } }),
                Mixed = populations[series.Key.Symbol] > 1,
                OpenTail = open && (closedDailyWindows || incompleteSymbol is not null),
                Scope = scope,
                IncompleteSinceUtc = open && !closedDailyWindows ? startedAtUtc ?? receivedAtUtc : incompleteSince,
                StartedAtUtc = incompleteSymbol is null ? startedAtUtc : null
            };
            if (part.OpenTail || part.ClosedDailyWindows)
                part = await CheckPriceRangeAsync(series, part, firstOpen, startedAtUtc ?? receivedAtUtc, ct)
                    .ConfigureAwait(false);
            if (part.Mixed || NeedsRefresh(part))
                outcome = DailyRefreshOutcome.FullRefreshRequired;
            await StorePartAsync(part, ct).ConfigureAwait(false);
            marked |= series.Key.Symbol == incompleteSymbol;
        }
        if (incompleteSymbol is not null && !marked)
        {
            // Even a refused request with no rows disqualifies the other
            // partitions of this refresh for the same symbol.
            var marker = new SeriesDownloadPart(downloadId, incompleteSymbol, MarketDataSources.Unknown,
                HistoricalPriceBasis.Unknown, null, from, to, receivedAtUtc, new Dictionary<string, string>())
            { IncompleteSinceUtc = incompleteSince };
            await StorePartAsync(marker, ct).ConfigureAwait(false);
        }
        return outcome;
    }

    private sealed record UnconfirmedRow(HistoricalSeriesKey Series, string Day, string Hash, DateTimeOffset Since, DateTimeOffset Through);

    // Build once per symbol from the same (possibly sealed) evidence as
    // Find. A different worker may have written Wednesday before a partial
    // Monday response disqualified their job. Row order cannot resolve this.
    private IEnumerable<UnconfirmedRow> UnconfirmedRows(string symbol)
    {
        foreach (var job in _parts.GetValueOrDefault(symbol, []).GroupBy(static part => part.DownloadId, StringComparer.Ordinal))
        {
            if (job.Min(static part => part.IncompleteSinceUtc) is not { } since)
                continue;
            foreach (var part in job)
            {
                var series = new HistoricalSeriesKey(symbol, part.Source, part.PriceBasis, part.IsAdjusted, part.Feed, null);
                foreach (var row in part.Rows)
                    yield return new UnconfirmedRow(series, row.Key, row.Value, since, part.ReceivedAtUtc);
            }
        }
    }

    internal bool OnlyInIncompleteRefresh(HistoricalSeriesKey series, DateOnly session, MarketEvent item, SeriesDownload? accepted)
    {
        if (item.ReceivedAtUtc == default)
            return false;
        if (Blocked(series) is { } block && item.ReceivedAtUtc >= block.Since && session >= block.Scope.From)
            return true;
        var rows = _unconfirmed.GetOrAdd(series.Symbol,
            symbol => UnconfirmedRows(symbol).ToLookup(static row => (row.Series, row.Day)));
        if (rows.Count == 0)
            return false;
        var day = Day(session);
        foreach (var row in rows[(series, day)])
        {
            if (item.ReceivedAtUtc < row.Since || item.ReceivedAtUtc > row.Through || ShortHash(item) != row.Hash)
                continue;
            // An independent whole download can confirm a previously retained
            // value without producing another copy of the identical bar.
            return accepted is null || session > accepted.Through ||
                !accepted.Rows.TryGetValue(day, out var verified) || verified != row.Hash;
        }
        return false;
    }

    // A conflicting adjusted price disqualifies first appearances from the
    // same receipt or download. Later independent observations remain usable.
    internal sealed class RejectedRestatements(SeriesDownloads? downloads)
    {
        private readonly ConcurrentDictionary<(HistoricalSeriesKey Series, DateTimeOffset Receipt), byte> _receipts = new();
        private readonly ConcurrentDictionary<(HistoricalSeriesKey Series, string Job), DateTimeOffset> _jobs = new();
        private readonly ConcurrentDictionary<HistoricalSeriesKey, ILookup<string, SeriesDownloadPart>> _byDay = new();

        internal bool IsEmpty => _receipts.IsEmpty && _jobs.IsEmpty;

        internal void Record(HistoricalSeriesKey series, DateOnly session, MarketEvent item, DateTimeOffset baseline)
        {
            if (item.ReceivedAtUtc > baseline)
                _receipts.TryAdd((series, item.ReceivedAtUtc), 0);
            foreach (var part in MatchingParts(series, session, item))
            {
                // A subsequent job can report the same rejected value without
                // writing a second copy. Its own new rows are still affected.
                if (part.ReceivedAtUtc <= baseline)
                    continue;
                // Legacy manifests name the rows but have no start clock.
                // Keep observations that predate the first known repricing.
                var since = part.StartedAtUtc ?? (item.ReceivedAtUtc > baseline ? item.ReceivedAtUtc : baseline);
                _jobs.AddOrUpdate((series, part.DownloadId), since, (_, prior) => prior < since ? prior : since);
            }
        }

        internal bool Contains(HistoricalSeriesKey series, DateOnly session, MarketEvent item)
        {
            if (_receipts.ContainsKey((series, item.ReceivedAtUtc)))
                return true;
            return !_jobs.IsEmpty && _byDay.ContainsKey(series) && MatchingParts(series, session, item).Any(part =>
                _jobs.TryGetValue((series, part.DownloadId), out var since) && item.ReceivedAtUtc >= since);
        }

        // Only build this index for series with conflicting prices. The
        // reader supplies the same cutoff and sealed evidence used by Find.
        private IEnumerable<SeriesDownloadPart> MatchingParts(HistoricalSeriesKey series, DateOnly session, MarketEvent item)
        {
            if (downloads is null || !downloads._parts.TryGetValue(series.Symbol, out var parts) || parts.Count == 0)
                yield break;
            var byDay = _byDay.GetOrAdd(series, key => parts
                .Where(part => part.Source == key.Source && part.Feed == key.Feed && part.PriceBasis == key.Basis &&
                    part.IsAdjusted == key.IsAdjusted && !part.IncompleteSinceUtc.HasValue)
                .SelectMany(part => part.Rows.Keys.Select(day => (Day: day, Part: part)))
                .ToLookup(static row => row.Day, static row => row.Part, StringComparer.Ordinal));
            var date = Day(session);
            string? hash = null;
            foreach (var part in byDay[date])
            {
                if (part.ReceivedAtUtc < item.ReceivedAtUtc)
                    continue;
                if (part.Rows[date] == (hash ??= ShortHash(item)))
                    yield return part;
            }
        }
    }

    private Task StorePartAsync(SeriesDownloadPart part, CancellationToken ct) =>
        AtomicFileWriter.WriteAsync(
            Path.Combine(DirectoryFor(part.Symbol), $"{part.ReceivedAtUtc.UtcDateTime:yyyyMMdd'T'HHmmssfff}-{Guid.NewGuid():N}.json"),
            JsonSerializer.Serialize(part, BackfillStatusStoreJsonContext.Default.SeriesDownloadPart), ct);

    /// <summary>Reads the records of every symbol among <paramref name="events"/> that has adjusted bars.</summary>
    internal async Task LoadAsync(IEnumerable<MarketEvent> events, CancellationToken ct)
    {
        foreach (var item in events)
        {
            if (item.Payload is HistoricalBar { AggregateWindow.IsPartial: true } ||
                HistoricalSeriesKey.Of(item) is not { Basis: not HistoricalPriceBasis.Raw, Intraday: null } key)
                continue;
            // Even a single row can have been excluded by a later complete
            // download. Its presence in a file cannot establish eligibility.
            if (_legacySeal)
                throw new InvalidDataException("This legacy working set did not seal the download evidence needed to choose adjusted bar versions. Seal a new set.");
            if (_parts.ContainsKey(key.Symbol))
                continue;
            _parts[key.Symbol] = _sealed is null
                ? await ReadPartsAsync(key.Symbol, ct).ConfigureAwait(false)
                : _sealed[key.Symbol].ToArray();
        }
    }

    /// <summary>Keep the coverage of whole downloads, but only the row hashes in the sealed range.</summary>
    internal async Task<IReadOnlyList<SeriesDownloadPart>> SnapshotAsync(
        IEnumerable<string> symbols, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var first = Day(from);
        var last = Day(to);
        var result = new List<SeriesDownloadPart>();
        foreach (var symbol in symbols.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var part in await ReadPartsAsync(symbol, ct).ConfigureAwait(false))
            {
                var rows = part.Rows.Where(row => string.CompareOrdinal(row.Key, first) >= 0 && string.CompareOrdinal(row.Key, last) <= 0)
                    .OrderBy(static row => row.Key, StringComparer.Ordinal)
                    .ToDictionary(static row => row.Key, static row => row.Value, StringComparer.Ordinal);
                var latest = part.Rows.Keys.Max(StringComparer.Ordinal);
                result.Add(part with
                {
                    Rows = rows,
                    LastReportedDayOutsideSeal = string.CompareOrdinal(latest, last) > 0 ? latest : null
                });
            }
        }
        return result;
    }

    private IEnumerable<string> FilesFor(string symbol)
    {
        var directory = DirectoryFor(symbol);
        var files = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [];
        return files.Order(StringComparer.Ordinal);
    }

    private void ReadPart(string symbol, string file, string content, List<SeriesDownloadPart> parts)
    {
        try
        {
            var part = JsonSerializer.Deserialize(content, BackfillStatusStoreJsonContext.Default.SeriesDownloadPart);
            if (part?.Rows is null || part.DownloadId is null || part.Source is null || part.Symbol != symbol)
                throw new JsonException("The record is incomplete or belongs to another instrument.");
            if (receivedThrough is null || part.ReceivedAtUtc <= receivedThrough)
                parts.Add(part);
        }
        catch (JsonException ex)
        {
            // Guessing would silently put the reader on the wrong price scale.
            throw new InvalidDataException($"The series download record {Path.GetFileName(file)} for {symbol} could not be read.", ex);
        }
    }

    private async Task<IReadOnlyList<SeriesDownloadPart>> ReadPartsAsync(string symbol, CancellationToken ct)
    {
        var parts = new List<SeriesDownloadPart>();
        foreach (var file in FilesFor(symbol))
            ReadPart(symbol, file, await File.ReadAllTextAsync(file, ct).ConfigureAwait(false), parts);
        return parts;
    }

    /// <summary>
    /// Check a migration against the same selection an adjusted reader makes.
    /// Read the current receipts after the write without changing any existing
    /// reader's cached selection or its sealed cutoff.
    /// </summary>
    public async Task<bool> ConfirmsAdjustedRefreshAsync(
        DateOnly from, IEnumerable<MarketEvent> observations, CancellationToken ct = default)
    {
        var groups = observations.Where(HistoricalBarVersions.RequiresSeriesEvidence)
            .GroupBy(static item => HistoricalSeriesKey.Of(item)!.Value);
        foreach (var group in groups)
        {
            var parts = await ReadPartsAsync(group.Key.Symbol, ct).ConfigureAwait(false);
            if (Unresolved(group.Key, parts) is not null)
                return false;
            // A composite can deliver a date-based candle instead. That source
            // cannot attest a stock window, but its prices must still agree with
            // replay before the route advances. Never substitute this for the
            // Alpaca or Polygon closed-window proof.
            if (group.Key.Source is not (MarketDataSources.Alpaca or MarketDataSources.Polygon))
            {
                if (!await MatchesRetainedPricesAsync(group, ct).ConfigureAwait(false))
                    return false;
                continue;
            }
            var selected = Choose((group.Key, from), parts);
            if (selected is not { ClosedDailyWindows: true })
                return false;
            foreach (var item in group)
            {
                var day = Day(((HistoricalBar)item.Payload).SessionDate);
                if (!selected.Rows.TryGetValue(day, out var hash) || ShortHash(item) != hash)
                    return false;
            }
        }

        return true;
    }

    /// <summary>The newest download that covers <paramref name="series"/> from <paramref name="from"/> to the day it ran, or null.</summary>
    internal SeriesDownload? Find(HistoricalSeriesKey series, DateOnly from) =>
        _chosen.GetOrAdd((series, from), key =>
        {
            var parts = _parts.GetValueOrDefault(key.Series.Symbol, []);
            var blocked = Blocked(key.Series);
            return Choose(key, blocked is null ? parts : parts.Where(p => p.ReceivedAtUtc < blocked.Since).ToArray());
        });

    private static SeriesDownload? Choose(
        (HistoricalSeriesKey Series, DateOnly From) key, IReadOnlyList<SeriesDownloadPart> available)
    {
        SeriesDownload? newest = null;
        // Look at all requests for the instrument before filtering by source.
        // A worker can route different days of one job to different providers.
        foreach (var download in available
                     .GroupBy(static part => part.DownloadId, StringComparer.Ordinal)
                     .OrderByDescending(static group => group.Max(static part => part.ReceivedAtUtc)))
        {
            if (download.Any(part => part.IncompleteSinceUtc.HasValue || part.OpenTail || part.Mixed || part.Source != key.Series.Source || part.Feed != key.Series.Feed
                || part.PriceBasis != key.Series.Basis || part.IsAdjusted != key.Series.IsAdjusted))
                continue;
            var parts = download.OrderBy(static part => part.From).ToArray();
            var received = parts.Max(static part => part.ReceivedAtUtc);
            if (newest is not null && received < newest.ReceivedAtUtc)
                break;
            // A worker can omit a leading weekend from its partitions. Only
            // an explicit request scope establishes that those dates were included.
            if (parts[0].From > key.From && parts.Any(part => part.Scope is null || part.Scope.From > key.From))
                continue;
            // Jobs can complete out of order. Never accept the first part
            // while a later date might still be open or use another source.
            var requestedEnd = parts.Max(static part => part.To);
            if (parts.Any(part => part.Scope is { } scope &&
                (ContainsWeekday(scope.From.DayNumber, parts[0].From.DayNumber - 1) ||
                    scope.HasWeekdayAfter(requestedEnd))))
                continue;
            var verifiedDaily = parts.All(static part => part.ClosedDailyWindows);
            var through = parts[0].To;
            foreach (var part in parts.Skip(1))
            {
                if (UnrequestedWeekday(through, part.From.DayNumber - 1))
                    break;
                if (part.To > through)
                    through = part.To;
            }

            // Use the date that labels the provider's daily bars. A delivery
            // at 00:30 UTC need not cover the following New York trading day.
            var receiptDate = ReceiptDate(key.Series.Source, received);
            // A recent partial pull cannot establish that the source dropped
            // sessions beyond its end. Check the trailing span as well as gaps.
            if (through < requestedEnd
                || UnrequestedWeekday(through, receiptDate.DayNumber))
                continue;
            // An old, unmarked opening price may already exist beyond the
            // newly closed prefix. Switching only the prefix would splice scales.
            var lastDay = Day(through);
            if (verifiedDaily && available.Any(part =>
                part.ReceivedAtUtc <= received && part.To > through && part.Source == key.Series.Source &&
                part.PriceBasis == key.Series.Basis && part.IsAdjusted == key.Series.IsAdjusted &&
                part.Feed == key.Series.Feed &&
                (string.CompareOrdinal(part.LastReportedDayOutsideSeal, lastDay) > 0 ||
                    part.Rows.Keys.Any(day => string.CompareOrdinal(day, lastDay) > 0))))
                continue;
            var rows = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var batch in parts.GroupBy(static part => part.ReceivedAtUtc).OrderByDescending(static batch => batch.Key))
            {
                foreach (var day in batch.SelectMany(static part => part.Rows).GroupBy(static row => row.Key, StringComparer.Ordinal))
                {
                    if (rows.ContainsKey(day.Key))
                        continue;
                    var first = day.First().Value;
                    if (day.Any(row => row.Value != first))
                        throw new InvalidDataException("Conflicting daily measurements have the same download time.");
                    rows[day.Key] = first;
                }
            }
            if (newest is not null && (newest.Through != through || newest.Rows.Count != rows.Count ||
                rows.Any(row => !newest.Rows.TryGetValue(row.Key, out var value) || value != row.Value)))
                throw new InvalidDataException("Conflicting adjusted series have the same download time.");
            newest = new SeriesDownload(received, through, rows)
            { ClosedDailyWindows = verifiedDaily };
        }

        return newest;
    }

    private static DateOnly ReceiptDate(string source, DateTimeOffset received) => source switch
    {
        MarketDataSources.Alpaca => UsEquityTradeDate.CalendarDate(received),
        MarketDataSources.Polygon => UsEquityTradeDate.Resolve(received),
        _ => DateOnly.FromDateTime(received.UtcDateTime)
    };

    // Requests commonly skip the weekend. Without calendar evidence a weekday
    // gap might have been served by a different feed or never retrieved.
    internal static bool UnrequestedWeekday(DateOnly through, int lastDay) =>
        ContainsWeekday(through.DayNumber + 1, lastDay);

    private static bool ContainsWeekday(int firstDay, int lastDay)
    {
        for (var day = firstDay; day <= lastDay; day++)
            if (DateOnly.FromDayNumber(day).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                return true;
        return false;
    }

    internal static string Day(DateOnly session) => session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string ShortHash(MarketEvent item) => BackfillBatchRevision.HashRow(item)[..HashPrefixLength];

    private string DirectoryFor(string symbol) => Path.Combine(_directory, $"sym-{Uri.EscapeDataString(symbol)}");
}

/// <summary>One download's values for a whole series.</summary>
internal sealed record SeriesDownload(DateTimeOffset ReceivedAtUtc, DateOnly Through, IReadOnlyDictionary<string, string> Rows)
{
    internal bool ClosedDailyWindows { get; init; }
}

/// <summary>
/// One source, feed, symbol and price basis. A daily series spans session dates.
/// VWAP, count and measurement populations belong to the version's row hash.
/// The daily download manifest cannot represent multiple intraday windows.
/// </summary>
internal readonly record struct HistoricalSeriesKey(string Symbol, string Source, HistoricalPriceBasis Basis, bool? IsAdjusted,
    string? Feed, (long Start, long Duration, string Interval)? Intraday)
{
    internal static HistoricalSeriesKey? Of(MarketEvent item) => item.Payload is HistoricalBar bar
        ? new HistoricalSeriesKey(
            item.EffectiveSymbol.ToUpperInvariant(),
            MarketDataSources.IsMissing(item.Source) ? MarketDataSources.Unknown : item.Source.Trim().ToUpperInvariant(),
            bar.PriceBasis, bar.IsAdjusted, bar.AggregateWindow?.Feed,
            bar.AggregateWindow is { Session: not "daily" } window
                ? (window.StartUtc.UtcTicks, window.Duration.Ticks, window.RequestedInterval)
                : null)
        : null;
}
