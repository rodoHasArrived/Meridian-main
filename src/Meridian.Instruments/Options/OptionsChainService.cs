using Meridian.Core.Config;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.ProviderSdk;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Meridian.Instruments.Options;

/// <summary>
/// Instruments service that orchestrates option chain discovery, filtering,
/// and periodic snapshot collection based on <see cref="DerivativesConfig"/>.
/// </summary>
[ImplementsAdr("ADR-001", "Options chain service implementing provider abstraction")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken for graceful cancellation")]
public sealed class OptionsChainService
{
    private readonly OptionDataCollector _collector;
    private readonly IReadOnlyList<IOptionsChainProvider> _providers;
    private readonly ILogger<OptionsChainService> _logger;
    private readonly IProviderConnectionHealthSource _healthSource;
    private static readonly Meter OptionsMeter = new("Meridian.OptionsChainService", "1.0");
    private static readonly Counter<long> FallbackCounter = OptionsMeter.CreateCounter<long>("options_provider_fallback_total");
    private static readonly Counter<long> FailoverCounter = OptionsMeter.CreateCounter<long>("options_provider_failover_total");
    private static readonly Histogram<double> ProviderLatencyMs = OptionsMeter.CreateHistogram<double>("options_provider_latency_ms");

    private enum ReadOperation
    {
        Expirations,
        Strikes,
        ChainSnapshot,
        Quote,
        ConfiguredExpirations,
        ConfiguredChainSnapshot
    }

    public OptionsChainService(
        OptionDataCollector collector,
        ILogger<OptionsChainService> logger,
        IOptionsChainProvider? provider = null)
        : this(
            collector,
            logger,
            new AlwaysHealthyProviderConnectionHealthSource(),
            provider is null ? Array.Empty<IOptionsChainProvider>() : new[] { provider })
    {
    }

    public OptionsChainService(
        OptionDataCollector collector,
        ILogger<OptionsChainService> logger,
        IEnumerable<IOptionsChainProvider>? providers)
        : this(collector, logger, new AlwaysHealthyProviderConnectionHealthSource(), providers)
    {
    }

    public OptionsChainService(
        OptionDataCollector collector,
        ILogger<OptionsChainService> logger,
        IProviderConnectionHealthSource healthSource,
        IEnumerable<IOptionsChainProvider>? providers)
    {
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _healthSource = healthSource ?? throw new ArgumentNullException(nameof(healthSource));
        _providers = NormalizeProviders(providers);
    }

    /// <summary>
    /// Maximum allowed strike range for options chain queries.
    /// </summary>
    public const int MaxStrikeRange = 100;

    /// <summary>
    /// Returns whether an options chain provider is available.
    /// </summary>
    public bool IsProviderAvailable => _providers.Count > 0;

    /// <summary>
    /// Returns a UI-friendly status summary for the active options provider.
    /// </summary>
    public OptionsProviderStatus GetProviderStatus()
    {
        var provider = GetPrimaryProvider();
        if (provider is null)
        {
            return new OptionsProviderStatus(
                ProviderId: null,
                ProviderDisplayName: null,
                Mode: "Unavailable",
                IsFallback: false,
                Message: "No options provider configured.");
        }

        var providerId = NormalizeProviderId(provider.ProviderId);
        var isFallback = string.Equals(providerId, "synthetic", StringComparison.Ordinal);
        var mode = isFallback ? "Fallback" : "Configured";
        var message = isFallback
            ? $"{provider.ProviderDisplayName} fallback is active."
            : $"{provider.ProviderDisplayName} is configured.";

        return new OptionsProviderStatus(
            ProviderId: providerId,
            ProviderDisplayName: provider.ProviderDisplayName,
            Mode: mode,
            IsFallback: isFallback,
            Message: message);
    }

    /// <summary>Starts a run-local receipt for a covered call chain acquisition.</summary>
    public OptionsChainProvenance BeginProvenance(string? tenantId, int strikeRange) => new(_providers, tenantId, strikeRange);

    public Task<IReadOnlyList<DateOnly>> GetExpirationsAsync(string underlyingSymbol, CancellationToken ct = default)
        => GetExpirationsAsync(underlyingSymbol, null, ct);

    public async Task<IReadOnlyList<DateOnly>> GetExpirationsAsync(
        string underlyingSymbol,
        OptionsChainProvenance? provenance, CancellationToken ct)
        => (await DiscoverExpirationsAsync(underlyingSymbol, provenance, ct).ConfigureAwait(false)).Expirations;

    /// <summary>
    /// Preserves whether provider failover supplied expiration coverage before a caller applies
    /// its date filters. Empty provider payloads do not establish coverage: existing adapters also
    /// return empty payloads for unavailable credentials and remote failures.
    /// </summary>
    public Task<OptionsExpirationDiscoveryResult> DiscoverExpirationsAsync(
        string underlyingSymbol,
        CancellationToken ct = default) => DiscoverExpirationsAsync(underlyingSymbol, null, ct);

    private async Task<OptionsExpirationDiscoveryResult> DiscoverExpirationsAsync(
        string underlyingSymbol, OptionsChainProvenance? provenance, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);

        var expirations = await QueryProvidersAsync(
            provider => provider.GetExpirationsAsync(underlyingSymbol, ct),
            static result => result.Count > 0,
            ReadOperation.Expirations,
            ct, provenance).ConfigureAwait(false);

        if (expirations is null)
        {
            _logger.LogWarning("No options chain provider supplied expiration coverage.");
            return new OptionsExpirationDiscoveryResult(false, Array.Empty<DateOnly>());
        }

        return new OptionsExpirationDiscoveryResult(true, expirations);
    }

    /// <summary>
    /// Gets available strikes for an underlying symbol and expiration.
    /// </summary>
    public async Task<IReadOnlyList<decimal>> GetStrikesAsync(
        string underlyingSymbol,
        DateOnly expiration,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);

        var strikes = await QueryProvidersAsync(
            provider => provider.GetStrikesAsync(underlyingSymbol, expiration, ct),
            static result => result.Count > 0,
            ReadOperation.Strikes,
            ct).ConfigureAwait(false);

        if (strikes is null)
        {
            _logger.LogWarning("No options chain provider supplied strikes.");
            return Array.Empty<decimal>();
        }

        return strikes;
    }

    /// <summary>
    /// Fetches a chain snapshot from the provider, routes it through the collector,
    /// and returns the snapshot.
    /// </summary>
    public Task<OptionChainSnapshot?> FetchChainSnapshotAsync(
        string underlyingSymbol,
        DateOnly expiration,
        int? strikeRange = null,
        CancellationToken ct = default) => FetchChainSnapshotAsync(underlyingSymbol, expiration, strikeRange, null, ct);

    public async Task<OptionChainSnapshot?> FetchChainSnapshotAsync(string underlyingSymbol, DateOnly expiration,
        int? strikeRange, OptionsChainProvenance? provenance, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);

        var chain = await QueryProvidersAsync(
            provider => provider.GetChainSnapshotAsync(underlyingSymbol, expiration, strikeRange, ct),
            static result => result is not null,
            ReadOperation.ChainSnapshot,
            ct, provenance).ConfigureAwait(false);

        if (chain is null)
        {
            _logger.LogWarning("No options chain provider returned a chain.");
            return null;
        }

        _collector.OnChainSnapshot(chain);
        _logger.LogInformation(
            "Fetched chain snapshot with {Contracts} contracts",
            chain.TotalContracts);

        return chain;
    }

    /// <summary>
    /// Fetches a quote for a specific option contract from the provider.
    /// </summary>
    public async Task<OptionQuote?> FetchOptionQuoteAsync(
        OptionContractSpec contract,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contract);

        var quote = await QueryProvidersAsync(
            provider => provider.GetOptionQuoteAsync(contract, ct),
            static result => result is not null,
            ReadOperation.Quote,
            ct).ConfigureAwait(false);

        if (quote is null)
        {
            _logger.LogWarning("No options chain provider returned a quote.");
            return null;
        }

        _collector.OnOptionQuote(quote);

        return quote;
    }

    /// <summary>
    /// Fetches chain snapshots for all underlyings configured in the derivatives config,
    /// filtering expirations according to the configuration settings.
    /// </summary>
    public async Task<IReadOnlyList<OptionChainSnapshot>> FetchConfiguredChainsAsync(
        DerivativesConfig config,
        CancellationToken ct = default)
    {
        if (config is null)
            throw new ArgumentNullException(nameof(config));

        if (!config.Enabled || _providers.Count == 0)
        {
            return Array.Empty<OptionChainSnapshot>();
        }

        var underlyings = config.Underlyings ?? Array.Empty<string>();
        var results = new List<OptionChainSnapshot>();

        foreach (var underlying in underlyings)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var expirations = await QueryProvidersAsync(
                    provider => provider.GetExpirationsAsync(underlying, ct),
                    static result => result.Count > 0,
                    ReadOperation.ConfiguredExpirations,
                    ct).ConfigureAwait(false) ?? Array.Empty<DateOnly>();

                var filtered = FilterExpirations(expirations, config);

                foreach (var expiry in filtered)
                {
                    ct.ThrowIfCancellationRequested();

                    var chain = await QueryProvidersAsync(
                        provider => provider.GetChainSnapshotAsync(underlying, expiry, config.StrikeRange, ct),
                        static result => result is not null,
                        ReadOperation.ConfiguredChainSnapshot,
                        ct).ConfigureAwait(false);

                    if (chain is not null)
                    {
                        _collector.OnChainSnapshot(chain);
                        results.Add(chain);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    "Failed to fetch configured option chains: {ErrorType}",
                    ex.GetType().Name);
            }
        }

        _logger.LogInformation(
            "Fetched {ChainCount} chain snapshots for {UnderlyingCount} underlyings",
            results.Count, underlyings.Length);

        return results;
    }

    /// <summary>
    /// Returns the latest cached chain snapshot for an underlying and expiration.
    /// </summary>
    public OptionChainSnapshot? GetCachedChain(string underlyingSymbol, DateOnly expiration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);
        return _collector.GetLatestChain(underlyingSymbol, expiration);
    }

    /// <summary>
    /// Returns all cached chain snapshots for an underlying symbol.
    /// </summary>
    public IReadOnlyList<OptionChainSnapshot> GetCachedChainsForUnderlying(string underlyingSymbol)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);
        return _collector.GetChainsForUnderlying(underlyingSymbol);
    }

    /// <summary>
    /// Returns all option quotes for an underlying symbol.
    /// </summary>
    public IReadOnlyList<OptionQuote> GetQuotesForUnderlying(string underlyingSymbol)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);
        return _collector.GetQuotesForUnderlying(underlyingSymbol);
    }

    /// <summary>
    /// Returns a summary of collected option data.
    /// </summary>
    public OptionDataSummary GetSummary()
        => _collector.GetSummary();

    /// <summary>
    /// Returns all underlyings that have active option data.
    /// </summary>
    public IReadOnlyList<string> GetTrackedUnderlyings()
        => _collector.GetTrackedUnderlyings();

    private IOptionsChainProvider? GetPrimaryProvider()
        => _providers.Count == 0 ? null : _providers[0];

    private async Task<T?> QueryProvidersAsync<T>(
        Func<IOptionsChainProvider, Task<T>> query,
        Func<T, bool> hasResult,
        ReadOperation operation,
        CancellationToken ct,
        OptionsChainProvenance? provenance = null)
    {
        var failureCount = 0;

        for (var index = 0; index < _providers.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (provenance?.CanQuery(index) == false)
                continue;
            var provider = _providers[index];
            var providerId = NormalizeProviderId(provider.ProviderId);
            // Preserve canonical provider labels while bounding and neutralizing their
            // control characters. Caller symbols and exception payloads stay out of telemetry.
            var telemetryProviderId = providerId[..Math.Min(providerId.Length, 256)]
                .Replace('\r', '_').Replace('\n', '_');
            var health = await _healthSource.GetHealthAsync(providerId, providerId, ct).ConfigureAwait(false);
            if (!health.IsHealthy)
            {
                provenance?.Record(index, requested: false, hasData: null);
                failureCount++;
                _logger.LogWarning("Skipping unhealthy options provider {ProviderId} for {Operation}.", telemetryProviderId, operation);
                continue;
            }

            try
            {
                var sw = Stopwatch.StartNew();
                var result = await query(provider).ConfigureAwait(false);
                sw.Stop();
                ProviderLatencyMs.Record(sw.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>("provider", telemetryProviderId),
                    new KeyValuePair<string, object?>("operation", operation.ToString()));
                var hasData = hasResult(result);
                var observation = result switch
                {
                    OptionChainSnapshot chain => chain.Observation?.Provenance,
                    OptionQuote quote => quote.Observation?.Provenance,
                    _ => null
                };
                provenance?.Record(index, requested: true, hasData, observation);
                if (hasData)
                {
                    if (failureCount > 0)
                    {
                        _logger.LogInformation(
                            "Options provider failover success for {Operation}. Winner={ProviderId}; prior_failures={FailureCount}",
                            operation,
                            telemetryProviderId,
                            failureCount);
                        FailoverCounter.Add(1, new KeyValuePair<string, object?>("provider", telemetryProviderId));
                    }
                    return result;
                }

                failureCount++;
                _logger.LogDebug(
                    "Options provider {ProviderId} returned no data for {Operation}; trying fallback provider.",
                    telemetryProviderId,
                    operation);
                FallbackCounter.Add(1,
                    new KeyValuePair<string, object?>("provider", telemetryProviderId),
                    new KeyValuePair<string, object?>("reason", "empty"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                provenance?.Record(index, requested: true, hasData: null);
                var retriable = ex is TimeoutException || ex is HttpRequestException || ex is TaskCanceledException;
                failureCount++;
                _logger.LogWarning(
                    "Options provider {ProviderId} failed while fetching {Operation}; error_type={ErrorType}; retriable={Retriable}; trying fallback provider.",
                    telemetryProviderId,
                    operation,
                    ex.GetType().Name,
                    retriable);
                FallbackCounter.Add(1,
                    new KeyValuePair<string, object?>("provider", telemetryProviderId),
                    new KeyValuePair<string, object?>("reason", retriable ? "retriable-error" : "error"));
            }
        }

        if (failureCount > 0)
        {
            _logger.LogError("All options providers failed for {Operation}. Failed attempts: {FailureCount}.", operation, failureCount);
        }
        return default;
    }

    private static IReadOnlyList<IOptionsChainProvider> NormalizeProviders(IEnumerable<IOptionsChainProvider>? providers)
    {
        if (providers is null)
            return Array.Empty<IOptionsChainProvider>();

        return providers
            .OrderBy(static provider => provider.ProviderPriority)
            .GroupBy(static provider => NormalizeProviderId(provider.ProviderId), StringComparer.Ordinal)
            .Select(static group => group.First())
            .ToArray();
    }

    private static string NormalizeProviderId(string providerId)
        => string.IsNullOrWhiteSpace(providerId) ? string.Empty : providerId.Trim().ToLowerInvariant();

    private static IReadOnlyList<DateOnly> FilterExpirations(
        IReadOnlyList<DateOnly> expirations,
        DerivativesConfig config)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var maxDate = today.AddDays(config.MaxDaysToExpiration);

        var filtered = expirations
            .Where(e => e > today && e <= maxDate)
            .OrderBy(e => e)
            .ToList();

        if (config.ExpirationFilter is { Length: > 0 })
        {
            filtered = filtered.Where(e => MatchesExpirationFilter(e, config.ExpirationFilter)).ToList();
        }

        return filtered;
    }

    private static bool MatchesExpirationFilter(DateOnly expiration, string[] filters)
    {
        foreach (var filter in filters)
        {
            switch (filter.ToUpperInvariant())
            {
                case "WEEKLY":
                    // Weeklies expire on any Friday that is not the third Friday
                    if (expiration.DayOfWeek == DayOfWeek.Friday && !IsThirdFriday(expiration))
                        return true;
                    break;

                case "MONTHLY":
                    // Monthly options expire on the third Friday of the month
                    if (IsThirdFriday(expiration))
                        return true;
                    break;

                case "QUARTERLY":
                    // Quarterly options expire in March, June, September, December
                    if (IsThirdFriday(expiration) && expiration.Month % 3 == 0)
                        return true;
                    break;

                case "LEAPS":
                    // LEAPS are options with more than 1 year to expiration
                    var today = DateOnly.FromDateTime(DateTime.UtcNow);
                    if ((expiration.DayNumber - today.DayNumber) > 365)
                        return true;
                    break;
            }
        }

        return false;
    }

    private static bool IsThirdFriday(DateOnly date)
    {
        if (date.DayOfWeek != DayOfWeek.Friday)
            return false;
        // Third Friday is day 15-21
        return date.Day >= 15 && date.Day <= 21;
    }
}

/// <summary>
/// Provider discovery outcome, distinct from an empty list after a consumer's DTE filtering.
/// The compatibility list-only read continues to return an empty list when coverage is unavailable.
/// </summary>
public sealed record OptionsExpirationDiscoveryResult(
    bool IsAvailable,
    IReadOnlyList<DateOnly> Expirations);

internal sealed class AlwaysHealthyProviderConnectionHealthSource : IProviderConnectionHealthSource
{
    public ValueTask<ProviderConnectionHealthSnapshot> GetHealthAsync(string connectionId, string providerFamilyId, CancellationToken ct = default)
        => ValueTask.FromResult(new ProviderConnectionHealthSnapshot(connectionId, providerFamilyId, IsHealthy: true, Status: "unknown", Score: null));
}

/// <summary>
/// Summary of the currently active options provider for UI status surfaces.
/// </summary>
public sealed record OptionsProviderStatus(
    string? ProviderId,
    string? ProviderDisplayName,
    string Mode,
    bool IsFallback,
    string Message);
