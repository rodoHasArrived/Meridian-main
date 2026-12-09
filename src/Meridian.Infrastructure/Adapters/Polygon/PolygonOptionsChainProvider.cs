using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Options chain provider using the Polygon.io REST API (v3).
/// Provides option chain snapshots, greeks, and contract discovery for US equity options.
/// Snapshot availability and each component's freshness depend on the subscribed plan.
/// </summary>
/// <remarks>
/// API Documentation:
///   Chain snapshots:   GET /v3/snapshot/options/{underlyingAsset}
///   Single contract:   GET /v3/snapshot/options/{underlyingAsset}/{optionsTicker}
///   Expirations:       GET /v3/reference/options/contracts?underlying_ticker={symbol}
/// </remarks>
[DataSource("polygon-options", "Polygon.io Options", DataSourceType.Realtime, DataSourceCategory.Aggregator,
    Priority = 15, Description = "US equity option chains with greeks, IV, and open interest via Polygon.io REST API")]
[ImplementsAdr("ADR-001", "Options chain provider implementation following provider abstraction contract")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[ImplementsAdr("ADR-010", "HttpClient sourced via IHttpClientFactory; never instantiated directly")]
[RequiresCredential("POLYGON_API_KEY",
    EnvironmentVariables = new[] { "POLYGON_API_KEY", "POLYGON__APIKEY" },
    DisplayName = "API Key",
    Description = "Polygon.io API key from https://polygon.io/dashboard/api-keys")]
public sealed partial class PolygonOptionsChainProvider : IOptionsChainProvider
{
    private const string BaseUrl = PolygonEndpoints.RestBase;
    private const int DefaultPageLimit = 250;
    internal const int MaxReferencePages = 100;
    internal const int MaxSnapshotPages = 40;

    private readonly string? _apiKey;
    private readonly HttpClient _http;
    private readonly TimeProvider _timeProvider;

    public string ProviderId => "polygon";
    public string ProviderDisplayName => "Polygon.io Options";
    public string ProviderDescription => "US equity and index option observations via Polygon.io REST API.";
    public int ProviderPriority => 15;
    public ProviderCapabilities ProviderCapabilities => ProviderCapabilities.OptionsChain();

    public OptionsChainCapabilities Capabilities { get; } = new()
    {
        SupportsGreeks = true,
        SupportsOpenInterest = true,
        SupportsImpliedVolatility = true,
        SupportsIndexOptions = true,
        SupportsHistorical = false,
        SupportsStreaming = false,
        SupportedInstrumentTypes = new[] { InstrumentType.EquityOption, InstrumentType.IndexOption }
    };

    public PolygonOptionsChainProvider(
        IHttpClientFactory httpClientFactory,
        string? apiKey = null,
        HttpClient? httpClient = null,
        ILogger? log = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _apiKey = apiKey ?? Environment.GetEnvironmentVariable("POLYGON_API_KEY");
        _http = httpClient ?? httpClientFactory.CreateClient(HttpClientNames.PolygonOptions);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Add("User-Agent", "Meridian/1.0");
        // The optional logger is retained for constructor compatibility. Admission errors are
        // typed and credential-free; OptionsChainService owns routing and failure telemetry.
    }

    public bool IsCredentialsConfigured =>
        !string.IsNullOrWhiteSpace(_apiKey) && _apiKey.Length >= PolygonApiKeyLimits.MinLength;

    public async Task<IReadOnlyList<DateOnly>> GetExpirationsAsync(string underlyingSymbol, CancellationToken ct = default)
    {
        var symbol = ValidateRequest(underlyingSymbol, ct);
        var contracts = await ReadContractsAsync(symbol, null, ct).ConfigureAwait(false);
        return contracts.Values.Select(c => c.Expiration).Distinct().OrderBy(d => d).ToArray();
    }

    public async Task<IReadOnlyList<decimal>> GetStrikesAsync(
        string underlyingSymbol, DateOnly expiration, CancellationToken ct = default)
    {
        var symbol = ValidateRequest(underlyingSymbol, ct);
        var contracts = await ReadContractsAsync(symbol, expiration, ct).ConfigureAwait(false);
        return contracts.Values.Select(c => c.Strike).Distinct().OrderBy(s => s).ToArray();
    }

    public async Task<OptionChainSnapshot?> GetChainSnapshotAsync(
        string underlyingSymbol, DateOnly expiration, int? strikeRange = null, CancellationToken ct = default)
    {
        var symbol = ValidateRequest(underlyingSymbol, ct);
        if (strikeRange is < 0 or > (int.MaxValue - 1) / 2)
            throw new ArgumentOutOfRangeException(nameof(strikeRange));

        // Reference data is indispensable: snapshots omit additional deliverables and the
        // vanilla/binary classification. A multiplier of 100 does not prove standard terms.
        var contracts = await ReadContractsAsync(symbol, expiration, ct).ConfigureAwait(false);
        var path = $"/v3/snapshot/options/{Uri.EscapeDataString(symbol)}";
        var url = $"{BaseUrl}{path}?expiration_date={FormatDate(expiration)}&limit={DefaultPageLimit}";
        var results = await ReadPagesAsync(url, path, MaxSnapshotPages,
            PolygonOptionsJsonContext.Default.PolygonSnapshotResponse, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (contracts.Count == 0 && results.Count == 0)
            return null;
        if (contracts.Count != results.Count)
            throw Failure(ProviderSearchFailure.IncompleteResponse, "Reference and snapshot coverage differ.");

        return MapToChainSnapshot(symbol, expiration, contracts, results, strikeRange, _timeProvider.GetUtcNow(), ct);
    }

    public async Task<OptionQuote?> GetOptionQuoteAsync(OptionContractSpec contract, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var symbol = ValidateRequest(contract.UnderlyingSymbol, ct);
        var ticker = GetRequestedTicker(contract);
        var referencePath = $"/v3/reference/options/contracts/{Uri.EscapeDataString(ticker)}";
        var reference = await ReadResponseAsync($"{BaseUrl}{referencePath}", referencePath,
            PolygonOptionsJsonContext.Default.PolygonSingleContractResponse, ct).ConfigureAwait(false);
        if (reference.Results is null)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Contract reference is missing.");
        var verified = MapContract(reference.Results, symbol, contract.Expiration);
        if (!string.Equals(verified.OccSymbol, ticker, StringComparison.Ordinal)
            || verified.Strike != contract.Strike || verified.Right != contract.Right
            || verified.Style != contract.Style || verified.Multiplier != contract.Multiplier
            || verified.InstrumentType != contract.InstrumentType)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Requested and returned contract economics differ.");

        var path = $"/v3/snapshot/options/{Uri.EscapeDataString(symbol)}/{Uri.EscapeDataString(ticker)}";
        var snapshot = await ReadResponseAsync($"{BaseUrl}{path}", path,
            PolygonOptionsJsonContext.Default.PolygonSingleSnapshotResponse, ct).ConfigureAwait(false);
        if (snapshot.Results is null)
            throw Failure(ProviderSearchFailure.MalformedPayload, "Contract snapshot is missing.");
        ct.ThrowIfCancellationRequested();
        return MapToOptionQuote(verified, snapshot.Results, _timeProvider.GetUtcNow(), snapshot.RequestId);
    }

    private async Task<Dictionary<string, OptionContractSpec>> ReadContractsAsync(
        string symbol, DateOnly? expiration, CancellationToken ct)
    {
        const string path = "/v3/reference/options/contracts";
        var filter = expiration.HasValue ? $"&expiration_date={FormatDate(expiration.Value)}" : string.Empty;
        var url = $"{BaseUrl}{path}?underlying_ticker={Uri.EscapeDataString(symbol)}{filter}&limit={DefaultPageLimit}";
        var records = await ReadPagesAsync(url, path, MaxReferencePages,
            PolygonOptionsJsonContext.Default.PolygonReferenceContractsResponse, ct).ConfigureAwait(false);
        var contracts = new Dictionary<string, OptionContractSpec>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            var contract = MapContract(record, symbol, expiration);
            if (!contracts.TryAdd(contract.OccSymbol!, contract))
                throw Failure(ProviderSearchFailure.MalformedPayload, "Duplicate reference contract identity.");
        }
        return contracts;
    }

    private async Task<IReadOnlyList<TItem>> ReadPagesAsync<TItem>(
        string firstUrl, string path, int maxPages,
        JsonTypeInfo<PolygonOptionsPage<TItem>> typeInfo, CancellationToken ct)
    {
        var records = new List<TItem>();
        var pages = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? next = firstUrl;
        for (var page = 0; next is not null; page++)
        {
            ct.ThrowIfCancellationRequested();
            if (page >= maxPages)
                throw Failure(ProviderSearchFailure.IncompleteResponse, "Options pagination exceeded its page ceiling.");
            var uri = ValidatePageUri(next, path);
            if (!pages.Add(PolygonPagination.GetPageIdentity(uri)))
                throw Failure(ProviderSearchFailure.IncompleteResponse, "Options pagination repeated a page.");
            var cursor = ReadCursor(uri);
            if (cursor is not null && !cursors.Add(cursor))
                throw Failure(ProviderSearchFailure.IncompleteResponse, "Options pagination repeated a cursor.");

            var response = await ReadResponseAsync(uri.AbsoluteUri, path, typeInfo, ct).ConfigureAwait(false);
            if (response.Results is null || response.Results.Count > DefaultPageLimit
                || response.Results.Any(static item => item is null))
                throw Failure(ProviderSearchFailure.MalformedPayload, "Options page has an invalid result collection.");
            if (response.NextUrl is not null && string.IsNullOrWhiteSpace(response.NextUrl))
                throw Failure(ProviderSearchFailure.MalformedPayload, "Options page has an empty continuation.");
            if (response.Results.Count == 0 && response.NextUrl is not null)
                throw Failure(ProviderSearchFailure.IncompleteResponse, "An empty options page claims further results.");
            foreach (var item in response.Results)
            {
                if (item is PolygonOptionSnapshotResult snapshot)
                    snapshot.RequestId = response.RequestId;
            }
            records.AddRange(response.Results);
            next = response.NextUrl;
        }
        return records;
    }

    private async Task<T> ReadResponseAsync<T>(string url, string path, JsonTypeInfo<T> typeInfo, CancellationToken ct)
        where T : IPolygonOptionsResponse
    {
        var uri = ValidatePageUri(url, path);
        try
        {
            using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not null)
                throw Failure(ProviderSearchFailure.IncompleteResponse, "Options endpoint returned partial HTTP content.");
            if (!response.IsSuccessStatusCode)
                throw Failure(response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => ProviderSearchFailure.Throttled,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ProviderSearchFailure.CredentialsUnavailable,
                    _ => ProviderSearchFailure.TransportError
                }, "Options endpoint did not return a successful response.");
            var result = await response.Content.ReadFromJsonAsync(typeInfo, ct).ConfigureAwait(false);
            if (result is null || !string.Equals(result.Status, "OK", StringComparison.OrdinalIgnoreCase))
                throw Failure(ProviderSearchFailure.MalformedPayload, "Options endpoint did not attest a successful payload.");
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw Failure(ProviderSearchFailure.TransportError, "Options endpoint timed out.");
        }
        catch (HttpRequestException)
        {
            // Transport exceptions may include authenticated URLs. Never export the exception
            // body, the raw next_url, or an inner exception containing provider credentials.
            throw Failure(ProviderSearchFailure.TransportError, "Options transport failed.");
        }
        catch (JsonException)
        {
            throw Failure(ProviderSearchFailure.MalformedPayload, "Options endpoint returned malformed JSON.");
        }
    }

    private Uri ValidatePageUri(string url, string path)
    {
        try
        {
            var uri = PolygonPagination.GetAuthenticatedPageUri(url, _apiKey!);
            if (!string.Equals(uri.AbsolutePath, new Uri($"{BaseUrl}{path}").AbsolutePath, StringComparison.Ordinal))
                throw Failure(ProviderSearchFailure.MalformedPayload, "Options continuation changed the endpoint.");
            return uri;
        }
        catch (InvalidOperationException ex) when (ex is not ProviderSearchException)
        {
            throw Failure(ProviderSearchFailure.MalformedPayload, "Options continuation is not on the trusted REST origin.");
        }
    }

    private static string? ReadCursor(Uri uri)
    {
        var values = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => string.Equals(Uri.UnescapeDataString(p[0]), "cursor", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (values.Length > 1 || values.Length == 1 && (values[0].Length != 2 || values[0][1].Length == 0))
            throw Failure(ProviderSearchFailure.MalformedPayload, "Options continuation has an invalid cursor.");
        return values.Length == 0 ? null : Uri.UnescapeDataString(values[0][1]);
    }

    private string ValidateRequest(string underlyingSymbol, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);
        ct.ThrowIfCancellationRequested();
        if (!IsCredentialsConfigured)
            throw Failure(ProviderSearchFailure.CredentialsUnavailable, "Polygon options credentials are unavailable.");
        return underlyingSymbol.Trim().ToUpperInvariant();
    }

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static ProviderSearchException Failure(ProviderSearchFailure kind, string message) => new(kind, message);
}
