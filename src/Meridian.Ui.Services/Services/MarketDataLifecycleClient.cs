using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Storage.Lifecycle;

namespace Meridian.Ui.Services;

/// <summary>Whether a host lifecycle read succeeded, and what a failure means.</summary>
public enum LifecycleReadState
{
    /// <summary>The host answered; <see cref="LifecycleRead{T}.Value"/> holds its answer.</summary>
    Available,

    /// <summary>The host does not offer market-data lifecycle services, or could not be reached.</summary>
    NotOffered,

    /// <summary>The signed-in operator lacks the permission this read or action needs.</summary>
    NotPermitted,

    /// <summary>A lifecycle record (receipt log, hold register) cannot be read. Nothing can be shown as verified.</summary>
    Unreadable,

    /// <summary>The request was refused or failed for another reason.</summary>
    Failed
}

/// <summary>One host lifecycle read or action.</summary>
public sealed record LifecycleRead<T>(LifecycleReadState State, T? Value, string? Problem) where T : class
{
    public bool IsAvailable => State == LifecycleReadState.Available && Value is not null;
}

/// <summary>The host's market-data lifecycle endpoints, as the desktop uses them.</summary>
public interface IMarketDataLifecycleApi
{
    Task<LifecycleRead<MarketDataDispositionPreview>> GetDispositionPreviewAsync(int? whatIfRetentionDays, CancellationToken ct = default);

    Task<LifecycleRead<MarketDataArchiveIntegrityReport>> GetArchiveIntegrityAsync(CancellationToken ct = default);

    Task<LifecycleRead<MarketDataArchiveRetrievalPreview>> PreviewArchiveRetrievalAsync(string logicalPath, CancellationToken ct = default);

    /// <summary>
    /// Retrieves an archive. A host refusal (stale preview, occupied destination, altered archive) or
    /// a failed retrieval is <see cref="LifecycleReadState.Available"/> with the host's result, so the
    /// caller shows the host's explanation and refreshed assessment.
    /// </summary>
    Task<LifecycleRead<MarketDataArchiveRetrievalResult>> RetrieveArchiveAsync(MarketDataArchiveRetrievalRequest request, CancellationToken ct = default);

    Task<LifecycleRead<StorageUsageReport>> GetStorageUsageAsync(CancellationToken ct = default);
}

/// <summary>
/// Reads the host's market-data lifecycle endpoints (<c>/api/storage/lifecycle/*</c>) into the same
/// records the host produces. Reads are read-only; the only change it can request is an archive
/// retrieval, which the host binds to the reviewed receipt and never lets overwrite or delete data.
/// </summary>
public sealed class MarketDataLifecycleClient : IMarketDataLifecycleApi
{
    /// <summary>The host writes enum names, not ordinals.</summary>
    internal static readonly JsonSerializerOptions WireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ApiClientService _api;

    public MarketDataLifecycleClient(ApiClientService? api = null)
    {
        _api = api ?? ApiClientService.Instance;
    }

    public Task<LifecycleRead<MarketDataDispositionPreview>> GetDispositionPreviewAsync(int? whatIfRetentionDays, CancellationToken ct = default)
    {
        var route = whatIfRetentionDays is { } days
            ? $"{UiApiRoutes.StorageLifecycleDispositionPreview}?retentionDays={days}"
            : UiApiRoutes.StorageLifecycleDispositionPreview;
        return GetAsync<MarketDataDispositionPreview>(route, ct);
    }

    public Task<LifecycleRead<MarketDataArchiveIntegrityReport>> GetArchiveIntegrityAsync(CancellationToken ct = default) =>
        GetAsync<MarketDataArchiveIntegrityReport>(UiApiRoutes.StorageLifecycleArchiveIntegrity, ct);

    public Task<LifecycleRead<MarketDataArchiveRetrievalPreview>> PreviewArchiveRetrievalAsync(string logicalPath, CancellationToken ct = default) =>
        GetAsync<MarketDataArchiveRetrievalPreview>(
            $"{UiApiRoutes.StorageLifecycleArchiveRetrievalPreview}?logicalPath={Uri.EscapeDataString(logicalPath)}", ct);

