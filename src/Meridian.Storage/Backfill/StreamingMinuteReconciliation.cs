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
/// Compares US stock minute publications with a subsequent raw acquisition from
/// the same source and feed. The receipt retains evidence of both observations.
/// </summary>
public static class StreamingMinuteReconciliation
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    public static DateOnly ValidateRange(DateTimeOffset from, DateTimeOffset toExclusive, DateTimeOffset now)
        => HistoricalMinuteRequest.ValidateRange(from, toExclusive, now, UsEquityTradeDate.Resolve);

    public static Task<StreamingReconciliationReceipt> CompareAndRetainAsync(StorageOptions storage,
        string symbol, DateTimeOffset from, DateTimeOffset toExclusive, bool delayedFeed,
        IReadOnlyList<AdjustedHistoricalBar> historical, HistoricalAcquisitionAttestation acquisition,
        CancellationToken ct = default)
        => CompareAsync(storage, symbol, from, toExclusive, delayedFeed, null, historical, acquisition, ct);

    /// <summary>Retain a comparison of one specific IEX, SIP or delayed SIP stock stream.</summary>
    public static Task<StreamingReconciliationReceipt> CompareAlpacaAndRetainAsync(StorageOptions storage,
        string symbol, DateTimeOffset from, DateTimeOffset toExclusive, string feed,
        IReadOnlyList<AdjustedHistoricalBar> historical, HistoricalAcquisitionAttestation acquisition,
        CancellationToken ct = default)
    {
        if (feed is not ("iex" or "sip" or "delayed_sip"))
            throw new ArgumentException("Unsupported Alpaca reconciliation feed.", nameof(feed));
        return CompareAsync(storage, symbol, from, toExclusive, feed == "delayed_sip", feed, historical, acquisition, ct);
    }

    private static async Task<StreamingReconciliationReceipt> CompareAsync(StorageOptions storage, string symbol,
        DateTimeOffset from, DateTimeOffset toExclusive, bool delayedFeed, string? alpacaFeed,
        IReadOnlyList<AdjustedHistoricalBar> historical, HistoricalAcquisitionAttestation acquisition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(acquisition);
        ArgumentNullException.ThrowIfNull(historical);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ct.ThrowIfCancellationRequested();
        // IReadOnlyList does not guarantee immutability. Validate, compare and
        // retain the same observations even if the caller reuses a page buffer.
        historical = historical.ToArray();
        acquisition = acquisition with
        {
            AggregatePages = acquisition.AggregatePages?.ToArray(),
            Gaps = acquisition.Gaps.ToArray(),
            RejectionsByCode = new Dictionary<string, int>(acquisition.RejectionsByCode, StringComparer.Ordinal)
        };
        var now = DateTimeOffset.UtcNow;
        var alpaca = alpacaFeed is not null;
        var provider = alpaca ? "alpaca" : "polygon";
        var source = alpaca ? MarketDataSources.Alpaca : MarketDataSources.Polygon;
        var feed = alpacaFeed ?? (delayedFeed ? "stocks:delayed" : "stocks:live");
        var historyFeed = alpaca ? (feed == "delayed_sip" ? "sip" : feed) : "stocks";
        Func<DateTimeOffset, DateOnly> tradeDate = alpaca ? UsEquityTradeDate.ResolveAlpaca : UsEquityTradeDate.Resolve;
        var date = HistoricalMinuteRequest.ValidateRange(from, toExclusive, now, tradeDate);
        if (acquisition.SourceId != provider || historical.Count != acquisition.RowsAdmitted ||
            historical.Any(b => b is null || b.Symbol != symbol || b.Source != provider || b.SessionDate != date ||
                b.PriceBasis != HistoricalPriceBasis.Raw || b.AggregateWindow is not { } w ||
                w.Duration != Minute || w.StartUtc.UtcTicks % Minute.Ticks != 0 || tradeDate(w.StartUtc) != date ||
                b.AdjustedPriceBasis != HistoricalPriceBasis.Unknown || b.AdjustedOpen is not null ||
                b.AdjustedHigh is not null || b.AdjustedLow is not null || b.AdjustedClose is not null ||
                b.AdjustedVolume is not null || b.ExactAdjustedVolume is not null || b.SplitFactor is not null ||
                b.DividendAmount is not null || b.ExactVolume is not null || w.IsPartial ||
                string.IsNullOrWhiteSpace(w.Session) || w.RequestedInterval != (alpaca ? "1Min" : "1min") ||
                alpaca && (w.StartUtc < from || w.StartUtc >= toExclusive || w.Feed != historyFeed ||
                    w.Session != "minute" || w.Delayed || w.Vwap is null || w.TradeCount is null)))
            throw new InvalidDataException("Mismatched historical instrument, session, population or basis.");

        if (acquisition.AdmittedMinuteDigest is { } digestOfRows &&
            !Sha256Digest.FixedEquals(digestOfRows, HistoricalMinuteRequest.DigestRows(historical)))
            throw new InvalidDataException("The historical observations differ from the admitted minute bars.");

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
            pages.All(p => p.ResultsCount is >= 0 && p.Window == "1/minute" &&
                p.From == date && p.To == date && p.NativeTicker == symbol &&
                p.ResponseDigest.StartsWith("sha256:", StringComparison.Ordinal) &&
                Sha256Digest.IsCanonical(p.ResponseDigest[7..])) &&
            acquisition.AdmittedMinuteDigest is not null &&
            ValidMinutePages(pages, historyFeed, from, toExclusive, now, delayedFeed);
        var firstRequest = complete ? acquisition.AggregatePages![0].MinuteRequest!.SentAtUtc : default;

        var archive = new JsonlMarketDataStore(storage.RootPath);
        var live = new Dictionary<DateTimeOffset, List<MarketEvent>>();
        Guid? security = null;
        await foreach (var retained in archive.ReadAlignmentEventsAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { symbol },
            new HashSet<MarketEventType> { MarketEventType.AggregateBar }, storage,
            from, toExclusive.AddTicks(1), AggregateTimeframe.Minute, ct).ConfigureAwait(false))
        {
            var item = retained.Event;
            if (!AggregateRevision.IsStreaming(item) || item.Source != source ||
                item.Payload is not AggregateBarPayload { Timeframe: AggregateTimeframe.Minute, IsPartial: false } bar ||
                bar.Feed != feed || bar.StartTime < from || bar.StartTime >= toExclusive)
                continue;
            if (bar.StartTime.UtcTicks % Minute.Ticks != 0 || bar.EndTime != bar.StartTime + Minute ||
                item.Timestamp != bar.EndTime || item.EffectiveSymbol != symbol || item.Symbol != symbol || bar.Symbol != symbol ||
                bar.Source != item.Source || bar.QuoteActivity is not null)
                throw new InvalidDataException("Unexpected streaming minute window or identity.");
            // A single native ticker request provides no dated alias or
            // ownership evidence to reconcile conflicting instruments.
            if (item.SecurityId is { } id)
            {
                if (security is not null && security != id)
                    throw new InvalidDataException("Streaming minutes belong to different securities.");
                security = id;
            }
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
            var earliestPublication = start + Minute + (delayedFeed ? TimeSpan.FromMinutes(15) : TimeSpan.Zero);
            if (!complete || earliestPublication > now ||
                publications.Any(p => p.ObservedAt < earliestPublication || p.ObservedAt >= firstRequest))
                outcome = MinuteAgreement.CoverageUnknown;
            else if (history is null)
                // Alpaca's stock bars response does not say why a minute is absent.
                outcome = current is not null ? MinuteAgreement.MissingHistoricalObservation :
                    alpaca ? MinuteAgreement.CoverageUnknown : MinuteAgreement.NoEligibleActivity;
            else if (current is null)
                outcome = MinuteAgreement.MissingStreamingObservation;
            else
            {
                var latest = (AggregateBarPayload)current.Payload;
                bool Same(AggregateBarPayload value) =>
                    (!alpaca || !value.VwapUnavailable && !value.TradeCountUnavailable) &&
                    value.TradedQuantity.HasValue && value.Open == history.Open && value.High == history.High && value.Low == history.Low &&
                    value.Close == history.Close && value.Volume == history.Volume &&
                    (value.VwapUnavailable || history.AggregateWindow!.Vwap is null || history.AggregateWindow.Vwap == value.Vwap) &&
                    (value.TradeCountUnavailable || history.AggregateWindow!.TradeCount is null || history.AggregateWindow.TradeCount == value.TradeCount);

                // The REST aggregate endpoint's whole volume cannot certify decimal shares.
                if (history.TradedQuantity is null || latest.TradedQuantity is null ||
                    history.AggregateWindow!.Delayed || latest.ExactVolume is not null && Same(latest) ||
                    alpaca && (latest.VwapUnavailable || latest.TradeCountUnavailable))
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
        var comparison = new ProviderCrossValidationResult(symbol, provider, provider, status,
            compared, differences, 0, results.Count, [.. samples]);
        var report = new StreamingReconciliationReport(1, symbol, feed, date, from, toExclusive,
            DateTimeOffset.UtcNow, acquisition, comparison, results.ToArray());
        var json = JsonSerializer.Serialize(report, BackfillStatusStoreJsonContext.Default.StreamingReconciliationReport);
        var digest = Sha256Digest.ComputeUtf8(json);
        await AtomicFileWriter.WriteAsync(PathFor(storage, digest), json, ct).ConfigureAwait(false);
        return new(digest, report);
    }

    private static bool ValidMinutePages(IReadOnlyList<HistoricalAggregatePage> pages, string feed,
        DateTimeOffset from, DateTimeOffset toExclusive, DateTimeOffset now, bool delayed)
    {
        var byDate = feed == "stocks";
        var earliest = delayed ? toExclusive.AddMinutes(15) : toExclusive;
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (page.MinuteRequest is not { PriceBasis: HistoricalPriceBasis.Raw } request || request.Feed != feed ||
                request.Page != i + 1 || request.FinalPage != (i == pages.Count - 1) ||
                request.SentAtUtc < earliest || request.ReceivedAtUtc < request.SentAtUtc || request.ReceivedAtUtc > now)
                return false;
            if (byDate)
            {
                if (page.Status != "OK" || page.Adjusted is not false || page.RequestedInterval != "1min" ||
                    page.QueryCount is null or < 0 or > 50_000 || page.QueryCount < page.ResultsCount ||
                    request.FinalPage && page.QueryCount == 50_000 ||
                    request.FromUtc is not null || request.ToExclusiveUtc is not null)
                    return false;
            }
            else if (page.Status != "HTTP 200" || page.Adjusted is not null || page.RequestedInterval != "1Min" ||
                request.FromUtc != from || request.ToExclusiveUtc != toExclusive)
                return false;
            earliest = request.ReceivedAtUtc;
        }
        return true;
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
