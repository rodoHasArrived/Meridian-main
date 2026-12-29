using System.Net;
using Meridian.Core.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.Extensions.Http;

namespace Meridian.Infrastructure.Http;

/// <summary>
/// Shared resilience policies for HTTP clients to eliminate duplicate policy definitions.
/// Provides consistent retry and circuit breaker policies across all projects.
/// </summary>
public static class SharedResiliencePolicies
{
    /// <summary>
    /// Marks a request whose caller owns retries and per-attempt quota accounting.
    /// Named-client circuit breakers still apply, but their retry handler must not multiply attempts.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> ProviderOwnsRetries = new("Meridian.ProviderOwnsRetries");

    /// <summary>
    /// Opts one request into the shared retry even though its HTTP method can change server state.
    /// Set it only where sending the request twice has the same effect as sending it once (a
    /// read-only query that uses POST, a client-credentials token call), and state the reason at
    /// the call site. Never set it on an order or payment submission: a lost response there does
    /// not prove the first attempt was refused.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> RetryIsRepeatSafe = new("Meridian.RetryIsRepeatSafe");

    private static readonly IAsyncPolicy<HttpResponseMessage> NoRetry = Policy.NoOpAsync<HttpResponseMessage>();

    private static IAsyncPolicy<HttpResponseMessage> SelectRetryPolicy(
        HttpRequestMessage request, IAsyncPolicy<HttpResponseMessage> retryPolicy) =>
        IsSet(request, ProviderOwnsRetries) || !(IsReadOnly(request.Method) || IsSet(request, RetryIsRepeatSafe))
            ? NoRetry
            : retryPolicy;

    // PUT and DELETE are idempotent by definition but still change state, and a repeat can report a
    // different result (a DELETE that succeeded answers 404 the second time), so they are not retried.
    private static bool IsReadOnly(HttpMethod method) =>
        method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options || method == HttpMethod.Trace;

    private static bool IsSet(HttpRequestMessage request, HttpRequestOptionsKey<bool> key) =>
        request.Options.TryGetValue(key, out var value) && value;

    /// <summary>
    /// Default timeout for HTTP requests.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Short timeout for quick operations like health checks.
    /// </summary>
    public static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Long timeout for batch operations like backfill.
    /// </summary>
    public static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a circuit breaker stays open when no other duration is given. Tracked clients
    /// always use this value, so status reporting can state when a pause ends.
    /// </summary>
    public static readonly TimeSpan DefaultBreakDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Adds standard resilience policies (retry with exponential backoff, circuit breaker)
    /// to an HttpClient builder. Only read-only methods are retried, unless a request sets
    /// <see cref="RetryIsRepeatSafe"/>; the circuit breaker observes every request.
    /// </summary>
    public static IHttpClientBuilder AddSharedResiliencePolicy(this IHttpClientBuilder builder)
    {
        var retryPolicy = GetRetryPolicy();
        return builder
            .AddPolicyHandler(request => SelectRetryPolicy(request, retryPolicy))
            .AddPolicyHandler(GetCircuitBreakerPolicy());
    }

    /// <summary>
    /// Adds custom resilience policies with configurable parameters.
    /// </summary>
    public static IHttpClientBuilder AddCustomResiliencePolicy(
        this IHttpClientBuilder builder,
        int retryCount = 3,
        int circuitBreakerThreshold = 5,
        TimeSpan? circuitBreakerDuration = null)
    {
        var retryPolicy = GetRetryPolicy(retryCount);
        return builder
            .AddPolicyHandler(request => SelectRetryPolicy(request, retryPolicy))
            .AddPolicyHandler(GetCircuitBreakerPolicy(circuitBreakerThreshold, circuitBreakerDuration ?? TimeSpan.FromSeconds(30)));
    }

    /// <summary>
    /// Creates a retry policy with exponential backoff for transient HTTP errors.
    /// Handles 429 Too Many Requests, 5xx server errors, and network failures.
    /// The policy itself does not look at the HTTP method: attach it through the builder
    /// extensions here, which exclude requests that can change state.
    /// </summary>
    /// <param name="retryCount">Number of retry attempts (default: 3).</param>
    public static IAsyncPolicy<HttpResponseMessage> GetRetryPolicy(int retryCount = 3)
    {
        return HttpPolicyExtensions
            .HandleTransientHttpError()
            .OrResult(msg => msg.StatusCode == HttpStatusCode.TooManyRequests)
            .WaitAndRetryAsync(
                retryCount: retryCount,
                sleepDurationProvider: retryAttempt => Backoff.ExponentialDelay(retryAttempt, TimeSpan.FromSeconds(2)),
                onRetry: (outcome, timespan, retryAttempt, _) =>
                {
                });
    }

