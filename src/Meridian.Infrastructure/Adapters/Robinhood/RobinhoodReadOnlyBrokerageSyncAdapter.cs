using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Core;
using Read = Meridian.ProviderSdk.ProviderCapabilityKind;
using Microsoft.Extensions.Logging;

namespace Meridian.Infrastructure.Adapters.Robinhood;

public sealed record RobinhoodReadOnlyBrokerageOptions(
    string AccessToken,
    string AccountsEndpoint,
    string PortfolioEndpointTemplate,
    string ActivityEndpointTemplate,
    string DisplayName = "Robinhood read-only")
{
    /// <summary>When supplied, the current host-owned token is read for each request, including revocation.</summary>
    public Func<string?>? AccessTokenProvider { get; init; }

    public static RobinhoodReadOnlyBrokerageOptions FromEnvironment()
        => FromConfiguration(Environment.GetEnvironmentVariable);

    public static RobinhoodReadOnlyBrokerageOptions FromConfiguration(Func<string, string?> getValue)
    {
        ArgumentNullException.ThrowIfNull(getValue);
        return new(
            AccessToken: string.Empty,
            AccountsEndpoint: getValue("ROBINHOOD_BROKERAGE_ACCOUNTS_ENDPOINT") ?? string.Empty,
            PortfolioEndpointTemplate: getValue("ROBINHOOD_BROKERAGE_PORTFOLIO_ENDPOINT_TEMPLATE") ?? string.Empty,
            ActivityEndpointTemplate: getValue("ROBINHOOD_BROKERAGE_ACTIVITY_ENDPOINT_TEMPLATE") ?? string.Empty,
            DisplayName: getValue("ROBINHOOD_BROKERAGE_DISPLAY_NAME") ?? "Robinhood read-only")
        {
            AccessTokenProvider = () => getValue("ROBINHOOD_BROKERAGE_ACCESS_TOKEN")
        };
    }
}

/// <summary>
/// Read-only Robinhood portfolio sync adapter for an authorized brokerage aggregation bridge.
/// This adapter consumes normalized Meridian brokerage DTO payloads from configured endpoints;
/// it intentionally does not call Robinhood's unofficial trading endpoints or store passwords.
/// </summary>
[BrokerageAccountReads(Read.ExecutionHistory, Read.CashTransactions, Read.ReconciliationFeed,
    Read.SettlementStatus, Read.MarginAndFinancing, Read.MarginRequirements,
    Read.SecuritiesBorrow, Read.BorrowAvailability, Read.CollateralHoldings)]
