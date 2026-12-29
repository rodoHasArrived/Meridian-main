using System.Diagnostics;
using System.Text.Json;
using Meridian.Core.Exceptions;
using Meridian.Core.Logging;
using Meridian.Application.ProviderRouting;
using Meridian.DataIntegration.Credentials;
using Meridian.Core.Subscriptions.Models;
using Meridian.Contracts.Domain;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Finnhub;
using Meridian.Infrastructure.Adapters.OpenFigi;
using Meridian.Infrastructure.Adapters.Polygon;
using Serilog;

namespace Meridian.Application.Subscriptions.Services;

/// <summary>
/// Service for searching and autocompleting symbols across multiple providers.
/// Aggregates results from Finnhub, Polygon, Alpaca, and OpenFIGI.
/// </summary>
public sealed class SymbolSearchService : IDisposable
{
    private readonly List<ISymbolSearchProvider> _providers = new();
    private readonly OpenFigiClient? _figiClient;
    private readonly MetadataEnrichmentService _metadataService;
    private readonly BoundedSearchCache<SymbolSearchResponse> _searchCache;
    private readonly BoundedSearchCache<SymbolDetails> _detailsCache;
    private readonly ILogger _log;
    private bool _disposed;

    /// <summary>
    /// Creates a new symbol search service with default provider configuration.
    /// </summary>
    public SymbolSearchService(
        MetadataEnrichmentService? metadataService = null,
        TimeSpan? searchCacheDuration = null,
        TimeSpan? detailsCacheDuration = null,
        ILogger? log = null,
        ProviderCredentialOwnershipPolicy? ownershipPolicy = null)
    {
        if ((ownershipPolicy ?? ProviderCredentialOwnershipPolicy.ForCurrentEnvironment()).RequireExplicitOwnership)
            throw new ProviderCredentialOwnershipRequiredException();
        _log = log ?? LoggingSetup.ForContext<SymbolSearchService>();
        _metadataService = metadataService ?? new MetadataEnrichmentService();
        _searchCache = new(searchCacheDuration ?? TimeSpan.FromMinutes(5));
        _detailsCache = new(detailsCacheDuration ?? TimeSpan.FromMinutes(30));

        // Initialize default providers
        InitializeDefaultProviders();
    }

    /// <summary>
    /// Creates a symbol search service with custom providers.
    /// </summary>
    public SymbolSearchService(
        IEnumerable<ISymbolSearchProvider> providers,
        OpenFigiClient? figiClient,
        MetadataEnrichmentService metadataService,
        TimeSpan? searchCacheDuration = null,
        TimeSpan? detailsCacheDuration = null,
        ILogger? log = null)
    {
        _log = log ?? LoggingSetup.ForContext<SymbolSearchService>();
        _providers.AddRange(providers.OrderBy(p => p.Priority));
        _figiClient = figiClient;
        _metadataService = metadataService;
        _searchCache = new(searchCacheDuration ?? TimeSpan.FromMinutes(5));
        _detailsCache = new(detailsCacheDuration ?? TimeSpan.FromMinutes(30));
    }

    private void InitializeDefaultProviders()
    {
        try
        {
            // Initialize providers in priority order
            _providers.Add(new AlpacaSymbolSearchProvider());
            _providers.Add(new FinnhubSymbolSearchProvider());
            _providers.Add(new PolygonSymbolSearchProvider());
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to initialize one or more symbol search providers");
        }
    }

    /// <summary>
    /// Get available providers and their status.
    /// </summary>
    public async Task<IReadOnlyList<ProviderStatus>> GetProvidersAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var tasks = _providers.Select(async p =>
        {
            bool available;
            try
            {
                available = await p.IsAvailableAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                available = false;
            }

            return new ProviderStatus(p.Name, p.DisplayName, p.Priority, available);
        });

        var statuses = await Task.WhenAll(tasks).ConfigureAwait(false);

        // Add OpenFIGI status
        var figiAvailable = false;
        if (_figiClient is not null)
        {
            try
            {
                figiAvailable = await _figiClient.IsAvailableAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                figiAvailable = false;
            }
        }

        var result = statuses.ToList();
        result.Add(new ProviderStatus("openfigi", "OpenFIGI", 100, figiAvailable));

        ct.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>
    /// Search for symbols with autocomplete support.
    /// </summary>
    /// <param name="request">Search request parameters.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Aggregated search results from all available providers.</returns>
    public Task<SymbolSearchResponse> SearchAsync(SymbolSearchRequest request, CancellationToken ct = default)
        => SearchCoreAsync(request, failOnProviderError: false, ct);