    public Task<LifecycleRead<StorageUsageReport>> GetStorageUsageAsync(CancellationToken ct = default) =>
        GetAsync<StorageUsageReport>(UiApiRoutes.StorageLifecycleStorageUsage, ct);

    public async Task<LifecycleRead<MarketDataArchiveRetrievalResult>> RetrieveArchiveAsync(
        MarketDataArchiveRetrievalRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = await _api.PostWithResponseAsync<JsonDocument>(UiApiRoutes.StorageLifecycleArchiveRetrieval, request, ct).ConfigureAwait(false);
        try
        {
            return ClassifyRetrieval(response.StatusCode, response.Success ? response.Data?.RootElement.GetRawText() : response.ErrorMessage, response.IsConnectionError);
        }
        finally
        {
            response.Data?.Dispose();
        }
    }

    private async Task<LifecycleRead<T>> GetAsync<T>(string route, CancellationToken ct) where T : class
    {
        var response = await _api.GetTextWithResponseAsync(route, ct).ConfigureAwait(false);
        return Classify<T>(response.Success, response.StatusCode, response.Success ? response.Data : response.ErrorMessage, response.IsConnectionError);
    }

    /// <summary>Maps a host answer onto a read state. Unknown is never read as an empty answer.</summary>
    public static LifecycleRead<T> Classify<T>(bool success, int statusCode, string? body, bool connectionError = false) where T : class
    {
        if (success)
        {
            var value = TryRead<T>(body);
            return value is not null
                ? new LifecycleRead<T>(LifecycleReadState.Available, value, null)
                : new LifecycleRead<T>(LifecycleReadState.Failed, null, "The host's answer could not be read.");
        }

        return statusCode switch
        {
            _ when connectionError => new LifecycleRead<T>(LifecycleReadState.NotOffered, null, "The host could not be reached."),
            401 or 403 => new LifecycleRead<T>(LifecycleReadState.NotPermitted, null,
                "This needs the View diagnostics or Manage storage permission (retrieving needs Manage storage)."),
            404 or 503 or 0 => new LifecycleRead<T>(LifecycleReadState.NotOffered, null, "The host does not offer market-data lifecycle services."),
            409 => new LifecycleRead<T>(LifecycleReadState.Unreadable, null, ProblemDetail(body) ?? "A lifecycle record cannot be read, so nothing can be shown as verified."),
            400 => new LifecycleRead<T>(LifecycleReadState.Failed, null, ProblemDetail(body) ?? "The host refused the request."),
            _ => new LifecycleRead<T>(LifecycleReadState.Failed, null, ProblemDetail(body) ?? $"The host answered HTTP {statusCode}.")
        };
    }

    /// <summary>
    /// A retrieval answer: 201 Retrieved; 409 Refused or StalePreview and 500 Failed carry the host's
    /// result, which is returned as available so its explanation is shown.
    /// </summary>
    public static LifecycleRead<MarketDataArchiveRetrievalResult> ClassifyRetrieval(int statusCode, string? body, bool connectionError = false)
    {
        if (!connectionError && statusCode is 201 or 200 or 409 or 500 && TryRead<MarketDataArchiveRetrievalResult>(body) is { Assessment: not null } result)
            return new LifecycleRead<MarketDataArchiveRetrievalResult>(LifecycleReadState.Available, result, null);

        return Classify<MarketDataArchiveRetrievalResult>(success: false, statusCode is 200 or 201 ? 500 : statusCode, body, connectionError);
    }

    private static T? TryRead<T>(string? body) where T : class
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(body, WireOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The <c>detail</c> or <c>error</c> of a problem response, when it has one.</summary>
    internal static string? ProblemDetail(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var name in new[] { "detail", "error", "title" })
            {
                if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            }
        }
        catch (JsonException)
        {
            // Not JSON; fall through.
        }

        return null;
    }
}