public sealed class RobinhoodReadOnlyBrokerageSyncAdapter :
    IBrokerageAccountCatalog,
    IBrokeragePortfolioSync,
    IBrokerageActivitySync
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // Activity is immutable once admitted to the inbox. Missing amounts and timestamps
    // must fail the read before constructor defaults can turn them into accepted evidence.
    private static readonly JsonSerializerOptions ActivityOptions = new(JsonOptions)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ExcludeBridgeCoverage } }
    };

    // The bridge accepts only a lower bound. A cursor or an extra JSON field cannot attest
    // to a bounded, fully paged read. Leave the extension unmapped as in the legacy contract.
    private static void ExcludeBridgeCoverage(JsonTypeInfo type)
    {
        if (type.Type == typeof(BrokerageActivitySnapshotDto))
            type.Properties.Remove(type.Properties.Single(property =>
                string.Equals(property.Name, nameof(BrokerageActivitySnapshotDto.Coverage), StringComparison.OrdinalIgnoreCase)));
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly RobinhoodReadOnlyBrokerageOptions _options;
    private readonly ILogger<RobinhoodReadOnlyBrokerageSyncAdapter> _logger;

    public RobinhoodReadOnlyBrokerageSyncAdapter(
        IHttpClientFactory httpClientFactory,
        RobinhoodReadOnlyBrokerageOptions options,
        ILogger<RobinhoodReadOnlyBrokerageSyncAdapter> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string ProviderId => "robinhood";

    public string ProviderDisplayName => _options.DisplayName;

    public async Task<IReadOnlyList<BrokerageExternalAccountDto>> GetAccountsAsync(CancellationToken ct = default)
    {
        var endpoint = RequireEndpoint(_options.AccountsEndpoint, "accounts");
        var accounts = await GetJsonAsync<IReadOnlyList<BrokerageExternalAccountDto>>(endpoint, ct).ConfigureAwait(false);
        return accounts
            .Where(static account => string.Equals(account.ProviderId, "robinhood", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(
        string externalAccountId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        var endpoint = BuildAccountEndpoint(
            RequireEndpoint(_options.PortfolioEndpointTemplate, "portfolio"),
            externalAccountId,
            since: null);
        return GetPortfolioAsync(endpoint, ct);
    }

    // Inspect both balance-bearing objects before binding the bridge's compatibility decimals.
    // Explicit null and absent fields carry the same gap. Malformed supplied amounts still fail.
    private async Task<BrokeragePortfolioSnapshotDto> GetPortfolioAsync(string endpoint, CancellationToken ct)
    {
        using var document = await GetJsonAsync<JsonDocument>(endpoint, ct).ConfigureAwait(false);
        var payload = JsonObject.Create(document.RootElement, new JsonNodeOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Robinhood read-only sync endpoint returned an empty payload.");
        var balanceGaps = ReadGaps(payload["balance"] as JsonObject);
        var accountFields = payload["accountSnapshot"] as JsonObject;
        var accountGaps = ReadGaps(accountFields);
        // These two legacy SDK booleans default to false. Record omissions separately
        // so an absent restriction cannot be rendered as an explicit clearance.
        if (accountFields is not null)
        {
            MarkAbsentBlock("accountBlocked", "accountBlockReported");
            MarkAbsentBlock("transfersBlocked", "transferBlockReported");

            void MarkAbsentBlock(string field, string marker)
            {
                if (accountFields[field] is not null)
                    return;
                accountFields.Remove(field);
                var attributes = accountFields["sourceAttributes"] ??= new JsonObject();
                attributes[marker] = "false";
            }
        }

        var snapshot = payload.Deserialize<BrokeragePortfolioSnapshotDto>(JsonOptions)
            ?? throw new InvalidOperationException("Robinhood read-only sync endpoint returned an empty payload.");
        if (snapshot.Balance is null)
            return snapshot with { IsComplete = false };

        // A bridge forwarding a retained snapshot may already have identified placeholders.
        balanceGaps |= snapshot.Balance.Gaps;
        accountGaps |= snapshot.AccountSnapshot?.Gaps ?? BrokerageBalanceGaps.None;
        if ((balanceGaps | accountGaps) == BrokerageBalanceGaps.None)
            return snapshot;

        var issues = new List<string>(snapshot.CompletenessIssues ?? []);
        DescribeGaps(balanceGaps, "Broker", issues);
        DescribeGaps(accountGaps, "Broker account snapshot", issues);
        return snapshot with
        {
            Balance = snapshot.Balance with { Gaps = balanceGaps },
            AccountSnapshot = snapshot.AccountSnapshot is { } account ? account with { Gaps = accountGaps } : null,
            IsComplete = false,
            CompletenessIssues = issues
        };
    }

    private static BrokerageBalanceGaps ReadGaps(JsonObject? amounts)
    {
        if (amounts is null)
            return BrokerageBalanceGaps.None;

        BrokerageBalanceGaps ReadAmount(string name, BrokerageBalanceGaps field)
        {
            if (amounts[name] is { } value &&
                (value.GetValueKind() != JsonValueKind.String || !string.IsNullOrWhiteSpace(value.GetValue<string>())))
                return BrokerageBalanceGaps.None;

            // Absent decimals deserialize to the legacy placeholder. An explicit null would throw.
            amounts.Remove(name);
            return field;
        }

        return ReadAmount("cash", BrokerageBalanceGaps.Cash)
            | ReadAmount("equity", BrokerageBalanceGaps.Equity)
            | ReadAmount("buyingPower", BrokerageBalanceGaps.BuyingPower)
            | (string.IsNullOrWhiteSpace(amounts["currency"]?.GetValue<string>())
                ? BrokerageBalanceGaps.Currency : BrokerageBalanceGaps.None);
    }

    private static void DescribeGaps(BrokerageBalanceGaps gaps, string source, List<string> issues)
    {
        if ((gaps & ~(BrokerageBalanceGaps.Cash | BrokerageBalanceGaps.Equity | BrokerageBalanceGaps.BuyingPower | BrokerageBalanceGaps.Currency)) != 0)
            throw new InvalidDataException("The brokerage bridge supplied an unknown balance gap.");

        void Describe(BrokerageBalanceGaps field, string label)
        {
            if (gaps.HasFlag(field))
                issues.Add($"{source} {label} was not reported; the figure is a placeholder, not a balance.");
        }

        Describe(BrokerageBalanceGaps.Cash, "cash");
        Describe(BrokerageBalanceGaps.Equity, "equity");
        Describe(BrokerageBalanceGaps.BuyingPower, "buying power");
        Describe(BrokerageBalanceGaps.Currency, "balance currency");
    }

    public async Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
        string externalAccountId,
        DateTimeOffset? since = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        var endpoint = BuildAccountEndpoint(
            RequireEndpoint(_options.ActivityEndpointTemplate, "activity"),
            externalAccountId,
            since);
        var snapshot = await GetJsonAsync<BrokerageActivitySnapshotDto>(endpoint, ct, ActivityOptions).ConfigureAwait(false);
        if (!string.Equals(snapshot.ProviderId, ProviderId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(snapshot.AccountId, externalAccountId, StringComparison.Ordinal)
            || snapshot.RetrievedAt == default)
            throw new InvalidDataException("The brokerage bridge did not identify the requested activity and retrieval time.");

        // Nullable annotations do not enforce collection element nullability.
        if (snapshot.Orders.Any(row => row is null) || snapshot.Fills.Any(row => row is null)
            || snapshot.CashTransactions.Any(row => row is null || row.PostedAt == default)
            || snapshot.Activities?.Any(row => row is null) == true || snapshot.CorporateActions?.Any(row => row is null) == true)
            throw new JsonException("The brokerage bridge returned an incomplete activity record.");
        return snapshot;
    }

    private async Task<T> GetJsonAsync<T>(string endpoint, CancellationToken ct, JsonSerializerOptions? options = null)
    {
        ct.ThrowIfCancellationRequested();
        var accessToken = _options.AccessTokenProvider is { } getToken ? getToken() : _options.AccessToken;
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException("ROBINHOOD_BROKERAGE_ACCESS_TOKEN is required for read-only Robinhood brokerage sync.");
        }

        using var client = _httpClientFactory.CreateClient(nameof(RobinhoodReadOnlyBrokerageSyncAdapter));
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Robinhood read-only brokerage sync failed with status {StatusCode}.",
                (int)response.StatusCode);
            throw new InvalidOperationException($"Robinhood read-only sync endpoint failed with status {(int)response.StatusCode}.");
        }

        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
        {
            _logger.LogWarning("Robinhood read-only brokerage sync received an incomplete response with status {StatusCode}.",
                (int)response.StatusCode);
            throw new InvalidOperationException("Robinhood read-only sync endpoint returned an incomplete response.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var value = await JsonSerializer.DeserializeAsync<T>(stream, options ?? JsonOptions, ct).ConfigureAwait(false);
        return value ?? throw new InvalidOperationException("Robinhood read-only sync endpoint returned an empty payload.");
    }

    private static string RequireEndpoint(string endpoint, string capability)
        => string.IsNullOrWhiteSpace(endpoint)
            ? throw new InvalidOperationException($"ROBINHOOD_BROKERAGE_{capability.ToUpperInvariant()} endpoint is not configured.")
            : endpoint;

    private static string BuildAccountEndpoint(string template, string externalAccountId, DateTimeOffset? since)
    {
        var endpoint = template
            .Replace("{accountId}", Uri.EscapeDataString(externalAccountId), StringComparison.OrdinalIgnoreCase)
            .Replace("{externalAccountId}", Uri.EscapeDataString(externalAccountId), StringComparison.OrdinalIgnoreCase);
        return since.HasValue
            ? endpoint.Replace("{since}", Uri.EscapeDataString(since.Value.ToString("O")), StringComparison.OrdinalIgnoreCase)
            : endpoint.Replace("{since}", string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}
