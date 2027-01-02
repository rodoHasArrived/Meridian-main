using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaHistoricalDataProvider
{
    /// <summary>
    /// Reacquire a closed interval of one trading date on the configured feed.
    /// Only raw minutes can be compared to unadjusted streaming publications.
    /// </summary>
    public async Task<(IReadOnlyList<AdjustedHistoricalBar> Bars, HistoricalAcquisitionAttestation Attestation)> AcquireRawMinutesAsync(
        string symbol, DateTimeOffset from, DateTimeOffset toExclusive, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateSymbol(symbol);
        ValidateCredentials();
        if (_feed is not ("iex" or "sip"))
            throw new NotSupportedException("US equity minute reconciliation requires a configured IEX or SIP historical feed.");

        var session = HistoricalMinuteRequest.ValidateRange(from, toExclusive, _observationClock.GetUtcNow(),
            UsEquityTradeDate.ResolveAlpaca);
        var ticker = NormalizeSymbol(symbol);
        const string dataset = "raw minute bars";
        // Alpaca's end is inclusive. A minute start on the right edge belongs
        // to the next request. Subtract one second from the aligned boundary.
        var end = toExclusive.AddSeconds(-1);
        var query = $"{BaseUrl}/{Uri.EscapeDataString(ticker)}/bars?timeframe=1Min&start={FormatUtcInstant(from)}" +
            $"&end={FormatUtcInstant(end)}&adjustment=raw&feed={_feed}&sort=asc&limit={MaxPageSize}";
        var admitted = new SortedDictionary<DateTimeOffset, AdmittedBar>();
        var pages = new List<HistoricalAggregatePage>();
        var pagination = new PaginationCursorGuard("Alpaca");
        var received = 0;
        string? token = null;
        (string Request, DateTimeOffset At)? last = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            pagination.Visit(token);
            if (pages.Count >= MaxDailyBarPages)
                throw Reject(AlpacaHistoricalRejection.IncompletePagination, dataset, ticker, "too many minute bar pages");

            var url = token is null ? query : $"{query}&page_token={Uri.EscapeDataString(token)}";
            var requestedAt = default(DateTimeOffset);
            var page = await ExecuteObservedGetAsync(url, ticker, "history", ct, classify: (sent, observed) =>
            {
                requestedAt = sent;
                return AccessRequest(dataset, end, sent, observed);
            }).ConfigureAwait(false);
            using var response = page.Response;
            await HandleHttpResponseOrThrowAsync(response, ticker, "bars", ct).ConfigureAwait(false);
            using var document = await ReadAdmittedPageAsync(response, dataset, ticker, pages.Count == 0, ct)
                .ConfigureAwait(false);
            if (document is null)
                throw Reject(AlpacaHistoricalRejection.PartialResponse, dataset, ticker, "no historical page was returned");
            if (requestedAt < toExclusive || page.ReceivedAt < requestedAt)
                throw Reject(AlpacaHistoricalRejection.InvalidObservation, dataset, ticker, "the request clocks cannot establish a closed window");

            var (records, next) = AdmitBarsEnvelope(document.RootElement, ticker, dataset);
            token = next;
            var count = records?.GetArrayLength() ?? 0;
            if (count > MaxPageSize)
                throw Reject(AlpacaHistoricalRejection.MalformedEnvelope, dataset, ticker, "the response exceeds the page limit");
            received += count;
            // The response has no adjusted flag, count or feed echo. Record
            // the actual request separately from what the server reported.
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            pages.Add(new HistoricalAggregatePage(ticker, null, "HTTP 200", null, null, count, "1Min", "1/minute",
                session, session, "sha256:" + Sha256Digest.ComputeUtf8(body))
            {
                MinuteRequest = new(_feed, HistoricalPriceBasis.Raw, from.ToUniversalTime(), toExclusive.ToUniversalTime(),
                    pages.Count + 1, token is null, requestedAt, page.ReceivedAt)
            });
            last = (page.Request, page.ReceivedAt);
            if (records is not { } rows)
                continue;
            foreach (var record in rows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var bar = AdmitBar(record, ticker, dataset, UsEquityTradeDate.ResolveAlpaca);
                if (bar.StartUtc < from || bar.StartUtc >= toExclusive || bar.StartUtc.UtcTicks % TimeSpan.TicksPerMinute != 0)
                    throw Reject(AlpacaHistoricalRejection.OutsideRequestedWindow, dataset, ticker, "invalid minute window");
                if (bar.TradeCount is null || bar.Vwap is null)
                    throw Reject(AlpacaHistoricalRejection.MissingRequiredField, dataset, ticker, "minute comparison requires n and vw");
                if (admitted.TryGetValue(bar.StartUtc, out var existing) && existing != bar)
                    throw Reject(AlpacaHistoricalRejection.ConflictingObservation, dataset, ticker, "conflicting bars for one minute");
                admitted[bar.StartUtc] = bar;
            }
        } while (token is not null);

        ct.ThrowIfCancellationRequested();
        var bars = admitted.Values.Select(bar => new AdjustedHistoricalBar(ticker, bar.SessionDate, bar.Open, bar.High,
            bar.Low, bar.Close, bar.Volume, Name, bar.StartUtc.ToUnixTimeSeconds() / 60, PriceBasis: HistoricalPriceBasis.Raw)
        {
            AggregateWindow = new(bar.StartUtc, "1Min", TimeSpan.FromMinutes(1), "minute", false)
            { Feed = _feed, TradeCount = bar.TradeCount, Vwap = bar.Vwap }
        }).ToArray();
        var evidence = new HistoricalAcquisitionAttestation(Name, bars.Length == 0
                ? HistoricalAcquisitionCompleteness.Empty : HistoricalAcquisitionCompleteness.Complete,
            received, bars.Length, 0, received - bars.Length, new Dictionary<string, int>(StringComparer.Ordinal),
            [], HistoricalEvidenceRetention.NotRetained)
        { AggregatePages = pages.ToArray(), AdmittedMinuteDigest = HistoricalMinuteRequest.DigestRows(bars) };
        if (last is { } answer)
            RecordHistoricalAccess(answer.Request, refusal: null, answer.At);
        return (bars, evidence);
    }
}
