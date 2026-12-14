using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Execution.Sdk;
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
public sealed class RobinhoodReadOnlyBrokerageSyncAdapter :
    IBrokerageAccountCatalog,
    IBrokeragePortfolioSync,
    IBrokerageActivitySync
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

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

    /// <summary>
    /// The bridge sends Meridian's own portfolio shape, whose balance figures cannot be null, so a
    /// figure the bridge left out arrives as zero. The payload is read as JSON to see what was sent.
    /// A missing figure is named and the snapshot is not complete, whatever the bridge claimed. A
    /// payload with no balance at all is passed on unchanged and is refused by the sync, as before.
    /// </summary>
    private async Task<BrokeragePortfolioSnapshotDto> GetPortfolioAsync(string endpoint, CancellationToken ct)
    {
        using var document = await GetJsonAsync<JsonDocument>(endpoint, ct).ConfigureAwait(false);
        var snapshot = document.RootElement.Deserialize<BrokeragePortfolioSnapshotDto>(JsonOptions)
            ?? throw new InvalidOperationException("Robinhood read-only sync endpoint returned an empty payload.");
        if (snapshot.Balance is null)
            return snapshot;

        var missing = MissingBalanceFields(document.RootElement);
        if (missing.Count == 0)
            return snapshot;

        return snapshot with
        {
            IsComplete = false,
            CompletenessIssues = (snapshot.CompletenessIssues ?? [])
                .Concat(missing.Select(static field => $"Broker {field} was not reported; the figure is a placeholder, not a balance."))
                .ToArray()
        };
    }

    internal static IReadOnlyList<string> MissingBalanceFields(JsonElement portfolio)
    {
        var balance = default(JsonElement);
        var hasBalance = portfolio.ValueKind == JsonValueKind.Object
            && TryGetPropertyIgnoreCase(portfolio, "balance", out balance)
            && balance.ValueKind == JsonValueKind.Object;
        var missing = new List<string>();
        foreach (var (property, label) in new[] { ("cash", "cash"), ("equity", "equity"), ("buyingPower", "buying power"), ("currency", "balance currency") })
        {
            if (!hasBalance || !TryGetPropertyIgnoreCase(balance, property, out var value)
                || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                || (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())))
                missing.Add(label);
        }

        return missing;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
        string externalAccountId,
        DateTimeOffset? since = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        var endpoint = BuildAccountEndpoint(
            RequireEndpoint(_options.ActivityEndpointTemplate, "activity"),
            externalAccountId,
            since);
        return GetJsonAsync<BrokerageActivitySnapshotDto>(endpoint, ct);
    }

    private async Task<T> GetJsonAsync<T>(string endpoint, CancellationToken ct)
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

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, ct).ConfigureAwait(false);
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
