using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using DataSourceType = Meridian.Infrastructure.DataSources.DataSourceType;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Core.Diagnostics;
using Meridian.Core.Exceptions;
using Meridian.Core.Logging;
using Meridian.Core.Subscriptions.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Serilog;

namespace Meridian.Infrastructure.Adapters.OpenFigi;

/// <summary>
/// Client for the OpenFIGI API (https://www.openfigi.com/api).
/// Provides mapping between tickers, ISINs, CUSIPs, SEDOLs and FIGI identifiers.
/// Anonymous mapping supports 25 requests per minute with up to 10 jobs each.
/// </summary>
[DataSource("openfigi", "OpenFIGI", DataSourceType.Reference, DataSourceCategory.Free)]
[RequiresCredential("OPENFIGI_API_KEY", EnvironmentVariables = new[] { "OPENFIGI_API_KEY" }, DisplayName = "API Key")]
public sealed class OpenFigiClient : IDisposable
{
    private const string BaseUrl = "https://api.openfigi.com/v3";
    private const int AnonymousJobLimit = 10;
    private const int AuthenticatedJobLimit = 100;
    private static readonly JsonSerializerOptions BulkJson = new() { AllowDuplicateProperties = false };

    internal int RequestsInWindow => _rateLimiter.GetStatus().RequestsInWindow;

    private readonly HttpClient _http;
    private readonly RateLimiter _rateLimiter;
    private readonly ILogger _log;
    private readonly OpenFigiRequestCredentials _credentials;
    private bool _disposed;

    public string Name => "openfigi";
    public string DisplayName => "OpenFIGI";

    /// <summary>
    /// Creates a new OpenFIGI client.
    /// </summary>
    /// <param name="apiKey">Optional API key for higher rate limits. Set OPENFIGI_API_KEY env var or pass directly.</param>
    /// <param name="httpClient">Optional HTTP client for testing.</param>
    /// <param name="log">Optional logger.</param>
    public OpenFigiClient(string? apiKey = null, HttpClient? httpClient = null, ILogger? log = null,
        IProviderCredentialResolver? credentialResolver = null,
        OpenFigiConfig? options = null)
    {
        _log = log ?? LoggingSetup.ForContext<OpenFigiClient>();
        _credentials = new OpenFigiRequestCredentials(apiKey, credentialResolver, useEnvironmentFallback: true);

        // TD-10: Use HttpClientFactory instead of creating new HttpClient instances
        _http = httpClient ?? HttpClientFactoryProvider.CreateClient(HttpClientNames.OpenFigi);
        _http.DefaultRequestHeaders.Add("User-Agent", "Meridian/1.0");

        // Rate limit: 25/min unauthenticated, higher with API key
        var tier = BackfillProviderCatalog.GetTier("openfigi", options?.TierId ?? "free");
        var configured = options?.RateLimitPerMinute ?? tier.RateLimitPerMinute!.Value;
        if (configured < 1 || configured > tier.RateLimitPerMinute)
            throw new ArgumentOutOfRangeException(nameof(options), "OpenFIGI limit exceeds the selected tier ceiling.");
        // A dynamically resolved credential can disappear or change. Preserve the unauthenticated
        // ceiling until request-time credential authority can supply a different limiter.
        var safeCeiling = credentialResolver is not null || string.IsNullOrWhiteSpace(apiKey)
            ? BackfillProviderCatalog.GetTier("openfigi", "free").RateLimitPerMinute!.Value
            : tier.RateLimitPerMinute!.Value;
        var maxRequests = Math.Min(configured, safeCeiling);
        _rateLimiter = new RateLimiter(maxRequests, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(100), _log);
    }