    /// <summary>
    /// Creates a circuit breaker policy to prevent cascading failures.
    /// Opens the circuit after consecutive failures and prevents requests for a duration.
    /// </summary>
    /// <param name="failureThreshold">Number of failures before opening circuit (default: 5).</param>
    /// <param name="breakDuration">How long circuit stays open (default: 30s).</param>
    /// <param name="breakerName">Optional name used when reporting state transitions via <paramref name="onStateChanged"/>.</param>
    /// <param name="onStateChanged">
    /// Optional callback invoked on every state transition.
    /// Parameters: (breakerName, newState "Open"|"Closed"|"HalfOpen", lastError or null).
    /// </param>
    public static IAsyncPolicy<HttpResponseMessage> GetCircuitBreakerPolicy(
        int failureThreshold = 5,
        TimeSpan? breakDuration = null,
        string? breakerName = null,
        Action<string, string, string?>? onStateChanged = null)
    {
        var duration = breakDuration ?? DefaultBreakDuration;
        var name = breakerName ?? "HttpCircuitBreaker";

        return HttpPolicyExtensions
            .HandleTransientHttpError()
            .CircuitBreakerAsync(
                handledEventsAllowedBeforeBreaking: failureThreshold,
                durationOfBreak: duration,
                onBreak: (outcome, _) =>
                    onStateChanged?.Invoke(name, "Open",
                        outcome.Exception?.Message ?? outcome.Result?.StatusCode.ToString()),
                onReset: () => onStateChanged?.Invoke(name, "Closed", null),
                onHalfOpen: () => onStateChanged?.Invoke(name, "HalfOpen", null));
    }

    /// <summary>
    /// Adds standard resilience policies (retry with exponential backoff, circuit breaker)
    /// to an HttpClient builder, reporting circuit breaker state changes via <paramref name="onStateChanged"/>.
    /// </summary>
    /// <param name="builder">The HttpClient builder to configure.</param>
    /// <param name="clientName">Name used to identify this circuit breaker in state-change reports.</param>
    /// <param name="onStateChanged">
    /// Callback invoked on every circuit breaker state transition.
    /// Parameters: (breakerName, newState "Open"|"Closed"|"HalfOpen", lastError or null).
    /// </param>
    public static IHttpClientBuilder AddSharedResiliencePolicyTracked(
        this IHttpClientBuilder builder,
        string clientName,
        Action<string, string, string?> onStateChanged)
        => builder.AddSharedResiliencePolicyTracked(clientName, _ => onStateChanged);

    /// <summary>
    /// Adds tracked resilience policies whose callback and circuit state belong to the
    /// service provider that creates the client. The policy is reused across requests
    /// and handler rotation, but never shared by independent service providers.
    /// </summary>
    public static IHttpClientBuilder AddSharedResiliencePolicyTracked(
        this IHttpClientBuilder builder,
        string clientName,
        Func<IServiceProvider, Action<string, string, string?>> onStateChangedFactory)
    {
        ArgumentNullException.ThrowIfNull(onStateChangedFactory);

        builder.Services.AddKeyedSingleton<IAsyncPolicy<HttpResponseMessage>>(clientName,
            (serviceProvider, _) => GetCircuitBreakerPolicy(
                breakerName: clientName,
                onStateChanged: onStateChangedFactory(serviceProvider)));

        var retryPolicy = GetRetryPolicy();
        return builder
            .AddPolicyHandler(request => SelectRetryPolicy(request, retryPolicy))
            .AddPolicyHandler((serviceProvider, _) =>
                serviceProvider.GetRequiredKeyedService<IAsyncPolicy<HttpResponseMessage>>(clientName));
    }

    /// <summary>
    /// Creates a policy for rate-limited APIs that respects Retry-After headers.
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> GetRateLimitPolicy()
    {
        return Policy<HttpResponseMessage>
            .HandleResult(r => r.StatusCode == HttpStatusCode.TooManyRequests)
            .WaitAndRetryAsync(
                retryCount: 3,
                sleepDurationProvider: (_, result, _) =>
                {
                    var retryAfter = result.Result?.Headers.RetryAfter;
                    if (retryAfter?.Delta.HasValue == true)
                        return retryAfter.Delta.Value;
                    if (retryAfter?.Date.HasValue == true)
                        return retryAfter.Date.Value - DateTimeOffset.UtcNow;
                    return TimeSpan.FromSeconds(60);
                },
                onRetryAsync: (_, _, _, _) => Task.CompletedTask);
    }
}