    /// <summary>
    /// Explicit provider lookup that distinguishes provider failure from a successful empty search.
    /// Intended for candidate-review workflows where a swallowed failure would misstate availability.
    /// </summary>
    public Task<SymbolSearchResponse> SearchAuthoritativeAsync(SymbolSearchRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Provider);
        return SearchCoreAsync(request, failOnProviderError: true, ct);
    }

    private async Task<SymbolSearchResponse> SearchCoreAsync(SymbolSearchRequest request, bool failOnProviderError, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return new SymbolSearchResponse(
                Results: Array.Empty<SymbolSearchResult>(),
                TotalCount: 0,
                Sources: Array.Empty<string>(),
                ElapsedMs: 0,
                Query: request.Query ?? ""
            );
        }

        if (request.Limit <= 0)
        {
            return new SymbolSearchResponse(
                Results: Array.Empty<SymbolSearchResult>(),
                TotalCount: 0,
                Sources: Array.Empty<string>(),
                ElapsedMs: 0,
                Query: request.Query
            );
        }

        // Check cache
        var cacheKey = BuildCacheKey(request);
        if (!failOnProviderError && _searchCache.TryGetValue(cacheKey, out var cached))
        {
            _log.Debug("Returning cached search results for {Query}", request.Query);
            return cached;
        }

        var sw = Stopwatch.StartNew();
        var allResults = new List<SymbolSearchResult>();
        var sources = new List<string>();

        // Get providers to query
        var providers = (string.IsNullOrEmpty(request.Provider)
            ? _providers.Where(p => true)
            : _providers.Where(p => p.Name.Equals(request.Provider, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.Priority)
            .ToList();
        if (failOnProviderError && providers.Count == 0)
            throw new ProviderSearchException(ProviderSearchFailure.Unavailable, "The requested search provider is not configured.");
        var providerPriorities = providers
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Min(p => p.Priority), StringComparer.OrdinalIgnoreCase);

        // Query all providers in parallel
        var tasks = providers.Select(async p =>
        {
            try
            {
                if (failOnProviderError && p is not BaseSymbolSearchProvider)
                    throw new ProviderSearchException(ProviderSearchFailure.Unavailable,
                        "The requested provider does not support authoritative response decoding.");

                // The authoritative request itself checks credentials and establishes availability.
                // A best-effort AAPL probe cannot prove an explicit lookup completed (or that an
                // otherwise valid, empty provider population is unavailable).
                var available = p is BaseSymbolSearchProvider
                    || await p.IsAvailableAsync(ct).ConfigureAwait(false);
                if (!available)
                {
                    if (failOnProviderError)
                        throw new ProviderSearchException(ProviderSearchFailure.Unavailable, "The requested provider is unavailable.");
                    return (Provider: p.Name, Results: (IReadOnlyList<SymbolSearchResult>)Array.Empty<SymbolSearchResult>(), Completed: false);
                }

                IReadOnlyList<SymbolSearchResult> results;
                var completed = true;

                if (failOnProviderError && p is BaseSymbolSearchProvider authoritative)
                {
                    results = await authoritative.SearchAuthoritativeAsync(request.Query, request.Limit * 2,
                        request.AssetType, request.Exchange, ct).ConfigureAwait(false);
                }
                else if (p is BaseSymbolSearchProvider builtIn)
                {
                    (results, completed) = await builtIn.SearchForAutocompleteAsync(request.Query, request.Limit * 2,
                        request.AssetType, request.Exchange, ct).ConfigureAwait(false);
                }
                else if (p is IFilterableSymbolSearchProvider filterable &&
                    (!string.IsNullOrEmpty(request.AssetType) || !string.IsNullOrEmpty(request.Exchange)))
                {
                    results = await filterable.SearchAsync(
                        request.Query,
                        request.Limit * 2, // Get more results for deduplication
                        request.AssetType,
                        request.Exchange,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    results = await p.SearchAsync(request.Query, request.Limit * 2, ct).ConfigureAwait(false);
                }

                return (Provider: p.Name, Results: results, Completed: completed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.Warning(ex, "Symbol search failed for provider {Provider}", p.Name);
                if (failOnProviderError)
                {
                    if (ex is ProviderSearchException)
                        throw;
                    throw new ProviderSearchException(ex switch
                    {
                        JsonException => ProviderSearchFailure.MalformedPayload,
                        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
                            => ProviderSearchFailure.CredentialsUnavailable,
                        HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } => ProviderSearchFailure.IncompleteResponse,
                        HttpRequestException { InnerException: HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } }
                            => ProviderSearchFailure.IncompleteResponse,
                        HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } => ProviderSearchFailure.IncompleteResponse,
                        HttpRequestException => ProviderSearchFailure.TransportError,
                        OperationCanceledException => ProviderSearchFailure.TransportError,
                        RateLimitException => ProviderSearchFailure.Throttled,
                        _ => ProviderSearchFailure.Unavailable
                    }, "The requested provider search could not be completed.", ex);
                }
                return (Provider: p.Name, Results: (IReadOnlyList<SymbolSearchResult>)Array.Empty<SymbolSearchResult>(), Completed: false);
            }
        }).ToList();

        var providerResults = await Task.WhenAll(tasks).ConfigureAwait(false);

        // Aggregate results
        foreach (var (provider, results, _) in providerResults)
        {
            var validResults = results
                .Where(static r => !string.IsNullOrWhiteSpace(r.Symbol))
                .Select(r => EnsureResultSource(r, provider))
                .Select(NormalizeResultSymbol)
                .ToList();

            if (validResults.Count > 0)
            {
                sources.Add(provider);
                allResults.AddRange(validResults);
            }
        }

        // Rank corroborated listings without merging instruments solely by their ticker.
        var normalizedQuery = NormalizeSymbolKey(request.Query);
        var deduped = GroupListings(allResults)
            .Select(group => RankSymbolGroup(group, normalizedQuery, providerPriorities))
            .OrderByDescending(r => IsExactSymbolMatch(r.Result, normalizedQuery))
            .ThenByDescending(r => r.Result.MatchScore)
            .ThenByDescending(r => r.ContributingSourceCount)
            .ThenBy(r => GetProviderPriority(r.Result.Source, providerPriorities))
            .ThenBy(r => r.Result.Symbol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Result.Exchange, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Result.AssetType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Result.Figi, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Result.Source, StringComparer.OrdinalIgnoreCase)
            .Take(request.Limit)
            .Select(r => r.Result)
            .ToList();

        // Resolve FIGI before applying ticker-only metadata.
        if (request.IncludeFigi && _figiClient is not null && deduped.Count > 0)
        {
            try
            {
                deduped = (await _figiClient.EnrichWithFigiAsync(deduped, ct).ConfigureAwait(false)).ToList();
                if (!sources.Contains("openfigi"))
                    sources.Add("openfigi");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.Warning(ex, "Failed to enrich search results with FIGI");
            }
        }

        deduped = await EnrichWithMetadataAsync(deduped, ct).ConfigureAwait(false);
        sw.Stop();

        var response = new SymbolSearchResponse(
            Results: deduped,
            TotalCount: deduped.Count,
            Sources: sources,
            ElapsedMs: sw.ElapsedMilliseconds,
            Query: request.Query
        );

        // Cache the response
        ct.ThrowIfCancellationRequested();
        if (!failOnProviderError && providerResults.Length > 0 && providerResults.All(static result => result.Completed))
            _searchCache.Set(cacheKey, response);

        _log.Information("Symbol search for {Query} returned {Count} results from {Sources} in {ElapsedMs}ms",
            request.Query, deduped.Count, string.Join(", ", sources), sw.ElapsedMilliseconds);

        return response;
    }

    private static string NormalizeSymbolKey(string? symbol)
        => symbol?.Trim().ToUpperInvariant() ?? string.Empty;

    private static SymbolSearchResult EnsureResultSource(SymbolSearchResult result, string provider)
        => string.IsNullOrWhiteSpace(result.Source)
            ? result with { Source = provider }
            : result;

    private static IEnumerable<IEnumerable<SymbolSearchResult>> GroupListings(
        IEnumerable<SymbolSearchResult> results)
    {
        var resolved = new List<(ListingKey Key, SymbolSearchResult Result)>();
        foreach (var group in results.GroupBy(result => (
            Symbol: result.Symbol,
            Venue: NormalizeVenue(result.Exchange),
            Asset: NormalizeAssetType(result.AssetType))))
        {
            var listing = group.Key;
            var currencies = group.Select(result => NormalizeSymbolKey(result.Currency))
                .Where(static currency => currency.Length != 0)
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .ToArray();
            var figis = group.Select(result => NormalizeSymbolKey(result.Figi))
                .Where(static figi => figi.Length != 0)
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .ToArray();

            foreach (var result in group)
            {
                var figi = NormalizeSymbolKey(result.Figi);
                var hasListingFacts = listing.Venue.Length != 0 && listing.Asset.Length != 0;
                var currency = NormalizeSymbolKey(result.Currency);
                if (currency.Length == 0 && currencies.Length == 1)
                    currency = currencies[0];

                if (figi.Length == 0 && hasListingFacts && figis.Length == 1 && currencies.Length < 2)
                    figi = figis[0];

                var key = figi.Length != 0
                    ? new ListingKey(figi, "", "", "", "", "")
                    : new ListingKey("", listing.Symbol, listing.Venue, listing.Asset, currency,
                        hasListingFacts && figis.Length == 0 && (currency.Length != 0 || currencies.Length < 2)
                            ? "" : NormalizeSymbolKey(result.Source));
                resolved.Add((key, result));
            }
        }
        return resolved.GroupBy(row => row.Key, row => row.Result);
    }

    private static string NormalizeVenue(string? exchange)
        => MicReference.TryResolve(exchange, out var mic) ? mic.Value : NormalizeSymbolKey(exchange);

    private static string NormalizeAssetType(string? assetType)
        => NormalizeSymbolKey(assetType) switch
        {
            "STOCK" or "COMMON STOCK" or "EQUITY" or "CS" => "STOCK",
            var normalized => normalized
        };

    private sealed record ListingKey(string Figi, string Symbol, string Venue, string Asset, string Currency, string Source);

    private static RankedSymbolSearchResult RankSymbolGroup(
        IEnumerable<SymbolSearchResult> group,
        string normalizedQuery,
        IReadOnlyDictionary<string, int> providerPriorities)
    {
        var candidates = group.ToArray();
        var contributingSourceCount = candidates
            .Select(static r => r.Source)
            .Where(static source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var result = candidates
            .OrderByDescending(r => IsExactSymbolMatch(r, normalizedQuery))
            .ThenByDescending(r => r.MatchScore)
            .ThenBy(r => GetProviderPriority(r.Source, providerPriorities))
            .ThenBy(r => r.Source ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .First();

        if (string.IsNullOrWhiteSpace(result.Figi))
        {
            var identified = candidates.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate.Figi));
            if (identified is not null)
                result = result with { Figi = identified.Figi, CompositeFigi = identified.CompositeFigi };
        }

        return new RankedSymbolSearchResult(result, contributingSourceCount);
    }

    private static bool IsExactSymbolMatch(SymbolSearchResult result, string normalizedQuery)
        => NormalizeSymbolKey(result.Symbol).Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase);

    private static int GetProviderPriority(string? source, IReadOnlyDictionary<string, int> providerPriorities)
        => !string.IsNullOrWhiteSpace(source) && providerPriorities.TryGetValue(source, out var priority)
            ? priority
            : int.MaxValue;

    /// <summary>
    /// Get detailed information about a specific symbol.
    /// </summary>
    /// <param name="symbol">Symbol ticker.</param>
    /// <param name="provider">Optional specific provider to query.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Symbol details or null if not found.</returns>
    public async Task<SymbolDetails?> GetDetailsAsync(
        string symbol,
        string? provider = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(symbol))
            return null;

        var normalizedSymbol = symbol.ToUpperInvariant();

        // Check cache
        var cacheKey = $"{normalizedSymbol}:{provider ?? "any"}";
        if (_detailsCache.TryGetValue(cacheKey, out var cached))
        {
            _log.Debug("Returning cached details for {Symbol}", symbol);
            return cached;
        }

        // Get providers to query
        var providers = string.IsNullOrEmpty(provider)
            ? _providers.Where(p => true)
            : _providers.Where(p => p.Name.Equals(provider, StringComparison.OrdinalIgnoreCase));

        // Query providers in priority order until we get a result
        SymbolDetails? details = null;

        foreach (var p in providers.OrderBy(p => p.Priority))
        {
            try
            {
                var available = await p.IsAvailableAsync(ct).ConfigureAwait(false);
                if (!available)
                    continue;

                details = await p.GetDetailsAsync(new SymbolId(normalizedSymbol), ct).ConfigureAwait(false);
                if (details is not null)
                {
                    _log.Debug("Got details for {Symbol} from {Provider}", symbol, p.Name);
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.Warning(ex, "Failed to get details for {Symbol} from {Provider}", symbol, p.Name);
            }
        }

        // Resolve FIGI using provider-supplied listing facts before applying ticker-only metadata.
        if (details is not null && _figiClient is not null && string.IsNullOrEmpty(details.Figi))
        {
            try
            {
                var figi = await _figiClient.ResolveUniqueListingAsync(
                    normalizedSymbol, details.Exchange, details.AssetType, ct).ConfigureAwait(false);
                if (figi is not null)
                {
                    details = details with
                    {
                        Figi = figi.Figi,
                        CompositeFigi = figi.CompositeFigi
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.Warning(ex, "Failed to enrich details with FIGI for {Symbol}", symbol);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (details is not null)
        {
            details = await EnrichDetailsWithMetadataAsync(details, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _detailsCache.Set(cacheKey, details);
        }

        return details;
    }

    /// <summary>
    /// Lookup FIGI identifiers for symbols.
    /// </summary>
    /// <param name="symbols">List of symbols to lookup.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Dictionary of symbol to FIGI mappings.</returns>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<FigiMapping>>> LookupFigiAsync(
        IEnumerable<string> symbols,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (_figiClient is null)
        {
            return new Dictionary<string, IReadOnlyList<FigiMapping>>();
        }

        return await _figiClient.BulkLookupByTickersAsync(symbols, ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Search OpenFIGI directly.
    /// </summary>
    /// <param name="query">Search query.</param>
    /// <param name="limit">Maximum results.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<FigiMapping>> SearchFigiAsync(
        string query,
        int limit = 20,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (_figiClient is null)
        {
            return Array.Empty<FigiMapping>();
        }

        return await _figiClient.SearchAsync(query, limit: limit, ct: ct).ConfigureAwait(false);
    }

    private async Task<List<SymbolSearchResult>> EnrichWithMetadataAsync(
        List<SymbolSearchResult> results,
        CancellationToken ct)
    {
        var enriched = new List<SymbolSearchResult>();

        foreach (var result in results)
        {
            var metadata = await _metadataService.GetMetadataAsync(result.Symbol, ct).ConfigureAwait(false);
            if (metadata is not null)
            {
                enriched.Add(result with
                {
                    Name = string.IsNullOrEmpty(result.Name) || result.Name == result.Symbol
                        ? metadata.Name
                        : result.Name,
                    Country = result.Country ?? metadata.Country
                });
            }
            else
            {
                enriched.Add(result);
            }
        }

        return enriched;
    }

    private async Task<SymbolDetails> EnrichDetailsWithMetadataAsync(SymbolDetails details, CancellationToken ct)
    {
        var metadata = await _metadataService.GetMetadataAsync(details.Symbol, ct).ConfigureAwait(false);
        if (metadata is null)
            return details;

        return details with
        {
            Name = string.IsNullOrEmpty(details.Name) || details.Name == details.Symbol
                ? metadata.Name
                : details.Name,
            Sector = details.Sector ?? metadata.Sector,
            Industry = details.Industry ?? metadata.Industry,
            Exchange = details.Exchange ?? metadata.Exchange,
            Country = details.Country ?? metadata.Country,
            MarketCap = details.MarketCap ?? metadata.MarketCap,
            PaysDividend = details.PaysDividend ?? metadata.PaysDividend
        };
    }

    private static string BuildCacheKey(SymbolSearchRequest request)
    {
        return $"{request.Query}:{request.Limit}:{request.AssetType}:{request.Exchange}:{request.Provider}:{request.IncludeFigi}";
    }

    private static SymbolSearchResult NormalizeResultSymbol(SymbolSearchResult result)
        => result with { Symbol = NormalizeSymbolKey(result.Symbol) };

    private sealed record RankedSymbolSearchResult(SymbolSearchResult Result, int ContributingSourceCount);

    /// <summary>
    /// Clear the search and details cache.
    /// </summary>
    public void ClearCache()
    {
        _searchCache.Clear();
        _detailsCache.Clear();
        _log.Debug("Symbol search cache cleared");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (var provider in _providers)
        {
            if (provider is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        _figiClient?.Dispose();
        _searchCache.Clear();
        _detailsCache.Clear();
    }


}

/// <summary>
/// Provider availability status.
/// </summary>
public sealed record ProviderStatus(
    string Name,
    string DisplayName,
    int Priority,
    bool Available
);
