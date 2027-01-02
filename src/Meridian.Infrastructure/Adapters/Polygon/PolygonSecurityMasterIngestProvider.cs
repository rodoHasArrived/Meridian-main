using Meridian.Core.ReferenceData;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Http;
using Microsoft.Extensions.Logging;

namespace Meridian.Infrastructure.Adapters.Polygon;

public enum PolygonMappingStatus
{
    Supported,
    Incomplete,
    Unsupported
}

public sealed record PolygonReferenceSource(
    string? Ticker, string? Type, bool CurrencyPresent, string? Currency, string? Exchange, string? CompositeFigi,
    string? ShareClassFigi = null);

public sealed record PolygonCurrency(string? Code, string Status, string Reason);

public sealed record PolygonReferenceMapping(
    PolygonReferenceSource Source, PolygonMappingStatus Status, string? ReviewAction, CreateSecurityRequest? Request,
    JsonElement Evidence, PolygonCurrency Currency, bool PreviouslySupported);

public sealed class PolygonConfigurationException()
    : InvalidOperationException("Configure POLYGON_API_KEY or POLYGON__APIKEY before fetching Polygon reference data.");

/// <summary>
/// Pages through the Polygon /v3/reference/tickers endpoint and yields
/// <see cref="CreateSecurityRequest"/> objects for bulk Security Master ingest.
/// Supports filtering by exchange (MIC code) and asset type.
/// </summary>
public sealed class PolygonSecurityMasterIngestProvider : IDisposable
{
    private const string BaseUrl = "https://api.polygon.io";
    private const int PageSize = 250;

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly RateLimiter _rateLimiter;
    private readonly bool _ownsRateLimiter;
    private readonly ILogger<PolygonSecurityMasterIngestProvider> _logger;
    private readonly string? _apiKey;
    private readonly string? _encodedApiKey;
    private bool _disposed;

    public PolygonSecurityMasterIngestProvider(
        ILogger<PolygonSecurityMasterIngestProvider> logger,
        HttpClient? httpClient = null,
        RateLimiter? rateLimiter = null)
    {
        _logger = logger;
        _apiKey = Environment.GetEnvironmentVariable("POLYGON_API_KEY");
        if (string.IsNullOrWhiteSpace(_apiKey))
            _apiKey = Environment.GetEnvironmentVariable("POLYGON__APIKEY");
        _encodedApiKey = _apiKey is not null ? Uri.EscapeDataString(_apiKey) : null;

        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? HttpClientFactoryProvider.CreateClient(HttpClientNames.PolygonSymbolSearch);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Meridian/1.0");

        // Polygon free tier: 5 req/min; unlimited tiers support much higher rates.
        _ownsRateLimiter = rateLimiter is null;
        _rateLimiter = rateLimiter ?? new RateLimiter(5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(12), null);
    }

    /// <summary>
    /// Returns all active tickers for the given exchange / asset-type filter as
    /// <see cref="CreateSecurityRequest"/> objects ready for Security Master bulk import.
    /// </summary>
    /// <param name="exchange">
    /// Optional MIC code (e.g. "XNAS", "XNYS"). When null all exchanges are included.
    /// </param>
    /// <param name="assetType">
    /// Optional Polygon asset type code (e.g. "CS" for common stock, "ETF").
    /// When null all asset types are included.
    /// </param>
    /// <param name="progress">Optional progress callback invoked after each fetched page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Supported requests only. Use FetchMappingsAsync for review evidence.</returns>
    public async Task<IReadOnlyList<CreateSecurityRequest>> FetchAllAsync(
        string? exchange = null,
        string? assetType = null,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var mappings = await FetchMappingsAsync(exchange, assetType, progress, ct).ConfigureAwait(false);
        return mappings.Select(row => row.Request).OfType<CreateSecurityRequest>().ToArray();
    }

    /// <summary>Returns one decision per source row after all pages succeed.</summary>
    public async Task<IReadOnlyList<PolygonReferenceMapping>> FetchMappingsAsync(
        string? exchange = null,
        string? assetType = null,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new PolygonConfigurationException();

        var results = new List<PolygonReferenceMapping>();
        var nextUrl = BuildInitialUrl(exchange, assetType);
        int pagesProcessed = 0;
        var pagination = new PaginationCursorGuard("Polygon Security Master");

        while (!string.IsNullOrEmpty(nextUrl))
        {
            ct.ThrowIfCancellationRequested();
            var pageUri = PolygonPagination.GetAuthenticatedPageUri(nextUrl, _apiKey!);
            pagination.Visit(PolygonPagination.GetPageIdentity(pageUri));
            await _rateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);

            var page = await FetchPageAsync(pageUri, ct).ConfigureAwait(false);

            foreach (var ticker in page.Results ?? Enumerable.Empty<JsonElement>())
                results.Add(MapReference(ticker));

            pagesProcessed++;
            progress?.Report(results.Count);

            _logger.LogDebug("Polygon ingest page {Page}: {Count} tickers fetched so far", pagesProcessed, results.Count);

            // Follow cursor-based pagination via next_url
            nextUrl = page.NextUrl;
        }

