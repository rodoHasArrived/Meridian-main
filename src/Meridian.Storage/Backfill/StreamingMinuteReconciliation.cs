using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Domain.Events;
using Meridian.ProviderSdk;
using Meridian.Storage.Archival;
using Meridian.Storage.Store;

namespace Meridian.Storage.Backfill;

[JsonConverter(typeof(JsonStringEnumConverter<MinuteAgreement>))]
public enum MinuteAgreement
{
    Agreed, Revised, HistoricalMatchesEarlierRevision, MissingStreamingObservation,
    MissingHistoricalObservation, NoEligibleActivity, Discrepant, Incomparable, CoverageUnknown
}

public sealed record ReconciledMinute(DateTimeOffset StartUtc, MinuteAgreement Outcome,
    string? CurrentRevision, string? MatchingRevision, AggregateRevision[] Publications,
    AdjustedHistoricalBar? Historical, string? RecoveryReason)
{
    public bool ExactVolumeUnverified { get; init; }
    public bool TradeCountCompared { get; init; }
    public bool VwapCompared { get; init; }
}

public sealed record StreamingReconciliationReport(int SchemaVersion, string Symbol, string Feed,
    DateOnly TradingDate, DateTimeOffset From, DateTimeOffset ToExclusive, DateTimeOffset ComparedAt,
    HistoricalAcquisitionAttestation Acquisition, ProviderCrossValidationResult Comparison,
    ReconciledMinute[] Minutes);

public sealed record StreamingReconciliationReceipt(string Digest, StreamingReconciliationReport Report);

