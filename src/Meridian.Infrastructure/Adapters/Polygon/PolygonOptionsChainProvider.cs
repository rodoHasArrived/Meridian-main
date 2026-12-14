using System.Globalization;
using System.Net.Http.Headers;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Read-only Polygon options observations. Reference and snapshot populations are traversed fully
/// before publication. Missing terms/prices and incomplete walks fail explicitly so routing can
/// try the next provider. Source times and independent feed timeframes accompany usable quotes.
/// </summary>
[DataSource("polygon-options", "Polygon.io Options", DataSourceType.Realtime, DataSourceCategory.Aggregator,
    Priority = 15, Description = "US equity option chains with greeks, IV, and open interest via Polygon.io REST API")]
[ImplementsAdr("ADR-001", "Options chain provider implementation following provider abstraction contract")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[ImplementsAdr("ADR-010", "HttpClient sourced via IHttpClientFactory; never instantiated directly")]
[RequiresCredential("POLYGON_API_KEY",
    EnvironmentVariables = new[] { "POLYGON_API_KEY", "POLYGON__APIKEY" },
    DisplayName = "API Key", Description = "Polygon.io API key")]
public sealed partial class PolygonOptionsChainProvider : IOptionsChainProvider
{
    internal const int ReferencePageSize = 1000;
    internal const int MaxReferencePages = 20;
    internal const int SnapshotPageSize = 250;
    internal const int MaxSnapshotPages = 20;
    internal const int MaxPageBytes = 8 * 1024 * 1024;
    private const string ReferencePath = "/v3/reference/options/contracts";

    private readonly string? _apiKey;
    private readonly HttpClient _http;
    private readonly ILogger _log;
    private readonly TimeProvider _timeProvider;
    private readonly PolygonOptionContractResolver _contracts;

    public string ProviderId => "polygon";
    public string ProviderDisplayName => "Polygon.io Options";
    public string ProviderDescription => "US equity option chains with greeks and IV via Polygon.io REST API.";
    public int ProviderPriority => 15;
    public ProviderCapabilities ProviderCapabilities => ProviderCapabilities.OptionsChain();
    public OptionsChainCapabilities Capabilities { get; } = new()
    {
        DistinguishesEmptyFromUnavailable = true,
        SupportsGreeks = true,
        SupportsOpenInterest = true,
        SupportsImpliedVolatility = true,
        SupportsIndexOptions = true,
        SupportedInstrumentTypes = [InstrumentType.EquityOption, InstrumentType.IndexOption]
    };

    public PolygonOptionsChainProvider(
        IHttpClientFactory httpClientFactory,
        string? apiKey = null,
        HttpClient? httpClient = null,
        ILogger? log = null,
        ISecurityMasterQueryService? securityMaster = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _apiKey = apiKey ?? Environment.GetEnvironmentVariable("POLYGON_API_KEY");
        _http = httpClient ?? httpClientFactory.CreateClient(HttpClientNames.PolygonOptions);
        _log = log ?? Log.ForContext<PolygonOptionsChainProvider>();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _contracts = new PolygonOptionContractResolver(securityMaster, _timeProvider);
        _http.MaxResponseContentBufferSize = MaxPageBytes;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Meridian/1.0");
    }

    public bool IsCredentialsConfigured =>
        !string.IsNullOrWhiteSpace(_apiKey) && _apiKey.Length >= PolygonApiKeyLimits.MinLength;

    public async Task<IReadOnlyList<DateOnly>> GetExpirationsAsync(string underlyingSymbol, CancellationToken ct = default)
    {
        ValidateRequest(underlyingSymbol, ct);
        var references = await FetchReferencesAsync(underlyingSymbol, null, null, ct).ConfigureAwait(false);
        var contracts = await ResolveReferencesAsync(underlyingSymbol, references, null, ct).ConfigureAwait(false);
        return contracts.Values.Select(contract => contract.Expiration).Distinct().Order().ToArray();
    }

    public async Task<IReadOnlyList<decimal>> GetStrikesAsync(
        string underlyingSymbol, DateOnly expiration, CancellationToken ct = default)
    {
        ValidateRequest(underlyingSymbol, ct);
        var references = await FetchReferencesAsync(underlyingSymbol, expiration, null, ct).ConfigureAwait(false);
        var contracts = await ResolveReferencesAsync(underlyingSymbol, references, expiration, ct).ConfigureAwait(false);
        return contracts.Values.Select(contract => contract.Strike).Distinct().Order().ToArray();
    }

    public async Task<OptionChainSnapshot?> GetChainSnapshotAsync(
        string underlyingSymbol, DateOnly expiration, int? strikeRange = null, CancellationToken ct = default)
    {
        ValidateRequest(underlyingSymbol, ct);
        if (strikeRange is < 0)
            throw new ArgumentOutOfRangeException(nameof(strikeRange));

        var references = await FetchReferencesAsync(underlyingSymbol, expiration, null, ct).ConfigureAwait(false);
        // Validate the entire reference population, including contracts without a returned quote.
        var contracts = await ResolveReferencesAsync(underlyingSymbol, references, expiration, ct).ConfigureAwait(false);
        var path = $"/v3/snapshot/options/{Uri.EscapeDataString(underlyingSymbol)}";
        var snapshots = await FetchPagesAsync(
            $"{path}?expiration_date={FormatDate(expiration)}&limit={SnapshotPageSize}", path,
            PolygonOptionsJsonContext.Default.PolygonSnapshotResponse,
            static response => response.Results, static response => response.NextUrl,
            static response => response.Status, SnapshotPageSize, MaxSnapshotPages, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (snapshots.Items.Count == 0)
        {
            if (contracts.Count != 0)
                throw Failure(snapshots.PagesRead, "snapshot-contracts-missing");
            return null;
        }

        try
        {
            return MapChain(underlyingSymbol, expiration, strikeRange, references, contracts, snapshots, ct);
        }
        catch (OptionsDataUnavailableException ex)
        {
            throw Failure(snapshots.PagesRead, ex.ReasonCode);
        }
    }

    public async Task<OptionQuote?> GetOptionQuoteAsync(OptionContractSpec contract, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ValidateRequest(contract.UnderlyingSymbol, ct);
        // Preserve the native contract ID; never regenerate an adjusted/provider root from the underlying.
        var ticker = NativeTicker(contract);
        var referencePath = $"{ReferencePath}/{Uri.EscapeDataString(ticker)}";
        var referencePage = await ReadPageAsync(referencePath, referencePath,
            PolygonOptionsJsonContext.Default.PolygonSingleContractResponse, 0, ct).ConfigureAwait(false);
        if (!IsSuccessStatus(referencePage.Value.Status) || referencePage.Value.Results is not { } reference)
            throw Failure(0, "contract-reference-unavailable");
        if (referencePage.Value.NextUrl is not null || reference.Ticker != ticker)
            throw Failure(0, "contract-identity-mismatch");

        var path = $"/v3/snapshot/options/{Uri.EscapeDataString(contract.UnderlyingSymbol)}/{Uri.EscapeDataString(ticker)}";
        var page = await ReadPageAsync(path, path, PolygonOptionsJsonContext.Default.PolygonSingleSnapshotResponse, 0, ct)
            .ConfigureAwait(false);
        if (page.Value.Results is not { Details: not null } result || !IsSuccessStatus(page.Value.Status))
            throw Failure(0, "missing-single-snapshot");
        if (page.Value.NextUrl is not null)
            throw Failure(0, "unexpected-single-continuation");

        try
        {
            var resolved = await _contracts.ResolveAsync(contract.UnderlyingSymbol, reference, result.Details, ct)
                .ConfigureAwait(false);
            if (resolved.Strike != contract.Strike || resolved.Expiration != contract.Expiration
                || resolved.Right != contract.Right || resolved.Style != contract.Style
                || resolved.Multiplier != contract.Multiplier || resolved.InstrumentType != contract.InstrumentType
                || !string.Equals(resolved.Currency, contract.Currency, StringComparison.Ordinal))
                throw Failure(0, "requested-terms-mismatch");
            return MapQuote(resolved, new(result, page.ReceivedAt, page.Value.Status!, page.Value.RequestId));
        }
        catch (OptionsDataUnavailableException ex)
        {
            throw Failure(0, ex.ReasonCode);
        }
    }

    private Task<PolygonPageSet<PolygonContractReference>> FetchReferencesAsync(
        string underlying, DateOnly? expiration, string? ticker, CancellationToken ct)
    {
        var query = $"{ReferencePath}?underlying_ticker={Uri.EscapeDataString(underlying)}&limit={ReferencePageSize}&expired=false";
        if (expiration is { } date)
            query += $"&expiration_date={FormatDate(date)}";
        if (ticker is not null)
            query += $"&ticker={Uri.EscapeDataString(ticker)}";
        return FetchPagesAsync(query, ReferencePath, PolygonOptionsJsonContext.Default.PolygonReferenceContractsResponse,
            static response => response.Results, static response => response.NextUrl, static response => response.Status,
            ReferencePageSize, MaxReferencePages, ct);
    }

    private async Task<Dictionary<string, OptionContractSpec>> ResolveReferencesAsync(
        string underlying, PolygonPageSet<PolygonContractReference> references, DateOnly? expiration, CancellationToken ct)
    {
        var contracts = new Dictionary<string, OptionContractSpec>(StringComparer.Ordinal);
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var item in references.Items)
            {
                ct.ThrowIfCancellationRequested();
                var contract = await _contracts.ResolveAsync(underlying, item.Value, null, ct).ConfigureAwait(false);
                if (expiration is { } expected && contract.Expiration != expected)
                    throw Failure(0, "returned-expiration-mismatch");
                var identity = item.Value.Ticker!;
                var serialized = System.Text.Json.JsonSerializer.Serialize(item.Value, PolygonOptionsJsonContext.Default.PolygonContractReference);
                if (raw.TryGetValue(identity, out var prior) && prior != serialized)
                    throw Failure(0, "conflicting-contract-duplicate");
                raw[identity] = serialized;
                contracts[identity] = contract;
            }
            return contracts;
        }
        catch (OptionsDataUnavailableException ex)
        {
            throw Failure(references.PagesRead, ex.ReasonCode);
        }
    }

    private void ValidateRequest(string underlying, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(underlying);
        if (!IsCredentialsConfigured)
            throw Failure(0, "credentials-unavailable");
    }

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string NativeTicker(OptionContractSpec contract)
    {
        var value = contract.OccSymbol ?? string.Create(CultureInfo.InvariantCulture,
            $"{contract.UnderlyingSymbol}{contract.Expiration:yyMMdd}{(contract.Right == OptionRight.Call ? 'C' : 'P')}{(long)(contract.Strike * 1000m):D8}");
        if (value.StartsWith("O:", StringComparison.Ordinal))
            return value;
        return "O:" + value.Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    private static OptionsDataUnavailableException Failure(int pagesRead, string reason) =>
        new(pagesRead == 0 ? OptionsDataOutcome.Unavailable : OptionsDataOutcome.Incomplete, reason, pagesRead);
}
