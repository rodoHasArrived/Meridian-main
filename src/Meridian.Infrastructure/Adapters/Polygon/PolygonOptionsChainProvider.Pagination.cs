using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Polygon;

public sealed partial class PolygonOptionsChainProvider
{
    private async Task<PolygonPageSet<T>> FetchPagesAsync<T, TPage>(
        string firstUrl, string expectedPath, JsonTypeInfo<TPage> typeInfo,
        Func<TPage, List<T>?> rows, Func<TPage, string?> next, Func<TPage, string?> status,
        int pageSize, int maxPages, CancellationToken ct) where TPage : class
    {
        var items = new List<PolygonObserved<T>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var url = firstUrl;
        for (var pageIndex = 0; pageIndex < maxPages; pageIndex++)
        {
            ct.ThrowIfCancellationRequested();
            var uri = PageUri(url, expectedPath, pageIndex);
            if (!seen.Add(PolygonPagination.GetPageIdentity(uri)))
                throw Failure(pageIndex, "repeated-page");

            var page = await ReadPageAsync(uri.AbsoluteUri, expectedPath, typeInfo, pageIndex, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!IsSuccessStatus(status(page.Value)))
                throw Failure(pageIndex, "provider-status-unavailable");
            if (rows(page.Value) is not { } pageRows)
                throw Failure(pageIndex, "missing-results");
            if (pageRows.Count > pageSize)
                throw Failure(pageIndex, "page-size-exceeded");
            foreach (var row in pageRows)
            {
                ct.ThrowIfCancellationRequested();
                if (row is null)
                    throw Failure(pageIndex, "null-result");
                items.Add(new(row, page.ReceivedAt, status(page.Value)!,
                    (page.Value as PolygonSnapshotResponse)?.RequestId));
            }

            var continuation = next(page.Value);
            if (continuation is null)
                return new(items, pageIndex + 1);
            // An explicit empty/whitespace continuation is malformed, not proof of exhaustion.
            if (string.IsNullOrWhiteSpace(continuation))
                throw Failure(pageIndex + 1, "invalid-continuation");
            url = continuation;
        }
        throw Failure(maxPages, "page-limit-exceeded");
    }

    private async Task<PolygonReadPage<T>> ReadPageAsync<T>(
        string url, string expectedPath, JsonTypeInfo<T> typeInfo, int pagesRead, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        var uri = PageUri(url, expectedPath, pagesRead);
        try
        {
            using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null)
                throw Failure(pagesRead, response.StatusCode == HttpStatusCode.PartialContent ? "partial-http-response" : "http-unavailable");
            var body = await response.Content.ReadFromJsonAsync(typeInfo, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (body is null)
                throw Failure(pagesRead, "missing-response");
            return new(body, _timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OptionsDataUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            or OperationCanceledException or Polly.CircuitBreaker.BrokenCircuitException)
        {
            var reason = ex is JsonException ? "malformed-json" : ex is OperationCanceledException ? "provider-timeout" : "transport-unavailable";
            // HttpClient exceptions can contain the apiKey-bearing request URI. Do not retain or log them.
            _log.Warning("Polygon options read failed with {ReasonCode} after {PagesRead} pages", reason, pagesRead);
            throw Failure(pagesRead, reason);
        }
    }

    private Uri PageUri(string url, string expectedPath, int pagesRead)
    {
        try
        {
            var uri = PolygonPagination.GetAuthenticatedPageUri(url, _apiKey!);
            if (!string.Equals(uri.AbsolutePath, expectedPath, StringComparison.Ordinal))
                throw Failure(pagesRead, "unexpected-pagination-path");
            return uri;
        }
        catch (InvalidOperationException)
        {
            throw Failure(pagesRead, "untrusted-pagination-url");
        }
        catch (UriFormatException)
        {
            throw Failure(pagesRead, "invalid-pagination-url");
        }
    }

    private static bool IsSuccessStatus(string? status) => status is "OK" or "DELAYED";
    private sealed record PolygonReadPage<T>(T Value, DateTimeOffset ReceivedAt);
}
