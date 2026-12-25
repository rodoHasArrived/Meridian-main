using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Backfill;

/// <summary>What one request of a refreshing download returned for one adjusted series.</summary>
/// <param name="DownloadId">Requests of one download share it.</param>
/// <param name="From">First day asked for.</param>
/// <param name="To">Last day asked for.</param>
/// <param name="ReceivedAtUtc">When the request's bars had been stored.</param>
/// <param name="Rows">The values received per session (yyyy-MM-dd), as a shortened row hash. A bar that repeats the stored values is not stored again, but is listed here.</param>
public sealed record SeriesDownloadPart(
    string DownloadId, string Symbol, string Source, HistoricalPriceBasis PriceBasis, bool? IsAdjusted,
    DateOnly From, DateOnly To, DateTimeOffset ReceivedAtUtc, IReadOnlyDictionary<string, string> Rows);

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
public sealed class SeriesDownloads(string dataRoot, DateTimeOffset? receivedThrough = null)
{
    // Requests are split at weekends and holidays, which leaves days nobody asked for between them.
    private const int MaxDaysBetweenRequests = 5;
    // A download run after a long weekend can end this long before the day it ran.
    private const int MaxDaysBeforeReceipt = 5;
    private const int HashPrefixLength = 16;

    private readonly string _directory = Path.Combine(Path.GetFullPath(dataRoot), "_status", "series-downloads");
    private readonly ConcurrentDictionary<string, IReadOnlyList<SeriesDownloadPart>> _parts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(HistoricalSeriesKey Series, DateOnly From), SeriesDownload?> _chosen = new();

    /// <summary>
    /// Records one request's bars, once they are stored. As-traded bars are left out: their latest
    /// version is always used.
    /// </summary>
    public async Task RecordAsync(
        string downloadId, DateOnly from, DateOnly to, DateTimeOffset receivedAtUtc, IEnumerable<MarketEvent> bars, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentNullException.ThrowIfNull(bars);
        foreach (var series in bars.Select(static item => (Item: item, Key: HistoricalSeriesKey.Of(item)))
                     .Where(static row => row.Key is { Basis: not HistoricalPriceBasis.Raw }).GroupBy(static row => row.Key!.Value, static row => row.Item))
        {
            var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in series)
                rows[Day(((HistoricalBar)item.Payload).SessionDate)] = ShortHash(item);
            var part = new SeriesDownloadPart(downloadId, series.Key.Symbol, series.Key.Source, series.Key.Basis, series.Key.IsAdjusted, from, to, receivedAtUtc, rows);
            await AtomicFileWriter.WriteAsync(
                Path.Combine(DirectoryFor(series.Key.Symbol), $"{receivedAtUtc.UtcDateTime:yyyyMMdd'T'HHmmssfff}-{Guid.NewGuid():N}.json"),
                JsonSerializer.Serialize(part, BackfillStatusStoreJsonContext.Default.SeriesDownloadPart), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the records of every symbol among <paramref name="events"/> that has adjusted bars.</summary>
    internal async Task LoadAsync(IEnumerable<MarketEvent> events, CancellationToken ct)
    {
        foreach (var item in events)
        {
            if (HistoricalSeriesKey.Of(item) is not { Basis: not HistoricalPriceBasis.Raw } key || _parts.ContainsKey(key.Symbol))
                continue;
            var parts = new List<SeriesDownloadPart>();
            var directory = DirectoryFor(key.Symbol);
            var files = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [];
            foreach (var file in files)
            {
                try
                {
                    var part = JsonSerializer.Deserialize(
                        await File.ReadAllTextAsync(file, ct).ConfigureAwait(false), BackfillStatusStoreJsonContext.Default.SeriesDownloadPart);
                    if (part?.Rows is null || part.DownloadId is null || part.Source is null)
                        throw new JsonException("The record is incomplete.");
                    if (receivedThrough is null || part.ReceivedAtUtc <= receivedThrough)
                        parts.Add(part);
                }
                catch (JsonException ex)
                {
                    // Guessing would silently put the reader on the wrong price scale.
                    throw new InvalidDataException($"The series download record {Path.GetFileName(file)} for {key.Symbol} could not be read.", ex);
                }
            }

            _parts[key.Symbol] = parts;
        }
    }

    /// <summary>The newest download that covers <paramref name="series"/> from <paramref name="from"/> to the day it ran, or null.</summary>
    internal SeriesDownload? Find(HistoricalSeriesKey series, DateOnly from) => _chosen.GetOrAdd((series, from), key =>
    {
        SeriesDownload? newest = null;
        foreach (var download in _parts.GetValueOrDefault(key.Series.Symbol, []).Where(part => part.Source == key.Series.Source
                         && part.PriceBasis == key.Series.Basis && part.IsAdjusted == key.Series.IsAdjusted)
                     .GroupBy(static part => part.DownloadId, StringComparer.Ordinal))
        {
            var parts = download.OrderBy(static part => part.From).ToArray();
            var received = parts.Max(static part => part.ReceivedAtUtc);
            if (parts[0].From > key.From || (newest is not null && received <= newest.ReceivedAtUtc))
                continue;
            var through = parts[0].To;
            foreach (var part in parts.Skip(1))
            {
                if (part.From.DayNumber - through.DayNumber > MaxDaysBetweenRequests)
                    break;
                if (part.To > through)
                    through = part.To;
            }

            if (through < parts.Max(static part => part.To)
                || DateOnly.FromDateTime(received.UtcDateTime).DayNumber - through.DayNumber > MaxDaysBeforeReceipt)
                continue;
            var rows = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in parts.OrderBy(static part => part.ReceivedAtUtc).SelectMany(static part => part.Rows))
                rows[row.Key] = row.Value;
            newest = new SeriesDownload(received, rows);
        }

        return newest;
    });

    internal static string Day(DateOnly session) => session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string ShortHash(MarketEvent item) => BackfillBatchRevision.HashRow(item)[..HashPrefixLength];

    private string DirectoryFor(string symbol) => Path.Combine(_directory, $"sym-{Uri.EscapeDataString(symbol)}");
}

/// <summary>One download's values for a whole series.</summary>
internal sealed record SeriesDownload(DateTimeOffset ReceivedAtUtc, IReadOnlyDictionary<string, string> Rows);

/// <summary>One source's bars of one symbol on one price basis.</summary>
internal readonly record struct HistoricalSeriesKey(string Symbol, string Source, HistoricalPriceBasis Basis, bool? IsAdjusted, string Window)
{
    internal static HistoricalSeriesKey? Of(MarketEvent item) => item.Payload is HistoricalBar bar
        ? new HistoricalSeriesKey(
            item.EffectiveSymbol.ToUpperInvariant(),
            MarketDataSources.IsMissing(item.Source) ? MarketDataSources.Unknown : item.Source.Trim().ToUpperInvariant(),
            bar.PriceBasis, bar.IsAdjusted, bar.AggregateWindow?.MeasurementIdentitySuffix() ?? string.Empty)
        : null;
}
