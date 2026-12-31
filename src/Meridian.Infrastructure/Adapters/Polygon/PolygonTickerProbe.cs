using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Checks the reference response shared by setup, symbol lookup and historical availability.
/// A ticker lookup says nothing about a subscription to stock streams.
/// </summary>
public static class PolygonTickerProbe
{
    public const string Endpoint = PolygonEndpoints.RestBase + "/v3/reference/tickers/AAPL";
    public const int MaxResponseBytes = 1024 * 1024;

    internal static bool IsComplete(HttpResponseMessage response)
        => response.StatusCode == HttpStatusCode.OK && !response.Content.Headers.Contains("Content-Range");

    internal static bool IsSuccessful(JsonElement root)
        => root.ValueKind == JsonValueKind.Object &&
            !root.TryGetProperty("error", out _) && !root.TryGetProperty("errors", out _) &&
            root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
            status.ValueEquals("OK");

    /// <summary>The optional count covers this page, including pages that contain a continuation.</summary>
    internal static bool IsTickerPage(JsonElement root)
        => IsSuccessful(root) && root.TryGetProperty("results", out var rows) && rows.ValueKind == JsonValueKind.Array &&
            (!root.TryGetProperty("count", out var count) ||
                count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n == rows.GetArrayLength());

    internal static bool TryGetOverview(JsonElement root, string symbol, out JsonElement result)
    {
        result = default;
        return IsSuccessful(root) &&
            root.TryGetProperty("results", out result) && result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("ticker", out var ticker) && ticker.ValueKind == JsonValueKind.String &&
            ticker.ValueEquals(symbol);
    }

    /// <summary>Checks a parsed, duplicate-free response to the fixed reference probe.</summary>
    public static bool IsAnswer(JsonElement root) => TryGetOverview(root, "AAPL", out _);

    /// <summary>Check a reference lookup without putting credentials in the URL or accepting an HTTP status alone.</summary>
    public static async Task<(bool Valid, HttpStatusCode Status)> CheckAsync(
        HttpClient client, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(client.Timeout);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        return (await IsAnswerAsync(response, timeout.Token).ConfigureAwait(false), response.StatusCode);
    }

    public static async Task<bool> IsAnswerAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!IsComplete(response) || response.Content.Headers.ContentLength > MaxResponseBytes)
            return false;

        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            return IsAnswer(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
