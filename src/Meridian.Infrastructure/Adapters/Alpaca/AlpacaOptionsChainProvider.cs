using System.Globalization;
using System.Net.Http.Headers;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using AlpacaOptions = Meridian.Core.Config.AlpacaOptions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>Read-only Alpaca options observations admitted against complete native contractual
/// metadata and independently verified underlying identity. Feed selection is explicit.</summary>
[DataSource("alpaca-options", "Alpaca Options", DataSourceType.Realtime, DataSourceCategory.Broker,
    Priority = 8, Description = "US equity option chains with greeks and IV via Alpaca Markets Data API")]
[ImplementsAdr("ADR-001", "Options chain provider implementation following provider abstraction contract")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[ImplementsAdr("ADR-010", "HttpClient sourced via IHttpClientFactory; never instantiated directly")]
[RequiresCredential("ALPACA_KEY_ID",
    EnvironmentVariables = new[] { "ALPACA_KEY_ID", "ALPACA__KEYID" },
    DisplayName = "API Key ID",
    Description = "Alpaca API key ID from https://app.alpaca.markets/brokerage/papers")]
[RequiresCredential("ALPACA_SECRET_KEY",
    EnvironmentVariables = new[] { "ALPACA_SECRET_KEY", "ALPACA__SECRETKEY" },
    DisplayName = "API Secret Key",
    Description = "Alpaca API secret key from https://app.alpaca.markets/brokerage/papers")]
public sealed partial class AlpacaOptionsChainProvider : IOptionsChainProvider
{
    private const string DataBaseUrl = "https://data.alpaca.markets";
    private const int ContractPageSize = 10000;
    private const int MaxContractPages = 20;
    private const int ExpirationHorizonYears = 5;
    private const int SnapshotPageSize = 1000;
    private const int MaxSnapshotPages = 10;
    private const long MaxPageBytes = 8 * 1024 * 1024;
    private readonly string _tradingApiBaseUrl;
    private readonly string? _keyId;
    private readonly string? _secretKey;
    private readonly string _optionsFeed;
    private readonly string _underlyingFeed;
    private readonly HttpClient _http;
    private readonly ILogger _log;
    private readonly TimeProvider _timeProvider;
    private readonly OptionContractValidation _validation;
    private readonly RateLimiter? _rateLimiter;

    public string ProviderId => "alpaca";
    public string ProviderDisplayName => "Alpaca Options";
    public string ProviderDescription => "Contract-verified US equity option observations on an explicitly selected Alpaca feed.";
    public int ProviderPriority => 8;
    public ProviderCapabilities ProviderCapabilities => ProviderCapabilities.OptionsChain();
    public bool IsCredentialsConfigured => !string.IsNullOrWhiteSpace(_keyId) && !string.IsNullOrWhiteSpace(_secretKey);
    internal string OptionsFeed => _optionsFeed;
    internal string UnderlyingFeed => _underlyingFeed;
    public OptionsChainCapabilities Capabilities { get; } = new()
    {
        DistinguishesEmptyFromUnavailable = true,
        SupportsGreeks = true,
        SupportsOpenInterest = true,
        SupportsImpliedVolatility = true,
        SupportsIndexOptions = false,
        SupportsHistorical = false,
        SupportsStreaming = false,
        SupportedInstrumentTypes = new[] { InstrumentType.EquityOption }
    };

    public AlpacaOptionsChainProvider(
        IHttpClientFactory httpClientFactory, string? keyId = null, string? secretKey = null,
        HttpClient? httpClient = null, ILogger? log = null, bool? useSandbox = null,
        AlpacaOptions? options = null, ISecurityMasterQueryService? securityMaster = null,
        TimeProvider? timeProvider = null, RateLimiter? rateLimiter = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _keyId = keyId ?? options?.KeyId ?? Environment.GetEnvironmentVariable("ALPACA_KEY_ID")
            ?? Environment.GetEnvironmentVariable("ALPACA__KEYID");
        _secretKey = secretKey ?? options?.SecretKey ?? Environment.GetEnvironmentVariable("ALPACA_SECRET_KEY")
            ?? Environment.GetEnvironmentVariable("ALPACA__SECRETKEY");
        _tradingApiBaseUrl = AlpacaTradingApi.ResolveBaseUrl(useSandbox, _keyId);
        _optionsFeed = options?.OptionsFeed ?? "indicative";
        _underlyingFeed = options is null ? "iex" : options.OptionsUnderlyingFeed;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _validation = new("alpaca", securityMaster, _timeProvider);
        _http = httpClient ?? httpClientFactory.CreateClient(HttpClientNames.AlpacaOptions);
        _http.MaxResponseContentBufferSize = MaxPageBytes;
        _log = log ?? Log.ForContext<AlpacaOptionsChainProvider>();
        _rateLimiter = rateLimiter ?? (IsCredentialsConfigured
            ? RateLimiterRegistry.Shared.GetOrCreate("alpaca", _keyId!, "options-observations",
                200, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(300)) : null);
        // Credential headers are attached to each fixed-origin request, not mutable shared defaults.
        if (!_http.DefaultRequestHeaders.Accept.Any(value => value.MediaType == "application/json"))
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<DateOnly>> GetExpirationsAsync(string underlyingSymbol, CancellationToken ct = default)
    {
        ValidateRequest(underlyingSymbol, ct);
        var references = await FetchContractsAsync(underlyingSymbol, null, ct).ConfigureAwait(false);
        var contracts = await ResolveReferencesAsync(underlyingSymbol, null, references, ct).ConfigureAwait(false);
        return contracts.Values.Select(value => value.Contract.Expiration).Distinct().Order().ToArray();
    }

    public async Task<IReadOnlyList<decimal>> GetStrikesAsync(string underlyingSymbol, DateOnly expiration, CancellationToken ct = default)
    {
        ValidateRequest(underlyingSymbol, ct);
        var references = await FetchContractsAsync(underlyingSymbol, expiration, ct).ConfigureAwait(false);
        var contracts = await ResolveReferencesAsync(underlyingSymbol, expiration, references, ct).ConfigureAwait(false);
        return contracts.Values.Select(value => value.Contract.Strike).Distinct().Order().ToArray();
    }

    public async Task<OptionChainSnapshot?> GetChainSnapshotAsync(
        string underlyingSymbol, DateOnly expiration, int? strikeRange = null, CancellationToken ct = default)
    {
        ValidateRequest(underlyingSymbol, ct);
        if (strikeRange is < 0)
            throw new ArgumentOutOfRangeException(nameof(strikeRange));
        var references = await FetchContractsAsync(underlyingSymbol, expiration, ct).ConfigureAwait(false);
        var contracts = await ResolveReferencesAsync(underlyingSymbol, expiration, references, ct).ConfigureAwait(false);
        var path = $"{DataBaseUrl}/v1beta1/options/snapshots/{Uri.EscapeDataString(underlyingSymbol)}";
        var snapshots = await FetchSnapshotsAsync($"{path}?expiration_date={FormatContractDate(expiration)}", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (contracts.Count == 0 && snapshots.Items.Count == 0)
            return null; // Exhausted, syntactically valid reference AND snapshot populations.
        if (contracts.Count == 0 || snapshots.Items.Count == 0)
            throw Failure(snapshots.PagesRead, "snapshot-contracts-missing");
        var underlying = await ReadUnderlyingAsync(underlyingSymbol, ct).ConfigureAwait(false);
        return MapChain(underlyingSymbol, expiration, strikeRange, contracts, references.PagesRead, snapshots, underlying, ct);
    }

    public async Task<OptionQuote?> GetOptionQuoteAsync(OptionContractSpec contract, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ValidateRequest(contract.UnderlyingSymbol, ct);
        var native = NativeSymbol(contract);
        var reference = await ReadPageAsync(
            $"{_tradingApiBaseUrl}/v2/options/contracts/{Uri.EscapeDataString(native)}",
            AlpacaOptionsJsonContext.Default.AlpacaContractInfo, 0, ct).ConfigureAwait(false);
        if (reference.Value.Symbol != native)
            throw Failure(0, "contract-identity-mismatch");
        var resolved = await ResolveReferencesAsync(contract.UnderlyingSymbol, contract.Expiration,
            new(new[] { reference }, 1), ct).ConfigureAwait(false);
        var actual = resolved[native].Contract;
        if (actual.Strike != contract.Strike || actual.Right != contract.Right || actual.Style != contract.Style
            || actual.Multiplier != contract.Multiplier || actual.InstrumentType != contract.InstrumentType
            || actual.Currency != contract.Currency)
            throw Failure(0, "requested-terms-mismatch");
        var snapshots = await FetchSnapshotsAsync(
            $"{DataBaseUrl}/v1beta1/options/snapshots?symbols={Uri.EscapeDataString(native)}", ct).ConfigureAwait(false);
        if (snapshots.Items.Count == 0)
            throw Failure(0, "snapshot-contracts-missing");
        var rows = ValidateSnapshotPopulation(resolved, snapshots, ct);
        var underlying = await ReadUnderlyingAsync(contract.UnderlyingSymbol, ct).ConfigureAwait(false);
        return MapQuote(resolved[native], rows[native], underlying);
    }

    private void ValidateRequest(string underlying, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(underlying);
        if (!IsCredentialsConfigured)
            throw Failure(0, "credentials-unavailable");
        if (_keyId!.Any(value => value is < '!' or > '~') || _secretKey!.Any(value => value is < '!' or > '~'))
            throw Failure(0, "invalid-credential-format");
        if (_optionsFeed is not ("indicative" or "opra") || _underlyingFeed is not ("iex" or "sip" or "delayed_sip"))
            throw Failure(0, "invalid-feed-configuration");
    }

    private static string FormatContractDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string NativeSymbol(OptionContractSpec contract)
    {
        var native = contract.OccSymbol;
        if (native is null)
        {
            if (contract.Strike * 1000m != decimal.Truncate(contract.Strike * 1000m) || contract.Strike >= 100000m)
                throw Failure(0, "unrepresentable-native-strike");
            native = string.Create(CultureInfo.InvariantCulture,
                $"{contract.UnderlyingSymbol}{contract.Expiration:yyMMdd}{(contract.Right == OptionRight.Call ? 'C' : 'P')}{(long)(contract.Strike * 1000m):D8}");
        }
        return native.Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    private static OptionsDataUnavailableException Failure(int pagesRead, string reason) =>
        new(pagesRead == 0 ? OptionsDataOutcome.Unavailable : OptionsDataOutcome.Incomplete, reason, pagesRead);
}
