using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Core.Exceptions;
using Meridian.Core.Logging;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Contracts;
using Meridian.ProviderSdk;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Resilience;
using Meridian.Infrastructure.Utilities;
using Polly;
using Serilog;

// Use centralized HttpHandleResult from HttpResiliencePolicy
using HttpHandleResult = Meridian.Infrastructure.Resilience.HttpHandleResult;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Base class for historical data providers to eliminate duplicate code patterns
/// across all backfill provider implementations. Provides common functionality for:
/// - Rate limiting initialization and management
/// - HTTP client setup and error handling
/// - HTTP resilience (retry, circuit breaker, timeout)
/// - Credential validation
/// - Symbol normalization
/// - Disposed state tracking
/// </summary>
/// <remarks>
/// Derived classes inherit:
/// - <see cref="IRateLimitAwareProvider"/> implementation with virtual <see cref="OnRateLimitHit"/> event
/// - Centralized HTTP error handling via <see cref="HandleHttpResponseAsync"/>
/// - HTTP resilience pipeline for transient fault handling
/// - Rate limit tracking and Retry-After extraction
/// </remarks>
[ImplementsAdr("ADR-001", "Base historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
public abstract class BaseHistoricalDataProvider : IHistoricalDataProvider, IRateLimitAwareProvider, IBackfillRequestMeteredProvider, IDisposable
{
    private static readonly JsonSerializerOptions ReflectionJsonOptions = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    protected readonly BackfillProviderRuntimeOptions? RuntimeOptions;
    protected readonly HttpClient Http;
    protected readonly RateLimiter RateLimiter;
    /// <summary>The request budget; capabilities sharing a vendor quota can override it.</summary>
    protected virtual RateLimiter RequestRateLimiter => RateLimiter;
    protected readonly ILogger Log;
    protected readonly ResiliencePipeline<HttpResponseMessage> ResiliencePipeline;
    private readonly HttpResponseHandler _responseHandler;
    private readonly ResiliencePipeline<HttpResponseMessage> _requestTimeoutPipeline;
    private readonly object _rateLimitSync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TimeProvider _timeProvider;
    private readonly ConditionalWeakTable<HttpResponseMessage, object> _responsesWithCooldown = new();

    private DateTimeOffset? _rateLimitResetsAt;
    private bool _isRateLimited;
    protected bool Disposed;


    /// <summary>
    /// Unique identifier for the provider (e.g., "alpaca", "tiingo").
    /// </summary>
    public abstract string Name { get; }

    /// <inheritdoc />
    public virtual string CoverageFeed => "default";

    /// <inheritdoc cref="IHistoricalDataProvider.DeclaredDailyPriceBasis" />
    public virtual HistoricalPriceBasis DeclaredDailyPriceBasis => HistoricalPriceBasis.Unknown;

    /// <summary>
    /// Human-readable display name.
    /// </summary>
    public abstract string DisplayName { get; }

    /// <summary>
    /// Description of the provider's capabilities.
    /// </summary>
    public abstract string Description { get; }

    /// <summary>
    /// Named HTTP client identifier from HttpClientNames.
    /// </summary>
    protected abstract string HttpClientName { get; }



    public virtual int Priority => 100;
    public virtual TimeSpan RateLimitDelay => TimeSpan.Zero;
    public virtual int MaxRequestsPerWindow => int.MaxValue;
    public virtual TimeSpan RateLimitWindow => TimeSpan.FromHours(1);
    protected virtual bool HasKnownQuota => true;

    /// <summary>
    /// Consolidated capability flags for this provider.
    /// Override in derived classes to specify supported features.
    /// </summary>
    /// <remarks>
    /// Use static factory methods for common patterns:
    /// - <see cref="HistoricalDataCapabilities.None"/> (default)
    /// - <see cref="HistoricalDataCapabilities.BarsOnly"/>
    /// - <see cref="HistoricalDataCapabilities.FullFeatured"/>
    /// </remarks>
    public virtual HistoricalDataCapabilities Capabilities => HistoricalDataCapabilities.None;

    /// <summary>
    /// Whether this provider returns split/dividend adjusted prices.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Provided for backwards compatibility.</remarks>
    public bool SupportsAdjustedPrices => Capabilities.AdjustedPrices;

    /// <summary>
    /// Whether this provider supports intraday bar data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Provided for backwards compatibility.</remarks>
    public bool SupportsIntraday => Capabilities.Intraday;

    /// <summary>
    /// Whether this provider includes dividend data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Provided for backwards compatibility.</remarks>
    public bool SupportsDividends => Capabilities.Dividends;

    /// <summary>
    /// Whether this provider includes split data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Provided for backwards compatibility.</remarks>
    public bool SupportsSplits => Capabilities.Splits;

    /// <summary>
    /// Whether this provider supports historical quote (NBBO) data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Provided for backwards compatibility.</remarks>
    public bool SupportsQuotes => Capabilities.Quotes;

    /// <summary>
    /// Whether this provider supports historical trade data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Provided for backwards compatibility.</remarks>
    public bool SupportsTrades => Capabilities.Trades;

    /// <summary>
    /// Whether this provider supports historical auction data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Provided for backwards compatibility.</remarks>
    public bool SupportsAuctions => Capabilities.Auctions;

    /// <summary>
    /// Market regions/countries supported (e.g., "US", "UK", "DE").
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Provided for backwards compatibility.</remarks>
    public IReadOnlyList<string> SupportedMarkets => Capabilities.SupportedMarkets;



    /// <summary>
    /// Event raised when the provider hits a rate limit (HTTP 429).
    /// Derived classes can subscribe or override to handle rate limit events.
    /// </summary>
    public virtual event Action<RateLimitInfo>? OnRateLimitHit;

    /// <summary>
    /// Raises the <see cref="OnRateLimitHit"/> event.
    /// </summary>
    protected virtual void RaiseRateLimitHit(RateLimitInfo info)
    {
        OnRateLimitHit?.Invoke(info);
    }


    /// <summary>
    /// Initialize the base provider with common infrastructure.
    /// </summary>
    /// <param name="httpClient">Optional HTTP client (uses factory if not provided).</param>
    /// <param name="log">Optional logger.</param>
    /// <param name="enableResilience">Whether to enable HTTP resilience (retry, circuit breaker). Default: true.</param>
    /// <param name="timeProvider">Clock used for rate-limit snapshots and expiry.</param>
    /// <param name="runtimeOptions">Configured provider runtime settings, when available.</param>
    protected BaseHistoricalDataProvider(
        HttpClient? httpClient = null,
        ILogger? log = null,
        bool enableResilience = true,
        TimeProvider? timeProvider = null,
        BackfillProviderRuntimeOptions? runtimeOptions = null)
    {
        if (runtimeOptions?.Requests is < 1 || runtimeOptions?.Window is { } window && window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(runtimeOptions), "Rate limits and windows must be positive.");
        RuntimeOptions = runtimeOptions;
        Log = log ?? LoggingSetup.ForContext(GetType());
        Http = httpClient ?? HttpClientFactoryProvider.CreateClient(HttpClientName);
        _timeProvider = timeProvider ?? TimeProvider.System;

        // Initialize rate limiter with provider-specific settings
        RateLimiter = new RateLimiter(
            MaxRequestsPerWindow,
            RateLimitWindow,
            RateLimitDelay,
            Log,
            _timeProvider);

        // Quota and provider cooldown waits can legitimately exceed five minutes. Keep
        // those waits cancellable by the caller, with bounded retries and per-send timeouts.
        ResiliencePipeline = enableResilience
            ? HttpResiliencePolicy.CreateComprehensivePipeline(
                maxRetries: 3,
                retryBaseDelay: TimeSpan.FromSeconds(1),
                circuitBreakerFailureThreshold: 5,
                circuitBreakerDuration: TimeSpan.FromSeconds(30),
                requestTimeout: TimeSpan.FromSeconds(30),
                timeProvider: _timeProvider,
                includeAttemptTimeout: false,
                includeTotalTimeout: false)
            : ResiliencePipeline<HttpResponseMessage>.Empty;
        _requestTimeoutPipeline = enableResilience
            ? HttpResiliencePolicy.CreateTimeoutPipeline(TimeSpan.FromSeconds(30), _timeProvider)
            : ResiliencePipeline<HttpResponseMessage>.Empty;

        // Initialize centralized HTTP response handler (Name property must be available).
        // Name is abstract, so derived class must implement it before this runs.
        _responseHandler = new HttpResponseHandler(GetType().Name, Log);
    }


    /// <summary>
    /// Normalize a symbol using the standard approach.
    /// Override in derived class for provider-specific normalization.
    /// </summary>
    protected virtual string NormalizeSymbol(string symbol)
    {
        return SymbolNormalization.Normalize(symbol);
    }

    /// <summary>
    /// Normalize multiple symbols.
    /// </summary>
    protected IReadOnlyList<string> NormalizeSymbols(IEnumerable<string> symbols)
    {
        return symbols.Select(NormalizeSymbol).Distinct().ToList();
    }



    /// <summary>
    /// Wait for a rate limit slot before making a request.
    /// </summary>
    protected Task WaitForRateLimitSlotAsync(CancellationToken ct)
    {
        var scope = HistoricalBackfillRequestScope.Current;
        return RequestRateLimiter.WaitForUnitsAsync(1, scope?.HeadroomPercent(this) ?? 0,
            scope is null ? null : wait => scope.Throttled(Name, "quota-admission", wait), ct);
    }

    /// <summary>
    /// Record that a rate limit was hit.
    /// </summary>
    protected void RecordRateLimitHit(TimeSpan? retryAfter)
    {
        var duration = retryAfter is { } value ? (value > TimeSpan.Zero ? value : TimeSpan.Zero) : RateLimitWindow;
        RequestRateLimiter.ApplyCooldown(duration);
        DateTimeOffset resetAt;
        lock (_rateLimitSync)
        {
            _isRateLimited = true;
            resetAt = RequestRateLimiter.GetCooldownUntil() ?? _timeProvider.GetUtcNow();
            _rateLimitResetsAt = resetAt;
        }

        Log.Warning("{Provider} rate limit hit. Resets at {ResetsAt}", Name, resetAt);
    }

    /// <summary>
    /// Get current rate limit information.
    /// </summary>
    public RateLimitInfo GetRateLimitInfo()
    {
        lock (_rateLimitSync)
        {
            var budget = RequestRateLimiter.GetBudgetStatus();
            return GetRateLimitInfo(budget);
        }
    }

    /// <inheritdoc />
    public ProviderRateLimitDiagnosticSnapshot GetRateLimitDiagnosticsSnapshot()
    {
        lock (_rateLimitSync)
        {
            var budget = RequestRateLimiter.GetBudgetStatus();
            var info = GetRateLimitInfo(budget);
            var dailyLimited = budget.DailyMaximum is { } daily && budget.DailyUnitsUsed >= daily;
            return new ProviderRateLimitDiagnosticSnapshot(
                info.ProviderName,
                ProviderRateLimitSurfaces.Historical,
                budget.ObservedAt,
                info.RequestsMade,
                info.MaxRequests,
                info.Window,
                info.IsLimited,
                info.ResetsAt,
                Math.Max(info.UsageRatio, budget.DailyMaximum is { } maximum ? (double)budget.DailyUnitsUsed!.Value / maximum : 0),
                dailyLimited ? "daily-quota" : budget.UnitsInWindow >= budget.Maximum ? "window-quota" : info.IsLimited ? "provider-response" : null)
            {
                QuotaKnown = HasKnownQuota,
                QuotaUnit = budget.Unit,
                DailyUnitsUsed = budget.DailyUnitsUsed,
                DailyMaximum = budget.DailyMaximum,
                DailyResetsAt = budget.DailyResetsAt,
                DailyResetPolicy = budget.DailyMaximum.HasValue
                    ? budget.DailyReset == DailyQuotaResetMode.UtcMidnight ? "utc-midnight" : "rolling-24-hours"
                    : null
            };
        }
    }

    private RateLimitInfo GetRateLimitInfo(RequestBudgetStatus usage)
    {
        var observedAt = usage.ObservedAt;
        if (usage.CooldownUntil is { } sharedReset && sharedReset > observedAt)
        {
            _isRateLimited = true;
            _rateLimitResetsAt = sharedReset;
        }
        if (_isRateLimited && _rateLimitResetsAt is { } resetAt && observedAt >= resetAt)
        {
            _isRateLimited = false;
            _rateLimitResetsAt = null;
        }

        var quotaLimited = usage.UnitsInWindow >= usage.Maximum ||
            (usage.DailyMaximum is { } daily && usage.DailyUnitsUsed >= daily);
        var reset = _rateLimitResetsAt;
        if (quotaLimited && usage.NextAvailableAt is { } available && (reset is null || available > reset))
            reset = available;

        return new RateLimitInfo(
            Name,
            usage.UnitsInWindow,
            usage.Maximum,
            usage.Window,
            reset,
            _isRateLimited || quotaLimited,
            reset.HasValue ? reset.Value - observedAt : null
        );
    }

    /// <summary>
    /// Execute an HTTP GET request with rate limiting, resilience, and standard error handling.
    /// </summary>
    /// <param name="url">The URL to request.</param>
    /// <param name="symbol">Symbol for logging context.</param>
    /// <param name="dataType">Data type for logging context (e.g., "bars", "quotes").</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="maxResponseBytes">Optional per-attempt body limit, enforced inside the network timeout.</param>
    /// <returns>The HTTP response message.</returns>
    protected async Task<HttpResponseMessage> ExecuteGetAsync(string url, string symbol, string dataType, CancellationToken ct, int? maxResponseBytes = null)
        => (await ExecuteObservedGetAsync(url, symbol, dataType, ct, maxResponseBytes).ConfigureAwait(false)).Response;

    // A quota wait or retry can change the requested range's age. Use the
    // timestamps of the final HTTP attempt, before deserialization or retention.
    private protected async Task<(HttpResponseMessage Response, string Request, DateTimeOffset ReceivedAt)> ExecuteObservedGetAsync(
        string url, string symbol, string dataType, CancellationToken ct, int? maxResponseBytes = null,
        Func<DateTimeOffset, DateTimeOffset, string>? classify = null)
    {
        ThrowIfDisposed();
        var observation = HistoricalBackfillRequestScope.Current;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        Log.Debug("Requesting {Provider} {DataType} for {Symbol}: {Url}", Name, dataType, symbol, RedactSensitiveQueryParameters(url));

        // This pipeline is the sole retry owner. Reserve quota inside its callback so
        // every send, including retries, consumes a slot. Factory retry handlers opt out.
        var sentAt = default(DateTimeOffset);
        var receivedAt = default(DateTimeOffset);
        var final = await ResiliencePipeline.ExecuteAsync(async token =>
        {
            await WaitForRateLimitSlotAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Options.Set(SharedResiliencePolicies.ProviderOwnsRetries, true);
            // Quota waiting observes caller cancellation; the network attempt gets its
            // own fresh timeout only after it is admitted by the shared limiter.
            var response = await _requestTimeoutPipeline.ExecuteAsync(
                async sendToken =>
                {
                    observation?.RequestStarted(Name);
                    if (classify is not null)
                        sentAt = _timeProvider.GetUtcNow();
                    if (maxResponseBytes is not { } limit)
                        return await Http.SendAsync(request, sendToken).ConfigureAwait(false);

                    var bounded = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, sendToken).ConfigureAwait(false);
                    try
                    {
                        await bounded.Content.LoadIntoBufferAsync(limit, sendToken).ConfigureAwait(false);
                        return bounded;
                    }
                    catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
                    {
                        // Retrying cannot fix a local buffer limit. Keep the HTTP status and
                        // Retry-After on a refusal without passing its oversized body on.
                        if (!bounded.IsSuccessStatusCode)
                        {
                            bounded.Content.Dispose();
                            bounded.Content = null;
                            return bounded;
                        }
                        bounded.Dispose();
                        throw new DataProviderException("Historical response exceeded the configured size limit.", Name, symbol);
                    }
                    catch
                    {
                        bounded.Dispose();
                        throw;
                    }
                },
                token).ConfigureAwait(false);
            receivedAt = _timeProvider.GetUtcNow();
            var retryAfter = HttpResiliencePolicy.ExtractRetryAfter(response, _timeProvider);
            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                (!response.IsSuccessStatusCode && retryAfter.HasValue))
            {
                ObserveThrottleResponse(response, retryAfter ?? TimeSpan.FromSeconds(60));
                // The backfill caller reports 429 after deciding whether it can retry or rotate.
                if (response.StatusCode != HttpStatusCode.TooManyRequests)
                    observation?.Throttled(Name, "provider-backoff", retryAfter);
            }
            return response;
        }, cancellation.Token).ConfigureAwait(false);
        var kind = classify?.Invoke(sentAt, receivedAt) ?? dataType;
        if (ProviderHistoricalAccessLog.RefusalOf(final.StatusCode) is { } refusal)
            RecordHistoricalAccess(kind, refusal, receivedAt);
        else if (final.IsSuccessStatusCode && !RefusesInResponseBody)
            RecordHistoricalAccess(kind, refusal: null, receivedAt);
        return (final, kind, receivedAt);
    }

    /// <summary>
    /// True when the vendor can refuse a request with a success status and a message in the body. Such a
    /// provider calls <see cref="RecordHistoricalAccess"/> itself once it has read the body.
    /// </summary>
    protected virtual bool RefusesInResponseBody => false;

    /// <summary>
    /// Keeps the vendor's last answer or refusal for the connection this adapter was built from. It is
    /// separate from failure tracking: errors are still raised, counted and retried as before.
    /// </summary>
    protected void RecordHistoricalAccess(string dataType, HistoricalAccessRefusal? refusal)
        => RecordHistoricalAccess(dataType, refusal, _timeProvider.GetUtcNow());

    /// <summary>For body-validated responses, keep the receipt time even if local processing finishes later.</summary>
    protected void RecordHistoricalAccess(string dataType, HistoricalAccessRefusal? refusal, DateTimeOffset receivedAt,
        bool delayed = false) => ProviderHistoricalAccessLog.Shared.Record(this, dataType, refusal, receivedAt, delayed);

    private void ObserveThrottleResponse(HttpResponseMessage response, TimeSpan? retryAfter)
    {
        RateLimitInfo quota;
        lock (_rateLimitSync)
        {
            if (_responsesWithCooldown.TryGetValue(response, out _))
                return;

            RecordRateLimitHit(retryAfter);
            quota = GetRateLimitInfo();
            _responsesWithCooldown.Add(response, new object());
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            ProviderRateLimitHistory.Current.RecordHttpThrottle(response, Name, quota);
        RaiseRateLimitHit(quota);
    }

    // The composite can encounter the same provider failure later in the call chain. Preserve
    // the response observation when translating it, or record a vendor's body-level quota error.
    protected RateLimitException CreateRateLimitException(
        string message, string symbol, TimeSpan? retryAfter = null, HttpResponseMessage? response = null)
    {
        var exception = new RateLimitException(message, provider: Name, symbol: symbol, retryAfter: retryAfter);
        if (response is not null)
            ProviderRateLimitHistory.LinkHttpThrottle(response, exception);
        else
            ProviderRateLimitHistory.Current.RecordProviderThrottle(exception, GetRateLimitInfo());
        return exception;
    }

    private string RedactSensitiveQueryParameters(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        var builder = new UriBuilder(uri);
        if (string.IsNullOrEmpty(builder.Query))
        {
            return url;
        }

        var query = builder.Query.TrimStart('?');
        var parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries);

        for (var i = 0; i < parts.Length; i++)
        {
            var equalsIndex = parts[i].IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = parts[i][..equalsIndex];
            if (!IsSensitiveQueryKey(key) && !IsSensitiveQueryParameter(key))
            {
                continue;
            }

            parts[i] = $"{key}=REDACTED";
        }

        builder.Query = string.Join('&', parts);
        return builder.Uri.ToString();
    }

    /// <summary>
    /// Names an additional query parameter that carries a credential and must be redacted from
    /// request logs. The common credential names are always redacted.
    /// </summary>
    protected virtual bool IsSensitiveQueryParameter(string key) => false;

    private static bool IsSensitiveQueryKey(string key) =>
        key.Equals("apikey", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("token", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("access_token", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Execute an HTTP GET request, handle the response, and return the content string.
    /// Provides centralized error handling for all HTTP status codes.
    /// </summary>
    /// <param name="url">The URL to request.</param>
    /// <param name="symbol">Symbol for logging context.</param>
    /// <param name="dataType">Data type for logging context (e.g., "bars", "quotes").</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The response content as string, or null if not found.</returns>
    /// <exception cref="InvalidOperationException">Thrown for auth failures or server errors.</exception>
    protected async Task<string?> ExecuteGetAndReadAsync(string url, string symbol, string dataType, CancellationToken ct)
    {
        using var response = await ExecuteGetAsync(url, symbol, dataType, ct).ConfigureAwait(false);
        var result = await HandleHttpResponseAsync(response, symbol, dataType, ct).ConfigureAwait(false);

        if (result.IsNotFound)
            return null;

        if (!result.IsSuccess)
        {
            if (result.IsAuthError)
                throw new ConnectionException(
                    $"{Name} API returned authentication error for {symbol}. Verify credentials.",
                    provider: Name);

            if (result.IsRateLimited)
                throw CreateRateLimitException(
                    $"{Name} API rate limit exceeded for {symbol}",
                    symbol,
                    result.RetryAfter ?? TimeSpan.FromSeconds(60),
                    response);

            throw new DataProviderException(
                $"{Name} API error for {symbol}: {result.ErrorMessage}",
                provider: Name,
                symbol: symbol);
        }

        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Centralized HTTP response handling for all providers.
    /// Delegates to <see cref="HttpResponseHandler.TryHandleResponseAsync"/> to eliminate duplicate code.
    /// Handles common status codes: 200 (OK), 404 (Not Found), 401/403 (Auth), 429 (Rate Limit), 5xx (Server Error).
    /// </summary>
    /// <param name="response">The HTTP response to handle.</param>
    /// <param name="symbol">Symbol for logging context.</param>
    /// <param name="dataType">Data type for logging context.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A result indicating success or the type of failure.</returns>
    protected virtual async Task<HttpHandleResult> HandleHttpResponseAsync(
        HttpResponseMessage response,
        string symbol,
        string dataType,
        CancellationToken ct)
    {
        // Delegate to centralized handler with rate limit callback
        var result = await _responseHandler.TryHandleResponseAsync(
            response,
            symbol,
            dataType,
            info => ObserveThrottleResponse(response, info.RetryAfter),
            ct).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Validates an HTTP response and throws the provider exception mapped to its status.
    /// Delegates to <see cref="HandleHttpResponseAsync"/> so status handling stays centralized
    /// (this used to be a full synchronous duplicate of that logic).
    /// A 404 returns normally so providers can surface empty results.
    /// </summary>
    protected async Task HandleHttpResponseOrThrowAsync(
        HttpResponseMessage response,
        string symbol,
        string dataType,
        CancellationToken ct)
    {
        var result = await HandleHttpResponseAsync(response, symbol, dataType, ct).ConfigureAwait(false);
        if (result.IsSuccess || result.IsNotFound)
            return; // Allow empty results for not found

        if (result.IsAuthError)
            throw new ConnectionException(
                $"{Name} API returned authentication error for {symbol}. Verify credentials.",
                provider: Name);

        if (result.IsRateLimited)
            throw CreateRateLimitException(
                $"{Name} API rate limit exceeded for {symbol}",
                symbol,
                result.RetryAfter ?? TimeSpan.FromSeconds(60),
                response);

        throw new DataProviderException(
            $"{Name} API error for {symbol}: {result.ErrorMessage}",
            provider: Name,
            symbol: symbol);
    }

    /// <summary>
    /// Deserialize JSON response with error handling.
    /// </summary>
    protected T? DeserializeResponse<T>(string? json, string symbol) where T : class
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json, ReflectionJsonOptions);
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "Failed to parse {Provider} response for {Symbol}", Name, symbol);
            throw new DataProviderException(
                $"Failed to parse {Name} data for {symbol}",
                provider: Name,
                symbol: symbol);
        }
    }



    /// <summary>
    /// Validate that the provider has not been disposed.
    /// </summary>
    protected void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
    }

    /// <summary>
    /// Validate that a symbol is provided.
    /// </summary>
    protected static void ValidateSymbol(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            throw new ArgumentException("Symbol is required", nameof(symbol));
    }

    /// <summary>
    /// Validate that at least one symbol is provided.
    /// </summary>
    protected static void ValidateSymbols(IEnumerable<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols, nameof(symbols));
        if (!symbols.Any())
            throw new ArgumentException("At least one symbol is required", nameof(symbols));
    }



    /// <summary>
    /// Validate OHLC data is valid (all prices > 0).
    /// </summary>
    protected static bool IsValidOhlc(decimal open, decimal high, decimal low, decimal close)
    {
        return open > 0 && high > 0 && low > 0 && close > 0;
    }

    /// <summary>
    /// Validate OHLC data with logging.
    /// </summary>
    protected bool ValidateOhlc(decimal open, decimal high, decimal low, decimal close, string symbol, DateOnly date)
    {
        if (IsValidOhlc(open, high, low, close))
            return true;

        Log.Debug("Skipping invalid OHLC for {Symbol} on {Date}: O={Open} H={High} L={Low} C={Close}",
            symbol, date, open, high, low, close);
        return false;
    }



    /// <summary>
    /// Fetch daily OHLCV bars for a symbol within the specified date range.
    /// Must be implemented by derived classes.
    /// </summary>
    public abstract Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default);

    /// <inheritdoc />
    public virtual Task<AccountingClosePrice?> GetRawAccountingCloseAsync(
        string symbol, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<AccountingClosePrice?>(null);
    }



    /// <summary>
    /// Check if the provider is currently available and healthy.
    /// Default implementation validates credentials.
    /// </summary>
    public virtual Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        return Task.FromResult(true);
    }

    /// <summary>
    /// Get extended bar data with adjustment information when supported.
    /// Default implementation converts standard bars to adjusted bars.
    /// </summary>
    public virtual async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        var bars = await GetDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        return bars.Select(b => new AdjustedHistoricalBar(
            b.Symbol, b.SessionDate, b.Open, b.High, b.Low, b.Close, b.Volume, b.Source, b.SequenceNumber,
            PriceBasis: b.PriceBasis
        )).ToList();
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
            // Concurrent admission may still be linking this token. No wait handle is
            // allocated, so let the source be collected after those operations complete.
            RateLimiter.Dispose();
            Http.Dispose();
        }
    }

}
