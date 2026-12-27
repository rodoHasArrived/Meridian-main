using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Http;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaOptionsChainProvider
{
    private Task<AlpacaPageSet<AlpacaContractInfo>> FetchContractsAsync(string underlying, DateOnly? expiration, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var window = expiration is { } date
            ? $"&expiration_date={FormatContractDate(date)}"
            : $"&expiration_date_gte={FormatContractDate(today)}&expiration_date_lte={FormatContractDate(today.AddYears(ExpirationHorizonYears))}";
        var url = $"{_tradingApiBaseUrl}/v2/options/contracts?underlying_symbols={Uri.EscapeDataString(underlying)}" +
            $"&status=active&show_deliverables=true{window}&limit={ContractPageSize}";
        return FetchPagesAsync(url, AlpacaOptionsJsonContext.Default.AlpacaContractsResponse,
            page => page.OptionContracts, page => page.NextPageToken, null, ContractPageSize, MaxContractPages, ct);
    }

    private Task<AlpacaPageSet<AlpacaSnapshotRow>> FetchSnapshotsAsync(string url, CancellationToken ct) =>
        FetchPagesAsync($"{url}&feed={_optionsFeed}&limit={SnapshotPageSize}",
            AlpacaOptionsJsonContext.Default.AlpacaSnapshotsResponse,
            page => page.Snapshots?.Select(pair => new AlpacaSnapshotRow(pair.Key, pair.Value)).ToArray(),
            page => page.NextPageToken, page => page.Feed, SnapshotPageSize, MaxSnapshotPages, ct);

    private async Task<AlpacaPageSet<T>> FetchPagesAsync<T, TPage>(
        string baseUrl, JsonTypeInfo<TPage> typeInfo, Func<TPage, IReadOnlyCollection<T>?> rows,
        Func<TPage, string?> next, Func<TPage, string?>? feed, int pageSize, int maxPages, CancellationToken ct) where TPage : class
    {
        var items = new List<AlpacaObserved<T>>();
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        for (var pagesRead = 0; pagesRead < maxPages; pagesRead++)
        {
            ct.ThrowIfCancellationRequested();
            var page = await ReadPageAsync(token is null ? baseUrl : $"{baseUrl}&page_token={Uri.EscapeDataString(token)}",
                typeInfo, pagesRead, ct).ConfigureAwait(false);
            if (feed?.Invoke(page.Value) is { } reportedFeed && reportedFeed != _optionsFeed)
                throw Failure(pagesRead, "returned-feed-mismatch");
            if (rows(page.Value) is not { } pageRows)
                throw Failure(pagesRead, "missing-results");
            if (pageRows.Count > pageSize)
                throw Failure(pagesRead, "page-size-exceeded");
            foreach (var row in pageRows)
            {
                ct.ThrowIfCancellationRequested();
                if (row is null || row is AlpacaSnapshotRow { Snapshot: null })
                    throw Failure(pagesRead, "null-result");
                items.Add(new(row, page.ReceivedAt));
            }
            token = next(page.Value);
            if (token is null)
            {
                ct.ThrowIfCancellationRequested();
                return new(items, pagesRead + 1);
            }
            if (string.IsNullOrWhiteSpace(token) || token.Length > 4096 || token.Any(char.IsControl))
                throw Failure(pagesRead + 1, "invalid-continuation");
            if (!seenTokens.Add(token))
                throw Failure(pagesRead + 1, "repeated-page-token");
        }
        throw Failure(maxPages, "page-limit-exceeded");
    }

    private async Task<AlpacaObserved<T>> ReadPageAsync<T>(
        string url, JsonTypeInfo<T> typeInfo, int pagesRead, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        var uri = new Uri(url, UriKind.Absolute);
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || uri.UserInfo.Length != 0
            || uri.Host != new Uri(_tradingApiBaseUrl).Host && uri.Host != "data.alpaca.markets")
            throw Failure(pagesRead, "untrusted-request-origin");
        try
        {
            await _rateLimiter!.WaitForSlotAsync(ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Options.Set(SharedResiliencePolicies.ProviderOwnsRetries, true);
            request.Headers.Add("APCA-API-KEY-ID", _keyId);
            request.Headers.Add("APCA-API-SECRET-KEY", _secretKey);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (response.RequestMessage?.RequestUri is { } finalUri && finalUri != uri)
                throw Failure(pagesRead, "unexpected-response-uri");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - _timeProvider.GetUtcNow()) ?? TimeSpan.FromSeconds(60);
                _rateLimiter.ApplyCooldown(TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 0, 3600)));
                throw Failure(pagesRead, "rate-limited");
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null)
                throw Failure(pagesRead, response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "authentication-unavailable",
                    HttpStatusCode.Forbidden => "entitlement-unavailable",
                    HttpStatusCode.PartialContent => "partial-http-response",
                    _ => "http-unavailable"
                });
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > MaxPageBytes)
                throw Failure(pagesRead, "page-byte-limit-exceeded");
            var value = JsonSerializer.Deserialize(bytes, typeInfo);
            ct.ThrowIfCancellationRequested();
            if (value is null)
                throw Failure(pagesRead, "missing-response");
            return new(value, _timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OptionsDataUnavailableException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or FormatException
            or OperationCanceledException or Polly.CircuitBreaker.BrokenCircuitException)
        {
            var reason = ex is JsonException ? "malformed-json" : ex is OperationCanceledException ? "provider-timeout" : "transport-unavailable";
            // Provider responses, URIs and raw exceptions may contain credentials. Keep fixed codes only.
            _log.Warning("Alpaca options read failed with {ReasonCode} after {PagesRead} pages", reason, pagesRead);
            throw Failure(pagesRead, reason);
        }
    }
}