/// <summary>
/// Compares the consolidated US stock minute stream with a subsequent unadjusted
/// Polygon acquisition. The report is evidence, never a replacement for a source row.
/// </summary>
public static class StreamingMinuteReconciliation
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    public static DateOnly ValidateRange(DateTimeOffset from, DateTimeOffset toExclusive, DateTimeOffset now)
    {
        if (from < DateTimeOffset.UnixEpoch || from >= toExclusive || toExclusive > now ||
            from.UtcTicks % Minute.Ticks != 0 || toExclusive.UtcTicks % Minute.Ticks != 0 ||
            toExclusive - from > TimeSpan.FromDays(1) ||
            UsEquityTradeDate.Resolve(from) != UsEquityTradeDate.Resolve(toExclusive.AddTicks(-1)))
            throw new ArgumentException("Reconciliation needs closed, aligned minutes in a single trading date.");
        return UsEquityTradeDate.Resolve(from);
    }

    public static async Task<StreamingReconciliationReceipt> CompareAndRetainAsync(StorageOptions storage,
        string symbol, DateTimeOffset from, DateTimeOffset toExclusive, bool delayedFeed,
        IReadOnlyList<AdjustedHistoricalBar> historical, HistoricalAcquisitionAttestation acquisition,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(acquisition);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var now = DateTimeOffset.UtcNow;
        var date = ValidateRange(from, toExclusive, now);
        var feed = delayedFeed ? "stocks:delayed" : "stocks:live";
        if (acquisition.SourceId != "polygon" || historical.Count != acquisition.RowsAdmitted ||
            historical.Any(b => b.Symbol != symbol || b.Source != "polygon" || b.SessionDate != date ||
                b.PriceBasis != HistoricalPriceBasis.Raw || b.AggregateWindow is not { } w ||
                w.Duration != Minute || w.StartUtc.UtcTicks % Minute.Ticks != 0 || UsEquityTradeDate.Resolve(w.StartUtc) != date))
            throw new InvalidDataException("Mismatched historical instrument, session, population or basis.");

        var historicalByStart = historical.ToDictionary(bar => bar.AggregateWindow!.StartUtc);
        // A completed HTTP request alone cannot prove that an empty interval had no
        // eligible trades. Require a complete raw, undelayed, correctly scoped page walk.
        var complete = acquisition.Completeness is HistoricalAcquisitionCompleteness.Complete or HistoricalAcquisitionCompleteness.Empty &&
            acquisition.Gaps.Count == 0 && acquisition.RowsRejected == 0 && acquisition.RejectionsByCode.Count == 0 &&
            // Intraday acquisition can skip rows outside the requested session. An
            // unaccounted row cannot prove that a missing minute had no eligible trades.
            acquisition.DuplicateRowsCollapsed >= 0 &&
            acquisition.RowsReceived == (long)acquisition.RowsAdmitted + acquisition.DuplicateRowsCollapsed &&
            (acquisition.RowsAdmitted == 0) == (acquisition.Completeness == HistoricalAcquisitionCompleteness.Empty) &&
            acquisition.AggregatePages is { Count: > 0 } pages &&
            pages.Sum(p => (long)p.ResultsCount.GetValueOrDefault()) == acquisition.RowsReceived &&
            pages.All(p => p.ResultsCount is >= 0 && p.Status == "OK" && p.Adjusted is false && p.Window == "1/minute" &&
                p.From == date && p.To == date && p.NativeTicker == symbol &&
                p.ResponseDigest.StartsWith("sha256:", StringComparison.Ordinal) &&
                Sha256Digest.IsCanonical(p.ResponseDigest[7..]));

        var archive = new JsonlMarketDataStore(storage.RootPath);
        var live = new Dictionary<DateTimeOffset, List<MarketEvent>>();
        await foreach (var retained in archive.ReadAlignmentEventsAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { symbol },
            new HashSet<MarketEventType> { MarketEventType.AggregateBar }, storage,
            from, toExclusive.AddTicks(1), AggregateTimeframe.Minute, ct).ConfigureAwait(false))
        {
            var item = retained.Event;
            if (!AggregateRevision.IsStreaming(item) || item.Source != MarketDataSources.Polygon ||
                item.Payload is not AggregateBarPayload { Timeframe: AggregateTimeframe.Minute, IsPartial: false } bar ||
                bar.Feed != feed || bar.StartTime < from || bar.StartTime >= toExclusive)
                continue;
            if (bar.StartTime.UtcTicks % Minute.Ticks != 0 || bar.EndTime != bar.StartTime + Minute ||
                item.Timestamp != bar.EndTime || item.EffectiveSymbol != symbol)
                throw new InvalidDataException("Unexpected streaming minute window or identity.");
            if (!live.TryGetValue(bar.StartTime, out var rows))
                live[bar.StartTime] = rows = [];
            rows.Add(item);
        }

        var compared = 0;
        var differences = 0;
        var samples = new List<ProviderCrossValidationDiscrepancy>();
        var results = new List<ReconciledMinute>();
        for (var start = from.ToUniversalTime(); start < toExclusive; start += Minute)
        {
            ct.ThrowIfCancellationRequested();
            var stream = live.GetValueOrDefault(start) ?? [];
            var current = AggregateRevision.Current(stream).SingleOrDefault();
            var history = historicalByStart.GetValueOrDefault(start);
            var publications = stream.Select(AggregateRevision.From).OrderBy(p => p.ObservedAt)
                .ThenBy(p => p.ReceiveOrder).ThenBy(p => p.RetainedEventId, StringComparer.Ordinal).ToArray();
            var revision = current is null ? null : AggregateRevision.From(current).RevisionId;
            string? match = null;
            MinuteAgreement outcome;
            if (!complete || publications.Any(p => p.ObservedAt == default) ||
                delayedFeed && start + Minute + TimeSpan.FromMinutes(15) > now)
                outcome = MinuteAgreement.CoverageUnknown;
            else if (history is null)
                outcome = current is null ? MinuteAgreement.NoEligibleActivity : MinuteAgreement.MissingHistoricalObservation;
            else if (current is null)
                outcome = MinuteAgreement.MissingStreamingObservation;
            else
            {
                var latest = (AggregateBarPayload)current.Payload;
                bool Same(AggregateBarPayload value) =>
                    value.TradedQuantity.HasValue && value.Open == history.Open && value.High == history.High && value.Low == history.Low &&
                    value.Close == history.Close && value.Volume == history.Volume &&
                    (value.VwapUnavailable || history.AggregateWindow!.Vwap is null || history.AggregateWindow.Vwap == value.Vwap) &&
                    (value.TradeCountUnavailable || history.AggregateWindow!.TradeCount is null || history.AggregateWindow.TradeCount == value.TradeCount);

                // The REST aggregate endpoint's whole volume cannot certify decimal shares.
                if (history.TradedQuantity is null || latest.TradedQuantity is null ||
                    history.AggregateWindow!.Delayed || latest.ExactVolume is not null && Same(latest))
                    outcome = MinuteAgreement.Incomparable;
                else if (Same(latest))
                {
                    match = revision;
                    outcome = publications.Any(p => p.RevisionId != revision) ? MinuteAgreement.Revised : MinuteAgreement.Agreed;
                    compared++;
                }
                else
                {
                    match = stream.Where(e => e.Payload is AggregateBarPayload { ExactVolume: null } bar && Same(bar))
                        .Select(e => AggregateRevision.From(e).RevisionId).Order(StringComparer.Ordinal).FirstOrDefault();
                    outcome = match is null ? MinuteAgreement.Discrepant : MinuteAgreement.HistoricalMatchesEarlierRevision;
                    compared++;
                    differences++;
                    if (samples.Count < ProviderCrossValidationResult.MaxSamples)
                    {
                        var midpoint = (latest.Close + history.Close) / 2m;
                        samples.Add(new(date, latest.Close, history.Close, 10000m * Math.Abs(latest.Close - history.Close) / midpoint));
                    }
                }
            }
            var repair = outcome switch
            {
                MinuteAgreement.MissingStreamingObservation => "review-capture-and-backfill-minute",
                MinuteAgreement.MissingHistoricalObservation or MinuteAgreement.CoverageUnknown => "reacquire-history",
                MinuteAgreement.Discrepant or MinuteAgreement.HistoricalMatchesEarlierRevision => "review-revisions",
                _ => null
            };
            var measured = current?.Payload as AggregateBarPayload;
            var comparedFields = outcome is MinuteAgreement.Agreed or MinuteAgreement.Revised or MinuteAgreement.Discrepant
                or MinuteAgreement.HistoricalMatchesEarlierRevision or MinuteAgreement.Incomparable;
            results.Add(new(start, outcome, revision, match, publications, history, repair)
            {
                ExactVolumeUnverified = measured?.ExactVolume is not null,
                TradeCountCompared = comparedFields && measured?.TradeCountUnavailable == false && history?.AggregateWindow?.TradeCount is not null,
                VwapCompared = comparedFields && measured?.VwapUnavailable == false && history?.AggregateWindow?.Vwap is not null
            });
        }

        var status = differences > 0 ? ProviderCrossValidationStatus.Discrepant :
            compared == 0 || results.Any(r => r.RecoveryReason is not null || r.Outcome == MinuteAgreement.Incomparable)
                ? ProviderCrossValidationStatus.NotCompared : ProviderCrossValidationStatus.Agreed;
        var comparison = new ProviderCrossValidationResult(symbol, "polygon", "polygon", status,
            compared, differences, 0, results.Count, [.. samples]);
        var report = new StreamingReconciliationReport(1, symbol, feed, date, from, toExclusive,
            DateTimeOffset.UtcNow, acquisition, comparison, results.ToArray());
        var json = JsonSerializer.Serialize(report, BackfillStatusStoreJsonContext.Default.StreamingReconciliationReport);
        var digest = Sha256Digest.ComputeUtf8(json);
        await AtomicFileWriter.WriteAsync(PathFor(storage, digest), json, ct).ConfigureAwait(false);
        return new(digest, report);
    }

    public static async Task<StreamingReconciliationReport> ReadAsync(StorageOptions storage, string digest,
        CancellationToken ct = default)
    {
        var json = await File.ReadAllTextAsync(PathFor(storage, digest), ct).ConfigureAwait(false);
        if (!Sha256Digest.FixedEquals(Sha256Digest.ComputeUtf8(json), digest))
            throw new InvalidDataException("Reconciliation receipt digest mismatch.");
        return JsonSerializer.Deserialize(json, BackfillStatusStoreJsonContext.Default.StreamingReconciliationReport)
            ?? throw new InvalidDataException("Reconciliation receipt is empty.");
    }

    private static string PathFor(StorageOptions storage, string digest) => Sha256Digest.IsCanonical(digest)
        ? Path.Combine(storage.RootPath, "_status", "streaming-reconciliation", digest + ".json")
        : throw new ArgumentException("A canonical receipt digest is required.", nameof(digest));
}
