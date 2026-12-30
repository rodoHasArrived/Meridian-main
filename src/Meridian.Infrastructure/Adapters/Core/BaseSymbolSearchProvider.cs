using System.Net;
using System.Text.Json;
using Meridian.Core.Exceptions;
using Meridian.Core.Logging;
using Meridian.Core.Subscriptions.Models;
using Meridian.Contracts.Domain;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Resilience;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Base class for symbol search providers that eliminates common boilerplate code.
/// Provides standardized handling of:
/// - HTTP client initialization via factory pattern
/// - Rate limiting with configurable limits
/// - Credential validation and header setup
/// - Disposal pattern
/// - Error handling and logging
/// - Match score calculation
/// </summary>
/// <remarks>
/// Derived classes should override abstract properties and implement the protected
/// abstract methods for provider-specific API integration.
/// </remarks>
[ImplementsAdr("ADR-001", "Base symbol search provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
public abstract class BaseSymbolSearchProvider : IFilterableSymbolSearchProvider, IDisposable
{
    protected readonly BackfillProviderRuntimeOptions? RuntimeOptions;
    protected readonly HttpClient Http;
    protected readonly RateLimiter RateLimiter;
    protected virtual RateLimiter RequestRateLimiter => RateLimiter;
    protected virtual bool OwnsHttpRetries => false;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _lifetime = new();
    protected readonly ILogger Log;
    protected bool Disposed;


    /// <summary>
    /// Unique identifier for the provider (e.g., "alpaca", "finnhub").
    /// </summary>
    public abstract string Name { get; }

    /// <summary>
    /// Human-readable display name for the provider.
    /// </summary>
    public abstract string DisplayName { get; }

    /// <summary>
    /// Named HTTP client identifier from HttpClientNames.
    /// </summary>
    protected abstract string HttpClientName { get; }

    /// <summary>
    /// Base URL for the provider's API.
    /// </summary>
    protected abstract string BaseUrl { get; }

    /// <summary>
    /// Environment variable name for the API key.
    /// </summary>
    protected abstract string ApiKeyEnvVar { get; }

    /// <summary>
    /// Alternate environment variable names for the API key (using __ notation).
    /// </summary>
    protected virtual IReadOnlyList<string> AlternateApiKeyEnvVars => Array.Empty<string>();



    /// <summary>
    /// Priority for this provider (lower = higher priority).
    /// Default is 50.
    /// </summary>
    public virtual int Priority => 50;

    /// <summary>
    /// Maximum requests allowed per rate limit window.
    /// </summary>
    protected virtual int MaxRequestsPerWindow => 60;

    /// <summary>
    /// Duration of the rate limit window.
    /// </summary>
    protected virtual TimeSpan RateLimitWindow => TimeSpan.FromMinutes(1);

    /// <summary>
    /// Minimum delay between requests.
    /// </summary>
    protected virtual TimeSpan MinRequestDelay => TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Supported asset types for filtering.
    /// </summary>
    public virtual IReadOnlyList<string> SupportedAssetTypes => Array.Empty<string>();

    /// <summary>
    /// Supported exchanges for filtering.
    /// </summary>
    public virtual IReadOnlyList<string> SupportedExchanges => Array.Empty<string>();


    /// <summary>
    /// API key loaded from environment variables.
    /// </summary>
    protected string? ApiKey { get; private set; }

    /// <summary>
    /// Initialize the base provider with common infrastructure.
    /// </summary>
    /// <param name="apiKey">Optional API key (loads from environment if not provided).</param>
    /// <param name="httpClient">Optional HTTP client (uses factory if not provided).</param>
    /// <param name="log">Optional logger.</param>
    protected BaseSymbolSearchProvider(string? apiKey = null, HttpClient? httpClient = null, ILogger? log = null, TimeProvider? timeProvider = null, BackfillProviderRuntimeOptions? runtimeOptions = null)
    {
        RuntimeOptions = runtimeOptions;
        Log = log ?? LoggingSetup.ForContext(GetType());
        _timeProvider = timeProvider ?? TimeProvider.System;

        // Load API key from parameter or environment
        ApiKey = apiKey ?? LoadApiKeyFromEnvironment();

        // Initialize HTTP client using factory pattern (TD-10 compliance)
        Http = httpClient ?? HttpClientFactoryProvider.CreateClient(HttpClientName);
        ConfigureHttpClientHeaders();

        // Initialize rate limiter with provider-specific settings
        RateLimiter = new RateLimiter(MaxRequestsPerWindow, RateLimitWindow, MinRequestDelay, Log, _timeProvider);
    }

    /// <summary>
    /// Load API key from environment variables.
    /// Checks primary env var first, then alternates.
    /// </summary>
    private string? LoadApiKeyFromEnvironment()
    {
        var key = Environment.GetEnvironmentVariable(ApiKeyEnvVar);
        if (!string.IsNullOrEmpty(key))
            return key;

        foreach (var altEnvVar in AlternateApiKeyEnvVars)
        {
            key = Environment.GetEnvironmentVariable(altEnvVar);
            if (!string.IsNullOrEmpty(key))
                return key;
        }

        return null;
    }

    /// <summary>
    /// Configure HTTP client headers. Override to add provider-specific headers.
    /// </summary>
    protected virtual void ConfigureHttpClientHeaders()
    {
        Http.DefaultRequestHeaders.Add("User-Agent", "Meridian/1.0");
    }

    /// <summary>Apply provider-specific authorization to one request without modifying a shared client.</summary>
    protected virtual HttpRequestMessage CreateLookupRequest(string url) => new(HttpMethod.Get, url);

    /// <summary>
    /// Check if the provider has valid credentials configured.
    /// </summary>
    protected virtual bool HasValidCredentials()
    {
        return !string.IsNullOrEmpty(ApiKey);
    }

    /// <summary>
    /// Check if the provider is available (credentials configured and API reachable).
    /// </summary>
    public virtual async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (!HasValidCredentials())
        {
            Log.Debug("{Provider} API credentials not configured", Name);
            return false;
        }

        try
        {
            // Default health check: try a simple search
            var results = await SearchAsync("AAPL", 1, ct).ConfigureAwait(false);
            return results.Count > 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Search for symbols matching the query (simple overload).
    /// </summary>
    public Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(
        string query,
        int limit = 10,
        CancellationToken ct = default)
    {
        return SearchAsync(query, limit, null, null, ct);
    }

    /// <summary>
    /// Search for symbols with filtering options.
    /// </summary>
    public async Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(
        string query,
        int limit = 10,
        string? assetType = null,
        string? exchange = null,
        CancellationToken ct = default)
        => (await SearchCoreAsync(query, limit, assetType, exchange, SearchMode.Tolerant, ct).ConfigureAwait(false)).Results;

    /// <summary>Candidate review lookup: HTTP and transport failures must not become empty matches.</summary>
    public async Task<IReadOnlyList<SymbolSearchResult>> SearchAuthoritativeAsync(
        string query, int limit = 10, string? assetType = null, string? exchange = null, CancellationToken ct = default)
        => (await SearchCoreAsync(query, limit, assetType, exchange, SearchMode.Authoritative, ct).ConfigureAwait(false)).Results;

    /// <summary>Autocomplete lookup with explicit transport failure and best-effort row decoding.</summary>
    public Task<(IReadOnlyList<SymbolSearchResult> Results, bool Completed)> SearchForAutocompleteAsync(
        string query, int limit, string? assetType, string? exchange, CancellationToken ct)
        => SearchCoreAsync(query, limit, assetType, exchange, SearchMode.Autocomplete, ct);

    private enum SearchMode
    {
        Tolerant,
        Autocomplete,
        Authoritative
    }

    private async Task<(IReadOnlyList<SymbolSearchResult> Results, bool Completed)> SearchCoreAsync(
        string query, int limit, string? assetType, string? exchange, SearchMode mode, CancellationToken ct)
    {
        ThrowIfDisposed();
        var failOnProviderError = mode != SearchMode.Tolerant;

        if (string.IsNullOrWhiteSpace(query))
            return ([], false);

        if (limit <= 0)
            return ([], false);

        if (!HasValidCredentials())
        {
            if (failOnProviderError)
                throw new ProviderSearchException(ProviderSearchFailure.CredentialsUnavailable, "Provider credentials are unavailable.");
            return ([], false);
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        ct = cancellation.Token;
        await RequestRateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        try
        {
            var url = BuildSearchUrl(query, assetType, exchange);
            using var request = CreateLookupRequest(url);
            if (OwnsHttpRetries)
                request.Options.Set(SharedResiliencePolicies.ProviderOwnsRetries, true);
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            ApplyResponseCooldown(response);

            if (!response.IsSuccessStatusCode)
            {
                if (CreateRateLimitException(response, query) is { } rateLimit)
                    throw rateLimit;

                Log.Warning("{Provider} search returned {Status} for query {Query}",
                    Name, response.StatusCode, query);
                if (failOnProviderError)
                    response.EnsureSuccessStatusCode();
                return ([], false);
            }

            if (IsPartial(response))
            {
                if (!failOnProviderError)
                    return ([], false);
                throw new ProviderSearchException(ProviderSearchFailure.IncompleteResponse,
                    "Provider search returned a partial response.");
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (CreateQuotaLimitException(json, query) is { } quotaLimit)
                throw quotaLimit;

            var results = mode == SearchMode.Authoritative
                ? DeserializeAuthoritativeSearchResults(json, query)
                : DeserializeSearchResults(json, query);

            // Apply additional filtering if provider doesn't support it natively
            results = ApplyFilters(results, assetType, exchange);

            var matches = results.OrderByDescending(r => r.MatchScore).Take(limit).ToList();
            var completed = mode != SearchMode.Autocomplete || matches.Count > 0 || IsConfirmedEmptyAutocomplete(json);
            return (matches, completed);
        }
        catch (RateLimitException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{Provider} search failed for query {Query}", Name, query);
            if (failOnProviderError)
                throw;
            return ([], false);
        }
    }

    /// <summary>
    /// Get detailed information about a specific symbol.
    /// </summary>
    public async Task<SymbolDetails?> GetDetailsAsync(SymbolId symbol, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (string.IsNullOrWhiteSpace(symbol.Value))
            return null;

        if (!HasValidCredentials())
            return null;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        ct = cancellation.Token;
        await RequestRateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var symbolValue = symbol.Value;

        try
        {
            var url = BuildDetailsUrl(symbolValue);
            using var request = CreateLookupRequest(url);
            if (OwnsHttpRetries)
                request.Options.Set(SharedResiliencePolicies.ProviderOwnsRetries, true);
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            ApplyResponseCooldown(response);

            if (!response.IsSuccessStatusCode || IsPartial(response))
            {
                if (CreateRateLimitException(response, symbolValue) is { } rateLimit)
                    throw rateLimit;

                Log.Debug("{Provider} details returned {Status} for {Symbol}",
                    Name, response.StatusCode, symbol);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (CreateQuotaLimitException(json, symbolValue) is { } quotaLimit)
                throw quotaLimit;

            return await DeserializeDetailsAsync(json, symbolValue, ct).ConfigureAwait(false);
        }
        catch (RateLimitException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{Provider} details lookup failed for {Symbol}", Name, symbol);
            return null;
        }
    }


    private static bool IsPartial(HttpResponseMessage response)
        => response.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.Accepted ||
            response.Content.Headers.Contains("Content-Range");

    /// <summary>
    /// Build the URL for a search request.
    /// </summary>
    /// <param name="query">Search query.</param>
    /// <param name="assetType">Optional asset type filter.</param>
    /// <param name="exchange">Optional exchange filter.</param>
    /// <returns>Complete URL for the search request.</returns>
    protected abstract string BuildSearchUrl(string query, string? assetType, string? exchange);

    /// <summary>
    /// Build the URL for a symbol details request.
    /// </summary>
    /// <param name="symbol">Normalized symbol.</param>
    /// <returns>Complete URL for the details request.</returns>
    protected abstract string BuildDetailsUrl(string symbol);

    /// <summary>
    /// Deserialize the search response JSON into results.
    /// </summary>
    /// <param name="json">Response JSON.</param>
    /// <param name="query">Original search query (for match scoring).</param>
    /// <returns>List of search results.</returns>
    protected abstract IEnumerable<SymbolSearchResult> DeserializeSearchResults(string json, string query);

    /// <summary>Confirms an empty vendor population that can safely be cached by autocomplete.</summary>
    protected virtual bool IsConfirmedEmptyAutocomplete(JsonElement response) => false;

    private bool IsConfirmedEmptyAutocomplete(string json)
    {
        // A tolerant decoder may discard every row. Require a recognized empty response
        // from the provider before treating zero results as cacheable.
        using var document = JsonDocument.Parse(json);
        return IsConfirmedEmptyAutocomplete(document.RootElement);
    }

    /// <summary>Checks the shape of a named, explicitly empty result array.</summary>
    protected static bool HasEmptyResultArray(JsonElement response, string property)
        => response.ValueKind == JsonValueKind.Object && response.TryGetProperty(property, out var rows)
            && rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() == 0;

    /// <summary>
    /// Decode explicit candidate-review evidence. Providers whose ordinary decoder tolerates
    /// invalid responses override this hook so decoding failures remain unavailable evidence.
    /// </summary>
    protected virtual IEnumerable<SymbolSearchResult> DeserializeAuthoritativeSearchResults(string json, string query)
        => throw new ProviderSearchException(ProviderSearchFailure.Unavailable,
            "This provider does not support authoritative response decoding.");

    /// <summary>
    /// Deserialize the details response JSON into a SymbolDetails object.
    /// </summary>
    /// <param name="json">Response JSON.</param>
    /// <param name="symbol">Normalized symbol.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Symbol details or null if not found.</returns>
    protected abstract Task<SymbolDetails?> DeserializeDetailsAsync(string json, string symbol, CancellationToken ct);

    /// <summary>
    /// Allows providers that expose actionable throttle metadata to preserve it
    /// instead of reducing every non-success response to an empty result.
    /// </summary>
    protected virtual RateLimitException? CreateRateLimitException(
        HttpResponseMessage response,
        string symbol)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return null;

        var retryAfter = HttpResiliencePolicy.ExtractRetryAfter(response, _timeProvider);

        return new RateLimitException(
            $"{DisplayName} symbol search rate limit exceeded for {symbol}.",
            provider: Name,
            symbol: symbol,
            retryAfter: retryAfter ?? RateLimitWindow,
            requestLimit: MaxRequestsPerWindow);
    }

    /// <summary>
    /// Maps successful HTTP responses that carry a structured quota-exhaustion signal to the
    /// same typed failure as HTTP 429. Derived providers can extend the structured detector for
    /// vendor-specific response envelopes without relying on arbitrary message text.
    /// </summary>
    protected virtual bool IsQuotaExceededResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ContainsStructuredQuotaSignal(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private RateLimitException? CreateQuotaLimitException(string json, string symbol)
    {
        if (!IsQuotaExceededResponse(json))
            return null;
        RequestRateLimiter.ApplyCooldown(RateLimitWindow);
        return new RateLimitException(
                $"{DisplayName} symbol search quota was exhausted for {symbol}.",
                provider: Name,
                symbol: symbol,
                retryAfter: RateLimitWindow,
                requestLimit: MaxRequestsPerWindow);
    }

    private void ApplyResponseCooldown(HttpResponseMessage response)
    {
        var retryAfter = HttpResiliencePolicy.ExtractRetryAfter(response, _timeProvider);
        if (retryAfter is { } delay)
            RequestRateLimiter.ApplyCooldown(delay);
        else if (response.StatusCode == HttpStatusCode.TooManyRequests)
            RequestRateLimiter.ApplyCooldown(RateLimitWindow);
    }

    private static bool ContainsStructuredQuotaSignal(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (IsRateLimitCodeProperty(property) ||
                    IsTrueQuotaFlag(property) ||
                    ContainsStructuredQuotaSignal(property.Value))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (ContainsStructuredQuotaSignal(item))
                    return true;
            }
        }

        return false;
    }

    private static bool IsRateLimitCodeProperty(JsonProperty property)
    {
        if (!property.Name.Equals("code", StringComparison.OrdinalIgnoreCase) &&
            !property.Name.Equals("status", StringComparison.OrdinalIgnoreCase) &&
            !property.Name.Equals("statusCode", StringComparison.OrdinalIgnoreCase) &&
            !property.Name.Equals("error_code", StringComparison.OrdinalIgnoreCase) &&
            !property.Name.Equals("errorCode", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return property.Value.ValueKind switch
        {
            JsonValueKind.Number => property.Value.TryGetInt32(out var code) && code == 429,
            JsonValueKind.String => property.Value.GetString() is { } value &&
                (value.Equals("429", StringComparison.OrdinalIgnoreCase) ||
                 value.Equals("TooManyRequests", StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private static bool IsTrueQuotaFlag(JsonProperty property)
        => (property.Name.Equals("quotaExceeded", StringComparison.OrdinalIgnoreCase) ||
            property.Name.Equals("rateLimitExceeded", StringComparison.OrdinalIgnoreCase)) &&
           property.Value.ValueKind == JsonValueKind.True;



    /// <summary>
    /// Apply filters to results. Override if provider supports filtering natively.
    /// </summary>
    protected virtual IEnumerable<SymbolSearchResult> ApplyFilters(
        IEnumerable<SymbolSearchResult> results,
        string? assetType,
        string? exchange)
    {
        if (!string.IsNullOrEmpty(assetType))
        {
            results = results.Where(r =>
                r.AssetType?.Equals(assetType, StringComparison.OrdinalIgnoreCase) == true);
        }

        if (!string.IsNullOrEmpty(exchange))
        {
            results = results.Where(r =>
                r.Exchange?.Contains(exchange, StringComparison.OrdinalIgnoreCase) == true);
        }

        return results;
    }



    /// <summary>
    /// Calculate match score using the shared utility.
    /// </summary>
    protected static int CalculateMatchScore(string query, string symbol, string? name, int position)
        => SymbolSearchUtility.CalculateMatchScore(query, symbol, name, position);

    /// <summary>
    /// Deserialize JSON with error handling.
    /// </summary>
    protected T? DeserializeJson<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "Failed to parse {Provider} response", Name);
            return null;
        }
    }

    /// <summary>
    /// Throw if the provider has been disposed.
    /// </summary>
    protected void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
    }



    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (Disposed)
            return;
        Disposed = true;

        if (disposing)
        {
            _lifetime.Cancel();
            // Concurrent operations may still be linking this token. Keep the source
            // alive until they finish, without disposing a registry-owned quota limiter.
            RateLimiter.Dispose();
            Http.Dispose();
        }
    }

}
