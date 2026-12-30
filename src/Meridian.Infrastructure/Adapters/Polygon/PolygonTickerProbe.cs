using System.Net;
using System.Text.Json;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Checks the reference response shared by setup and historical availability.
/// A ticker lookup says nothing about a subscription to stock streams.
/// </summary>
public static class PolygonTickerProbe
{
    public const string Endpoint = PolygonEndpoints.RestBase + "/v3/reference/tickers/AAPL";
    public const int MaxResponseBytes = 1024 * 1024;

    public static async Task<bool> IsAnswerAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range") ||
            response.Content.Headers.ContentLength > MaxResponseBytes)
            return false;

        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                !root.TryGetProperty("error", out _) && !root.TryGetProperty("errors", out _) &&
                root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
                status.ValueEquals("OK") &&
                root.TryGetProperty("results", out var result) && result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("ticker", out var ticker) && ticker.ValueKind == JsonValueKind.String &&
                ticker.ValueEquals("AAPL");
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