    /// <summary>
    /// Check if the OpenFIGI API is available.
    /// </summary>
    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            // Simple availability check with a known ticker
            var results = await LookupByTickerAsync("AAPL", ct: ct).ConfigureAwait(false);
            return results.Count > 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled probe says nothing about availability; let the caller stop.
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Lookup FIGI mappings by ticker symbol.
    /// </summary>
    /// <param name="ticker">Ticker symbol (e.g., AAPL).</param>
    /// <param name="exchangeCode">Optional exchange code to narrow results (e.g., US).</param>
    /// <param name="marketSector">Optional market sector (Equity, Govt, Mtge, etc.).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<FigiMapping>> LookupByTickerAsync(
        string ticker,
        string? exchangeCode = null,
        string? marketSector = "Equity",
        CancellationToken ct = default)
    {
        var request = new OpenFigiMappingRequest
        {
            IdType = "TICKER",
            IdValue = ticker.ToUpperInvariant(),
            ExchCode = exchangeCode,
            MarketSecDes = marketSector
        };

        var results = await MappingRequestAsync(new[] { request }, ct).ConfigureAwait(false);
        return results.FirstOrDefault() ?? Array.Empty<FigiMapping>();
    }

    /// <summary>
    /// Lookup FIGI mappings by ISIN.
    /// </summary>
    public async Task<IReadOnlyList<FigiMapping>> LookupByIsinAsync(
        string isin,
        string? marketSector = null,
        CancellationToken ct = default)
    {
        var request = new OpenFigiMappingRequest
        {
            IdType = "ID_ISIN",
            IdValue = isin.ToUpperInvariant(),
            MarketSecDes = marketSector
        };

        var results = await MappingRequestAsync(new[] { request }, ct).ConfigureAwait(false);
        return results.FirstOrDefault() ?? Array.Empty<FigiMapping>();
    }

    /// <summary>
    /// Lookup FIGI mappings by CUSIP.
    /// </summary>
    public async Task<IReadOnlyList<FigiMapping>> LookupByCusipAsync(
        string cusip,
        string? marketSector = null,
        CancellationToken ct = default)
    {
        var request = new OpenFigiMappingRequest
        {
            IdType = "ID_CUSIP",
            IdValue = cusip.ToUpperInvariant(),
            MarketSecDes = marketSector
        };

        var results = await MappingRequestAsync(new[] { request }, ct).ConfigureAwait(false);
        return results.FirstOrDefault() ?? Array.Empty<FigiMapping>();
    }

    /// <summary>
    /// Discovers a bond by durable identifier without an implicit equity/corporate filter.
    /// Competing FIGIs remain candidates; response order never resolves an ambiguity.
    /// </summary>
    public async Task<BondFigiLookupResult> LookupBondIdentifierAsync(
        string identifier, string identifierType, string? marketSector = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(identifierType);
        var type = identifierType.Trim().ToUpperInvariant();
        if (type is not ("ISIN" or "CUSIP"))
            throw new ArgumentException("Bond discovery requires an ISIN or CUSIP.", nameof(identifierType));
        if (marketSector is not null && !IsBondSector(marketSector))
            throw new ArgumentException("The requested market sector is not a supported bond sector.", nameof(marketSector));
        var results = type == "ISIN"
            ? await LookupByIsinAsync(identifier.Trim(), marketSector, ct).ConfigureAwait(false)
            : await LookupByCusipAsync(identifier.Trim(), marketSector, ct).ConfigureAwait(false);
        var candidates = results.Where(mapping => IsBondSector(mapping.MarketSector)
                && (marketSector is null || string.Equals(mapping.MarketSector, marketSector, StringComparison.OrdinalIgnoreCase)))
            .Distinct().OrderBy(mapping => mapping.Figi, StringComparer.Ordinal).ToArray();
        return new BondFigiLookupResult(identifier.Trim().ToUpperInvariant(), type, candidates);
    }

    private static bool IsBondSector(string? sector)
        => sector?.Trim().ToUpperInvariant() is "GOVT" or "CORP" or "MTGE" or "MUNI";

    /// <summary>
    /// Lookup FIGI mappings by SEDOL.
    /// </summary>
    public async Task<IReadOnlyList<FigiMapping>> LookupBySedolAsync(
        string sedol,
        string? marketSector = "Equity",
        CancellationToken ct = default)
    {
        var request = new OpenFigiMappingRequest
        {
            IdType = "ID_SEDOL",
            IdValue = sedol.ToUpperInvariant(),
            MarketSecDes = marketSector
        };

        var results = await MappingRequestAsync(new[] { request }, ct).ConfigureAwait(false);
        return results.FirstOrDefault() ?? Array.Empty<FigiMapping>();
    }

    /// <summary>
    /// Bulk lookup FIGI mappings for multiple tickers.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<FigiMapping>>> BulkLookupByTickersAsync(
        IEnumerable<string> tickers,
        string? exchangeCode = null,
        string? marketSector = "Equity",
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(tickers);
        ct.ThrowIfCancellationRequested();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var jobs = new List<OpenFigiMappingRequest>();
        foreach (var value in tickers)
        {
            ct.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(value, nameof(tickers));
            var ticker = value.Trim().ToUpperInvariant();
            if (seen.Add(ticker))
                jobs.Add(new() { IdType = "TICKER", IdValue = ticker, ExchCode = exchangeCode, MarketSecDes = marketSector });
        }

        var results = new Dictionary<string, IReadOnlyList<FigiMapping>>(StringComparer.OrdinalIgnoreCase);
        while (results.Count < jobs.Count)
        {
            ct.ThrowIfCancellationRequested();
            await _rateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);
            if (_http.DefaultRequestHeaders.Contains("X-OPENFIGI-APIKEY"))
                throw new InvalidOperationException("OpenFIGI credentials must be set per request.");

            var offset = results.Count;
            int count = 0;
            using var request = await _credentials.CreateTieredRequestAsync($"{BaseUrl}/mapping", keyed =>
            {
                count = Math.Min(keyed ? AuthenticatedJobLimit : AnonymousJobLimit, jobs.Count - offset);
                return jobs.GetRange(offset, count);
            }, ct).ConfigureAwait(false);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            ThrowIfRateLimited(response);
            if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
                throw new HttpRequestException("OpenFIGI bulk mapping requires a complete HTTP 200 response.", null, response.StatusCode);

            List<OpenFigiMappingResponse>? rows;
            try
            {
                rows = await response.Content.ReadFromJsonAsync<List<OpenFigiMappingResponse>>(BulkJson, ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Malformed OpenFIGI bulk mapping response.");
            }

            if (rows is null || rows.Count != count)
                throw new InvalidDataException("OpenFIGI response count differs from the submitted job count.");
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var job = jobs[offset + i];
                results.Add(job.IdValue!, ValidateBulkRow(job, rows[i], ct));
            }
        }

        ct.ThrowIfCancellationRequested();
        return results;
    }

    private static IReadOnlyList<FigiMapping> ValidateBulkRow(
        OpenFigiMappingRequest job, OpenFigiMappingResponse? row, CancellationToken ct)
    {
        // v3 uses warning for no match. Older responses use error for the same outcome.
        const string noMatch = "No identifier found.";
        if (row is { Data: null, Warning: noMatch, Error: null } or { Data: null, Error: noMatch, Warning: null })
            return Array.Empty<FigiMapping>();

        if (row is not { Data.Count: > 0, Error: null, Warning: null })
            throw new InvalidDataException("OpenFIGI returned an incomplete or failed mapping job.");

        var exchange = NormalizeOpenFigiExchangeCode(job.ExchCode);
        var hasRequestedExchange = exchange is null;
        foreach (var candidate in row.Data)
        {
            ct.ThrowIfCancellationRequested();
            if (candidate is null || !ValidFigi(candidate.Figi) ||
                (candidate.CompositeFigi is not null && !ValidFigi(candidate.CompositeFigi)) ||
                (candidate.ShareClassFigi is not null && !ValidFigi(candidate.ShareClassFigi)) ||
                !string.Equals(candidate.Ticker, job.IdValue, StringComparison.OrdinalIgnoreCase) ||
                (job.MarketSecDes is not null && candidate.MarketSector is not null &&
                 !string.Equals(candidate.MarketSector, job.MarketSecDes, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("OpenFIGI candidate identity does not match the submitted job.");
            hasRequestedExchange |= NormalizeOpenFigiExchangeCode(candidate.ExchCode) == exchange;
        }

        if (!hasRequestedExchange)
            throw new InvalidDataException("OpenFIGI supplied no listing for the requested exchange.");

        return OrderMappingsForPreference(row.Data.Select(MapToFigiMapping), job.ExchCode);
    }

    private static bool ValidFigi(string? value) =>
        value is { Length: 12 } && SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.Figi, value, out _);

    private void ThrowIfRateLimited(HttpResponseMessage response)
    {
        if ((int)response.StatusCode == 429)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (!retryAfter.HasValue && response.Headers.RetryAfter?.Date is { } retryAt)
            {
                var delay = retryAt - DateTimeOffset.UtcNow;
                retryAfter = delay > TimeSpan.Zero ? delay : null;
            }

            throw new RateLimitException(
                "OpenFIGI rate limit exceeded (429)",
                provider: Name,
                retryAfter: retryAfter);
        }
    }

    /// <summary>
    /// Search for securities by query string (uses filter endpoint).
    /// </summary>
    public async Task<IReadOnlyList<FigiMapping>> SearchAsync(
        string query,
        string? exchangeCode = null,
        string? marketSector = "Equity",
        string? securityType = null,
        int limit = 20,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<FigiMapping>();

        await _rateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);

        var filterRequest = new OpenFigiFilterRequest
        {
            Query = query,
            ExchCode = exchangeCode,
            MarketSecDes = marketSector,
            SecurityType = securityType
        };

        try
        {
            using var request = await _credentials.CreateRequestAsync($"{BaseUrl}/filter", filterRequest, ct).ConfigureAwait(false);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadRedactedErrorAsync(ct).ConfigureAwait(false);
                _log.Warning("OpenFIGI filter returned {Status}: {Error}", response.StatusCode, error);
                return Array.Empty<FigiMapping>();
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var data = JsonSerializer.Deserialize<OpenFigiFilterResponse>(json);

            if (data?.Data is null || data.Data.Count == 0)
                return Array.Empty<FigiMapping>();

            return OrderMappingsForPreference(
                    data.Data.Select(MapToFigiMapping),
                    exchangeCode)
                .Take(limit)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.Error(ex, "OpenFIGI search failed for query {Query}", query);
            return Array.Empty<FigiMapping>();
        }
    }

    /// <summary>
    /// Enrich symbol search results with FIGI information.
    /// </summary>
    public async Task<IReadOnlyList<SymbolSearchResult>> EnrichWithFigiAsync(
        IEnumerable<SymbolSearchResult> results,
        CancellationToken ct = default)
    {
        var resultList = results.ToList();
        if (resultList.Count == 0)
            return resultList;

        var figiMappings = new Dictionary<(string Symbol, string Exchange), IReadOnlyList<FigiMapping>>();
        foreach (var group in resultList.GroupBy(r => NormalizeOpenFigiExchangeCode(r.Exchange) ?? string.Empty))
        {
            var tickers = group
                .Select(r => r.Symbol.ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var exchangeCode = string.IsNullOrEmpty(group.Key) ? null : group.Key;
            var groupMappings = await BulkLookupByTickersAsync(tickers, exchangeCode, ct: ct).ConfigureAwait(false);

            foreach (var (symbol, mappings) in groupMappings)
            {
                figiMappings[(symbol.ToUpperInvariant(), group.Key)] = mappings;
            }
        }

        return resultList.Select(r =>
        {
            var exchangeCode = NormalizeOpenFigiExchangeCode(r.Exchange) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(r.Figi) &&
                figiMappings.TryGetValue((r.Symbol.ToUpperInvariant(), exchangeCode), out var mappings) &&
                UniqueListing(mappings, NormalizeOpenFigiExchangeCode(r.Exchange), r.AssetType) is { } best)
            {
                return r with
                {
                    Figi = best.Figi,
                    CompositeFigi = best.CompositeFigi
                };
            }
            return r;
        }).ToList();
    }

    public async Task<FigiMapping?> ResolveUniqueListingAsync(
        string ticker, string? exchange, string? assetType, CancellationToken ct = default)
    {
        var exchangeCode = NormalizeOpenFigiExchangeCode(exchange);
        var mappings = await LookupByTickerAsync(ticker, exchangeCode, marketSector: null, ct: ct)
            .ConfigureAwait(false);
        return UniqueListing(mappings, exchangeCode, assetType);
    }

    private static FigiMapping? UniqueListing(
        IEnumerable<FigiMapping> mappings, string? exchangeCode, string? assetType)
    {
        var asset = NormalizeSecurityType(assetType);
        var matches = mappings
            .Where(mapping => !string.IsNullOrWhiteSpace(mapping.Figi) &&
                (exchangeCode is null || NormalizeOpenFigiExchangeCode(mapping.ExchangeCode) == exchangeCode) &&
                (asset is null || NormalizeSecurityType(mapping.SecurityType) == asset))
            .DistinctBy(mapping => mapping.Figi, StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string? NormalizeSecurityType(string? assetType)
        => assetType?.Trim().ToUpperInvariant() switch
        {
            "STOCK" or "COMMON STOCK" or "EQUITY" or "CS" => "STOCK",
            "" => null,
            var normalized => normalized
        };

    private async Task<IReadOnlyList<IReadOnlyList<FigiMapping>>> MappingRequestAsync(
        IReadOnlyList<OpenFigiMappingRequest> requests,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (requests.Count == 0)
            return Array.Empty<IReadOnlyList<FigiMapping>>();

        await _rateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);

        _log.Debug("Requesting OpenFIGI mappings for {Count} identifiers", requests.Count);

        try
        {
            using var request = await _credentials.CreateRequestAsync($"{BaseUrl}/mapping", requests, ct).ConfigureAwait(false);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadRedactedErrorAsync(ct).ConfigureAwait(false);
                _log.Warning("OpenFIGI mapping returned {Status}: {Error}", response.StatusCode, error);

                ThrowIfRateLimited(response);

                return Enumerable.Repeat<IReadOnlyList<FigiMapping>>(Array.Empty<FigiMapping>(), requests.Count).ToList();
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var data = JsonSerializer.Deserialize<List<OpenFigiMappingResponse>>(json);

            if (data is null)
                return Enumerable.Repeat<IReadOnlyList<FigiMapping>>(Array.Empty<FigiMapping>(), requests.Count).ToList();

            return data.Select((r, index) =>
            {
                if (r.Error is not null)
                {
                    _log.Debug("OpenFIGI error: {Error}", RuntimeDiagnosticRedactor.SanitizeText(r.Error));
                    return Array.Empty<FigiMapping>();
                }

                var preferredExchange = index < requests.Count ? requests[index].ExchCode : null;
                return (IReadOnlyList<FigiMapping>)(r.Data is null
                    ? Array.Empty<FigiMapping>().ToList()
                    : OrderMappingsForPreference(r.Data.Select(MapToFigiMapping), preferredExchange));
            }).ToList();
        }
        catch (JsonException ex)
        {
            _log.Error(ex, "Failed to parse OpenFIGI response");
            return Enumerable.Repeat<IReadOnlyList<FigiMapping>>(Array.Empty<FigiMapping>(), requests.Count).ToList();
        }
    }

    private static FigiMapping MapToFigiMapping(OpenFigiDataItem item)
    {
        return new FigiMapping(
            Figi: item.Figi ?? "",
            CompositeFigi: item.CompositeFigi,
            SecurityType: item.SecurityType,
            MarketSector: item.MarketSector,
            Ticker: item.Ticker,
            Name: item.Name,
            ExchangeCode: item.ExchCode,
            ShareClassFigi: item.ShareClassFigi,
            SecurityDescription: item.SecurityDescription
        );
    }

    private static List<FigiMapping> OrderMappingsForPreference(
        IEnumerable<FigiMapping> mappings,
        string? preferredExchangeCode)
    {
        var mappingList = mappings.ToList();
        var normalizedExchangeCode = NormalizeOpenFigiExchangeCode(preferredExchangeCode);
        if (normalizedExchangeCode is null)
        {
            return mappingList;
        }

        return mappingList
            .OrderByDescending(mapping => string.Equals(
                NormalizeOpenFigiExchangeCode(mapping.ExchangeCode),
                normalizedExchangeCode,
                StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static string? NormalizeOpenFigiExchangeCode(string? exchange)
    {
        var normalized = exchange?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        return normalized switch
        {
            "NASDAQ" or "XNAS" => "UW",
            "NYSE" or "XNYS" => "UN",
            "NYSE ARCA" or "NYSEARCA" or "ARCA" or "ARCX" => "UP",
            "NYSE AMERICAN" or "NYSEAMERICAN" or "AMEX" or "XASE" => "UA",
            _ => normalized
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _rateLimiter.Dispose();
        _http.Dispose();
    }


    private sealed class OpenFigiMappingRequest
    {
        [JsonPropertyName("idType")]
        public string? IdType { get; set; }

        [JsonPropertyName("idValue")]
        public string? IdValue { get; set; }

        [JsonPropertyName("exchCode")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExchCode { get; set; }

        [JsonPropertyName("marketSecDes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? MarketSecDes { get; set; }
    }

    private sealed class OpenFigiMappingResponse
    {
        [JsonPropertyName("warning")]
        public string? Warning { get; set; }

        [JsonPropertyName("data")]
        public List<OpenFigiDataItem>? Data { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    private sealed class OpenFigiFilterRequest
    {
        [JsonPropertyName("query")]
        public string? Query { get; set; }

        [JsonPropertyName("exchCode")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExchCode { get; set; }

        [JsonPropertyName("marketSecDes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? MarketSecDes { get; set; }

        [JsonPropertyName("securityType")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SecurityType { get; set; }
    }

    private sealed class OpenFigiFilterResponse
    {
        [JsonPropertyName("data")]
        public List<OpenFigiDataItem>? Data { get; set; }

        [JsonPropertyName("total")]
        public int Total { get; set; }
    }

    private sealed class OpenFigiDataItem
    {
        [JsonPropertyName("figi")]
        public string? Figi { get; set; }

        [JsonPropertyName("compositeFIGI")]
        public string? CompositeFigi { get; set; }

        [JsonPropertyName("securityType")]
        public string? SecurityType { get; set; }

        [JsonPropertyName("marketSector")]
        public string? MarketSector { get; set; }

        [JsonPropertyName("ticker")]
        public string? Ticker { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("exchCode")]
        public string? ExchCode { get; set; }

        [JsonPropertyName("shareClassFIGI")]
        public string? ShareClassFigi { get; set; }

        [JsonPropertyName("securityDescription")]
        public string? SecurityDescription { get; set; }
    }

}
