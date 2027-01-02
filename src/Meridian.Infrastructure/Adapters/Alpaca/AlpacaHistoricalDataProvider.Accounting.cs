using Meridian.Contracts.Integrity;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaHistoricalDataProvider
{
    /// <summary>
    /// Requests unadjusted observations independently of the configured research dataset. The
    /// shared HTTP/quota owner is retained; no provider mutation or second credential context is used.
    /// </summary>
    public override async Task<AccountingClosePrice?> GetRawAccountingCloseAsync(
        string symbol, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateSymbol(symbol);
        ValidateCredentials();
        RequireRangeFeed();
        if (to < from || to == DateOnly.MaxValue)
            throw new ArgumentException("Accounting close dates require an ordered, bounded session window.");

        var normalizedSymbol = NormalizeSymbol(symbol);
        var observations = new Dictionary<DateOnly, AccountingClosePrice>();
        var pagination = new PaginationCursorGuard("Alpaca accounting close");
        var window = new DailyRequestWindow();
        string? nextPageToken = null;
        var pages = 0;
        do
        {
            ct.ThrowIfCancellationRequested();
            pagination.Visit(nextPageToken);
            if (++pages > MaxDailyBarPages)
            {
                throw Reject(AlpacaHistoricalRejection.IncompletePagination, AccountingCloseDataset, normalizedSymbol,
                    $"pagination exceeded {MaxDailyBarPages} pages");
            }

            var url = BuildUrl(normalizedSymbol, from, to, nextPageToken, adjustment: "raw");
            var page = await ExecuteObservedGetAsync(url, normalizedSymbol, "accounting-close", ct,
                classify: (sent, received) =>
                {
                    window.ObservePage(sent);
                    return AccessRequest(AccountingCloseDataset, DailyEnd(to), sent, received);
                }).ConfigureAwait(false);
            using var response = page.Response;
            await HandleHttpResponseOrThrowAsync(response, normalizedSymbol, "accounting-close", ct).ConfigureAwait(false);
            // Unlike research bars, a mark needs positive evidence: a 404 is not "no close".
            using var document = await ReadAdmittedPageAsync(response, AccountingCloseDataset, normalizedSymbol, firstPage: pages == 1, ct)
                .ConfigureAwait(false)
                ?? throw Reject(AlpacaHistoricalRejection.PartialResponse, AccountingCloseDataset, normalizedSymbol,
                    "Alpaca answered 404, which is not evidence of a close");
            var (bars, token) = AdmitBarsEnvelope(document.RootElement, normalizedSymbol, AccountingCloseDataset);
            nextPageToken = token;
            if (bars is not { } records)
                continue;

            foreach (var sourceRecord in records.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var bar = AdmitDailyBar(sourceRecord, normalizedSymbol, from, to, AccountingCloseDataset);
                var observation = new AccountingClosePrice(normalizedSymbol, bar.SessionDate, bar.Close,
                    Name, _feed, AccountingClosePriceBasis.Raw, Sha256Digest.ComputeUtf8(sourceRecord.GetRawText()));
                if (observations.TryGetValue(bar.SessionDate, out var existing) && existing != observation)
                {
                    throw Reject(AlpacaHistoricalRejection.ConflictingObservation, AccountingCloseDataset, normalizedSymbol,
                        $"two different observations were returned for {bar.SessionDate:yyyy-MM-dd}");
                }

                observations[bar.SessionDate] = observation;
            }
        } while (!string.IsNullOrEmpty(nextPageToken));

        ct.ThrowIfCancellationRequested();
        return observations.Values.Where(quote => !window.IsOpen(quote.SessionDate)).MaxBy(static quote => quote.SessionDate);
    }
}