        var incomplete = results.Count(row => row.Status == PolygonMappingStatus.Incomplete);
        var unsupported = results.Count(row => row.Status == PolygonMappingStatus.Unsupported);
        _logger.LogInformation(
            "Polygon reference: {Count} rows in {Pages} pages, {Incomplete} incomplete, {Unsupported} unsupported",
            results.Count, pagesProcessed, incomplete, unsupported);

        return results;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private string BuildInitialUrl(string? exchange, string? assetType)
    {
        var url = $"{BaseUrl}/v3/reference/tickers?active=true&limit={PageSize}&apiKey={_encodedApiKey}";
        if (!string.IsNullOrWhiteSpace(exchange))
            url += $"&exchange={Uri.EscapeDataString(exchange)}";
        if (!string.IsNullOrWhiteSpace(assetType))
            url += $"&type={Uri.EscapeDataString(assetType)}";
        return url;
    }

    private async Task<PolygonTickersPage> FetchPageAsync(Uri uri, CancellationToken ct)
    {
        using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Polygon ingest request returned {Status}", response.StatusCode);
            // Do not include the request URI or response body: either may contain credentials.
            throw new HttpRequestException("Polygon Security Master ingest failed.", null, response.StatusCode);
        }

        if (!PolygonTickerProbe.IsComplete(response))
            throw new InvalidOperationException("Polygon returned an incomplete ticker response.");

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (PolygonTickerProbe.IsTickerPage(root) && root.Deserialize<PolygonTickersPage>() is { Results: not null } page)
                return page;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Polygon returned an invalid ticker response.");
        }
        throw new InvalidOperationException("Polygon returned an invalid ticker response.");
    }

    // /v3/reference/tickers does not guarantee a currency by market, MIC, type or locale.
    // base_currency_* describes the other side of a pair and cannot fill a missing trading currency.
    private static PolygonCurrency ResolveCurrency(JsonElement row)
    {
        static string? Read(JsonElement row, string key) =>
            row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        var name = Read(row, "currency_name");
        var symbol = Read(row, "currency_symbol");
        // "GBp" is pence. Folding its case would master a pence listing in pounds.
        if (new[] { name, symbol }.FirstOrDefault(static stated => ProviderCurrencyCodes.Canonicalize(stated) is { } canonical
                && canonical != stated!.Trim().ToUpperInvariant()) is { } minor)
            return new(null, "missing", $"'{minor.Trim()}' names a minor currency unit");

        var observed = CurrencyCodeCatalog.TryNormalizeRecognized(name, out var code);
        var namedCode = observed ? code : name?.Trim().ToUpperInvariant() switch
        {
            "US DOLLAR" => "USD",
            "CANADIAN DOLLAR" => "CAD",
            "EURO" => "EUR",
            "POUND STERLING" => "GBP",
            "JAPANESE YEN" => "JPY",
            _ => null
        };

        if (CurrencyCodeCatalog.TryNormalizeRecognized(symbol, out var iso))
        {
            if (namedCode is not null && namedCode != iso)
                return new(null, "missing", "Conflicting currency_name and currency_symbol");
            return new(iso, "observed", "currency_symbol");
        }

        if (namedCode is not null)
            return observed
                ? new(namedCode, "observed", "currency_name")
                : new(namedCode, "derived", "Explicit currency_name mapped to ISO 4217");

        return new(null, "missing", "Required trading currency absent or unrecognized");
    }

    private static PolygonReferenceMapping MapReference(JsonElement row)
    {
        var ticker = row.Deserialize<PolygonTickerItem>() ?? throw new JsonException("Invalid Polygon ticker.");
        var currency = ResolveCurrency(row);
        var present = row.TryGetProperty("currency_name", out var raw);
        var name = raw.ValueKind == JsonValueKind.String ? raw.GetString() : null;
        var source = new PolygonReferenceSource(ticker.Ticker, ticker.Type, present,
            name, ticker.PrimaryExchange, ticker.CompositeFigi, ticker.ShareClassFigi);
        var assetClass = MapAssetClass(ticker.Type);
        var identified = assetClass is not null && !string.IsNullOrWhiteSpace(ticker.Ticker);
        var previouslySupported = identified && !string.IsNullOrWhiteSpace(name);
        if (assetClass is null || string.IsNullOrWhiteSpace(ticker.Ticker) || currency.Code is null)
        {
            var actions = new List<string>();
            var unsupported = assetClass is null && !string.IsNullOrWhiteSpace(ticker.Type);
            if (assetClass is null)
                actions.Add(ticker.Type == "ETN" ? "Verify exchange-traded note terms with Security Master stewardship."
                    : unsupported ? "Confirm the provider type and approve a canonical mapping."
                    : "Obtain the missing provider type.");
            if (string.IsNullOrWhiteSpace(ticker.Ticker))
                actions.Add("Obtain the listing ticker.");
            if (currency.Code is null)
                actions.Add("Verify the listing currency with the provider.");
            return new(source, unsupported ? PolygonMappingStatus.Unsupported : PolygonMappingStatus.Incomplete,
                string.Join(" ", actions), null, row, currency, previouslySupported);
        }

        var now = DateTimeOffset.UtcNow;
        var securityId = Guid.NewGuid();

        var identifiers = new List<SecurityIdentifierDto>
        {
            new(SecurityIdentifierKind.Ticker, ticker.Ticker, IsPrimary: true, ValidFrom: now, Provider: "polygon")
        };

        if (!string.IsNullOrWhiteSpace(ticker.CompositeFigi))
        {
            identifiers.Add(new(SecurityIdentifierKind.Figi, ticker.CompositeFigi, IsPrimary: false, ValidFrom: now, Provider: "polygon"));
        }

        // Only keys the Security Master stores: a create refuses any other. Polygon's locale, type,
        // share-class FIGI and currency evidence stay on the PolygonReferenceSource the caller retains.
        var commonTerms = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["displayName"] = ticker.Name ?? ticker.Ticker,
            ["currency"] = currency.Code
        };
        // primary_exchange is documented as an ISO 10383 MIC. Anything else is a venue label, never a MIC.
        if (Mic.TryParse(ticker.PrimaryExchange, out var listingMic))
            commonTerms["primaryListingMic"] = listingMic.Value;
        else if (!string.IsNullOrWhiteSpace(ticker.PrimaryExchange))
            commonTerms["exchange"] = ticker.PrimaryExchange.Trim();

        var commonJson = JsonSerializer.SerializeToElement(commonTerms);
        var assetSpecificTerms = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (ticker.Type == "ETF")
            assetSpecificTerms["fundType"] = "ETF";
        var assetSpecificJson = JsonSerializer.SerializeToElement(assetSpecificTerms);

        var request = new CreateSecurityRequest(
            SecurityId: securityId,
            AssetClass: assetClass,
            CommonTerms: commonJson,
            AssetSpecificTerms: assetSpecificJson,
            Identifiers: identifiers,
            EffectiveFrom: now,
            SourceSystem: "polygon",
            UpdatedBy: "PolygonSecurityMasterIngestProvider",
            SourceRecordId: ticker.Ticker,
            Reason: "Bulk ingest from Polygon /v3/reference/tickers");
        return new(source, PolygonMappingStatus.Supported, null, request, row, currency, previouslySupported);
    }

    private static string? MapAssetClass(string? type) => type switch
    {
        "CS" or "OS" => "Equity",
        "ETF" or "ETV" => "ETF",
        "PFD" => "PreferredEquity",
        "ADRC" => "ADR",
        "WARRANT" => "Warrant",
        "RIGHT" => "Right",
        "INDEX" => "Index",
        "FUND" => "Fund",
        _ => null
    };

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsRateLimiter)
            _rateLimiter.Dispose();
        if (_ownsHttpClient)
            _http.Dispose();
    }

    // ── Polygon response models ───────────────────────────────────────────────

    private sealed class PolygonTickersPage
    {
        [JsonPropertyName("results")]
        public List<JsonElement>? Results { get; set; }

        [JsonPropertyName("count")]
        public int Count { get; set; }

        [JsonPropertyName("next_url")]
        public string? NextUrl { get; set; }
    }

    private sealed class PolygonTickerItem
    {
        [JsonPropertyName("ticker")]
        public string? Ticker { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("primary_exchange")]
        public string? PrimaryExchange { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("active")]
        public bool Active { get; set; }

        [JsonPropertyName("share_class_figi")]
        public string? ShareClassFigi { get; set; }

        [JsonPropertyName("composite_figi")]
        public string? CompositeFigi { get; set; }
    }
}
