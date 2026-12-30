using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;
using Meridian.Infrastructure.Utilities;

namespace Meridian.Infrastructure.Adapters.Plaid;

/// <summary>
/// Implements Plaid API calls over HTTP using explicit client credentials and access tokens.
/// </summary>
public sealed partial class PlaidHttpClient : IPlaidClient, IPlaidFinancialRead
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Plaid's documented maximum length for <c>idempotency_key</c>.</summary>
    public const int MaxIdempotencyKeyLength = 50;

    /// <summary>Transfer description sent to Plaid; kept within Plaid's short description limit.</summary>
    public const string TransferDescription = "Meridian pmt";

    private readonly HttpClient _httpClient;

    public PlaidHttpClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<PlaidLinkTokenResponse> CreateLinkTokenAsync(
        PlaidClientCredentials credentials,
        PlaidLinkTokenRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var products = ResolveProducts(request.Products);
        var payload = new
        {
            client_id = credentials.ClientId,
            secret = credentials.Secret,
            client_name = string.IsNullOrWhiteSpace(request.ClientName) ? "Meridian" : request.ClientName,
            language = string.IsNullOrWhiteSpace(request.Language) ? "en" : request.Language,
            country_codes = request.CountryCodes is { Count: > 0 } ? request.CountryCodes : ["US"],
            user = new { client_user_id = request.UserId },
            products = products.Select(ToPlaidProduct).ToArray(),
            webhook = request.WebhookUrl,
            institution_id = string.IsNullOrWhiteSpace(request.InstitutionId) ? null : request.InstitutionId
        };

        var response = await PostAsync<LinkTokenCreateResponse>(credentials, "/link/token/create", payload, ct)
            .ConfigureAwait(false);
        return new PlaidLinkTokenResponse(
            response.LinkToken,
            response.Expiration,
            response.RequestId,
            products,
            request.InstitutionId,
            request.InstitutionName,
            credentials.Environment);
    }

    // Plaid resolves the institution from the access token and refuses products in update mode.
    public async Task<PlaidLinkTokenResponse> CreateUpdateLinkTokenAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        PlaidLinkTokenRequest request,
        bool selectAccounts,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        var response = await PostAsync<LinkTokenCreateResponse>(credentials, "/link/token/create", new
        {
            client_id = credentials.ClientId,
            secret = credentials.Secret,
            access_token = accessToken,
            client_name = string.IsNullOrWhiteSpace(request.ClientName) ? "Meridian" : request.ClientName,
            language = string.IsNullOrWhiteSpace(request.Language) ? "en" : request.Language,
            country_codes = request.CountryCodes is { Count: > 0 } ? request.CountryCodes : ["US"],
            user = new { client_user_id = request.UserId },
            webhook = request.WebhookUrl,
            update = selectAccounts ? new { account_selection_enabled = true } : null
        }, ct).ConfigureAwait(false);
        return new PlaidLinkTokenResponse(response.LinkToken, response.Expiration, response.RequestId, [],
            request.InstitutionId, request.InstitutionName, credentials.Environment);
    }

    public async Task<PlaidItemAccessState> GetItemAccessAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        string itemId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        var response = await PostAsync<ItemGetResponse>(credentials, "/item/get", AuthenticatedPayload(credentials, accessToken), ct)
            .ConfigureAwait(false);
        if (response.Item is not { } item || !string.Equals(item.ItemId, itemId, StringComparison.Ordinal))
            throw new InvalidDataException("Plaid item response does not match the requested item.");
        return new PlaidItemAccessState(item.Error is null ? null : item.Error.ErrorCode ?? "UNKNOWN", item.ConsentExpiresAt);
    }

    public async Task<IReadOnlyList<string>> GetSharedAccountIdsAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        string itemId,
        CancellationToken ct = default)
    {
        var response = await PostAsync<AccountsGetResponse>(credentials, "/accounts/get", AuthenticatedPayload(credentials, accessToken), ct)
            .ConfigureAwait(false);
        if (response.Accounts is null || !string.Equals(response.Item?.ItemId, itemId, StringComparison.Ordinal))
            throw new InvalidDataException("Plaid account response does not match the requested item.");
        return response.Accounts.Select(static account => account?.AccountId).OfType<string>().ToArray();
    }

    public async Task<PlaidInstitutionSearchResult> SearchInstitutionsAsync(
        PlaidClientCredentials credentials,
        string query,
        IReadOnlyList<PlaidProductDto>? products = null,
        IReadOnlyList<string>? countryCodes = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var requestedProducts = ResolveProducts(products);
        var requestedCountryCodes = countryCodes is { Count: > 0 } ? countryCodes : ["US"];
        var response = await PostAsync<InstitutionsSearchResponse>(
                credentials,
                "/institutions/search",
                new
                {
                    client_id = credentials.ClientId,
                    secret = credentials.Secret,
                    query = query.Trim(),
                    products = requestedProducts.Select(ToPlaidProduct).ToArray(),
                    country_codes = requestedCountryCodes
                },
                ct)
            .ConfigureAwait(false);
        return new PlaidInstitutionSearchResult(
            query.Trim(),
            response.Institutions.Select(MapInstitution).ToArray(),
            response.RequestId);
    }

    public async Task<(string ItemId, string AccessToken, string? RequestId)> ExchangePublicTokenAsync(
        PlaidClientCredentials credentials,
        string publicToken,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicToken);
        var response = await PostAsync<ItemPublicTokenExchangeResponse>(
                credentials,
                "/item/public_token/exchange",
                new
                {
                    client_id = credentials.ClientId,
                    secret = credentials.Secret,
                    public_token = publicToken
                },
                ct)
            .ConfigureAwait(false);
        return (response.ItemId, response.AccessToken, response.RequestId);
    }

    public Task<IReadOnlyList<PlaidBalanceDto>> GetBalancesAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        CancellationToken ct = default) => ReadBalancesAsync(credentials, accessToken, expectedItemId: null, ct);

    /// <summary>Reads balances only when the response belongs to the expected Plaid item.</summary>
    public Task<IReadOnlyList<PlaidBalanceDto>> GetBalancesForItemAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        string itemId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        return ReadBalancesAsync(credentials, accessToken, itemId, ct);
    }

    private async Task<IReadOnlyList<PlaidBalanceDto>> ReadBalancesAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        string? expectedItemId,
        CancellationToken ct)
    {
        var response = await PostAsync<AccountsGetResponse>(
                credentials,
                "/accounts/balance/get",
                AuthenticatedPayload(credentials, accessToken),
                ct)
            .ConfigureAwait(false);
        if (expectedItemId is not null && !string.Equals(response.Item?.ItemId, expectedItemId, StringComparison.Ordinal))
            throw new InvalidDataException("Plaid balance response does not match the requested item.");
        var asOf = DateTimeOffset.UtcNow;
        var accounts = response.Accounts ?? throw new InvalidDataException("Plaid did not return a balance account list.");
        return accounts.Select(account =>
        {
            if (account is null || string.IsNullOrWhiteSpace(account.AccountId))
                throw new InvalidDataException("Plaid returned a balance without an account identifier.");

            var balances = account.Balances;
            var currency = StatedCurrency(balances?.IsoCurrencyCode, balances?.UnofficialCurrencyCode);
            return new PlaidBalanceDto(account.AccountId, ExactAmount(balances?.Available), ExactAmount(balances?.Current), currency, asOf, IsFresh: true)
            {
                AccountType = account.Type,
                ProviderUpdatedAt = balances?.LastUpdated,
                ItemConsentExpiresAt = response.Item?.ConsentExpiresAt
            };
        }).ToArray();
    }

    public async Task<PlaidTransactionsSyncResult> SyncTransactionsAsync(
        PlaidClientCredentials credentials, string accessToken, string? cursor, CancellationToken ct = default)
    {
        var page = await ReadForReviewAsync(credentials, accessToken, cursor, ct).ConfigureAwait(false);
        if (page.InvalidRecords.Count > 0)
            throw new InvalidDataException("Plaid returned a financial record that requires review.");
        return page;
    }

    public async Task<PlaidTransactionsSyncResult> ReadForReviewAsync(
        PlaidClientCredentials credentials, string accessToken, string? cursor, CancellationToken ct)
    {
        var response = await PostAsync<TransactionsSyncResponse>(
                credentials,
                TransactionsPath,
                new
                {
                    client_id = credentials.ClientId,
                    secret = credentials.Secret,
                    access_token = accessToken,
                    cursor,
                    count = 500
                },
                ct)
            .ConfigureAwait(false);
        if (response.Added is null || response.Modified is null || response.Removed is null ||
            response.HasMore is null || response.NextCursor is null)
            throw new InvalidDataException("Plaid transaction sync returned an incomplete page.");

        // An initial, empty response may explicitly carry an empty cursor until data is available.
        if (string.IsNullOrWhiteSpace(response.NextCursor) &&
            (response.NextCursor.Length != 0 || response.HasMore.Value || response.Added.Length != 0 ||
             response.Modified.Length != 0 || response.Removed.Length != 0 || !string.IsNullOrEmpty(cursor)))
            throw new InvalidDataException("Plaid transaction sync returned an unusable cursor.");

        var invalid = new List<FinancialObservation>();
        var removed = new List<PlaidRemovedTransactionDto>();
        foreach (var row in response.Removed)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.TransactionId) || string.IsNullOrWhiteSpace(row.AccountId))
                invalid.Add(new(row?.AccountId ?? "", row?.TransactionId ?? "", FinancialOperation.Removed, IssueCode: "missing-removal-identity"));
            else
                removed.Add(new(row.TransactionId, row.AccountId));
        }
        return new PlaidTransactionsSyncResult(
            response.NextCursor,
            response.HasMore.Value,
            Normalize(response.Added, FinancialOperation.Added, invalid),
            Normalize(response.Modified, FinancialOperation.Modified, invalid),
            removed.Select(static row => row.TransactionId).ToArray(),
            response.RequestId)
        {
            Removed = removed,
            InvalidRecords = invalid
        };
    }

    public async Task<PlaidInvestmentsSnapshot> GetInvestmentsAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        CancellationToken ct = default)
    {
        var holdings = await PostAsync<InvestmentsHoldingsGetResponse>(
                credentials,
                "/investments/holdings/get",
                AuthenticatedPayload(credentials, accessToken),
                ct)
            .ConfigureAwait(false);
        var transactions = await PostAsync<InvestmentsTransactionsGetResponse>(
                credentials,
                "/investments/transactions/get",
                new
                {
                    client_id = credentials.ClientId,
                    secret = credentials.Secret,
                    access_token = accessToken,
                    start_date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-90)).ToString("yyyy-MM-dd"),
                    end_date = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd")
                },
                ct)
            .ConfigureAwait(false);
        var securities = holdings.Securities.ToDictionary(static s => s.SecurityId, StringComparer.OrdinalIgnoreCase);
        var asOf = DateTimeOffset.UtcNow;
        return new PlaidInvestmentsSnapshot(
            holdings.Holdings.Select(holding =>
            {
                securities.TryGetValue(holding.SecurityId, out var security);
                return new PlaidInvestmentHoldingDto(
                    holding.AccountId,
                    holding.SecurityId,
                    security?.TickerSymbol,
                    security?.Name,
                    holding.Quantity,
                    holding.InstitutionValue,
                    StatedCurrency(holding.IsoCurrencyCode, holding.UnofficialCurrencyCode),
                    asOf);
            }).ToArray(),
            transactions.InvestmentTransactions.Select(transaction => new PlaidInvestmentTransactionDto(
                transaction.InvestmentTransactionId,
                transaction.AccountId,
                transaction.SecurityId,
                ParseDate(transaction.Date) ?? DateOnly.FromDateTime(DateTime.UtcNow),
                transaction.Name,
                transaction.Type,
                transaction.Quantity ?? 0m,
                transaction.Amount,
                StatedCurrency(transaction.IsoCurrencyCode, transaction.UnofficialCurrencyCode))).ToArray(),
            holdings.RequestId ?? transactions.RequestId);
    }

    public async Task<IReadOnlyList<PlaidIdentitySnapshot>> GetIdentityAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        CancellationToken ct = default)
    {
        var response = await PostAsync<IdentityGetResponse>(
                credentials,
                "/identity/get",
                AuthenticatedPayload(credentials, accessToken),
                ct)
            .ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        return response.Accounts.Select(account =>
        {
            var owner = account.Owners.FirstOrDefault();
            return new PlaidIdentitySnapshot(
                account.AccountId,
                owner?.Names.FirstOrDefault(),
                owner?.Emails.FirstOrDefault()?.Data,
                owner?.PhoneNumbers.FirstOrDefault()?.Data,
                string.IsNullOrWhiteSpace(owner?.Names.FirstOrDefault()) ? "unverified" : "verified",
                now);
        }).ToArray();
    }

    public async Task<(string AuthorizationId, bool Approved, string? DecisionRationale)> AuthorizeTransferAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        PlaidTransferRequest request,
        PlaidTransferAuthorizationContext context,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.LegalName);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.IdempotencyKey);
        if (context.IdempotencyKey.Length > MaxIdempotencyKeyLength)
        {
            throw new ArgumentException(
                $"Plaid idempotency keys are limited to {MaxIdempotencyKeyLength} characters.",
                nameof(context));
        }

        var response = await PostAsync<TransferAuthorizationCreateResponse>(
                credentials,
                "/transfer/authorization/create",
                new
                {
                    client_id = credentials.ClientId,
                    secret = credentials.Secret,
                    access_token = accessToken,
                    account_id = request.PlaidAccountId,
                    type = request.Direction,
                    network = "ach",
                    amount = request.Amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                    ach_class = request.SecCode,
                    idempotency_key = context.IdempotencyKey,
                    // Plaid requires the account holder's legal name here, never the Meridian operator.
                    user = new { legal_name = context.LegalName }
                },
                ct)
            .ConfigureAwait(false);
        return (response.Authorization.Id, response.Authorization.Decision == "approved", response.Authorization.DecisionRationale?.Description);
    }

    public async Task<(string TransferId, string Status)> CreateTransferAsync(
        PlaidClientCredentials credentials,
        string accessToken,
        PlaidTransferRequest request,
        string authorizationId,
        CancellationToken ct = default)
    {
        var response = await PostAsync<TransferCreateResponse>(
                credentials,
                "/transfer/create",
                new
                {
                    client_id = credentials.ClientId,
                    secret = credentials.Secret,
                    access_token = accessToken,
                    account_id = request.PlaidAccountId,
                    // /transfer/create is idempotent per authorization_id; Plaid limits description length,
                    // so the payment id travels in the authorization idempotency key instead.
                    authorization_id = authorizationId,
                    description = TransferDescription
                },
                ct)
            .ConfigureAwait(false);
        return (response.Transfer.Id, response.Transfer.Status);
    }

    private async Task<T> PostAsync<T>(
        PlaidClientCredentials credentials,
        string path,
        object payload,
        CancellationToken ct)
    {
        using var response = await _httpClient.PostAsJsonAsync(BuildUri(credentials, path), payload, JsonOptions, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && path is TransactionsPath or "/accounts/balance/get" or "/identity/get"
            or "/investments/holdings/get" or "/investments/transactions/get")
            throw await ReadFinancialFailureAsync(response, path == TransactionsPath, ct).ConfigureAwait(false);
        if (path == TransferGetPath && await IsTransferNotFoundAsync(response, ct).ConfigureAwait(false))
            throw new PlaidTransferNotFoundException();
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
        return result ?? throw new InvalidOperationException($"Plaid endpoint '{path}' returned an empty response.");
    }

    private static Uri BuildUri(PlaidClientCredentials credentials, string path)
    {
        var host = credentials.Environment switch
        {
            PlaidEnvironmentDto.Production => "https://production.plaid.com",
            PlaidEnvironmentDto.Development => "https://development.plaid.com",
            _ => "https://sandbox.plaid.com"
        };
        return new Uri($"{host}{path}", UriKind.Absolute);
    }

    private static object AuthenticatedPayload(PlaidClientCredentials credentials, string accessToken)
        => new
        {
            client_id = credentials.ClientId,
            secret = credentials.Secret,
            access_token = accessToken
        };

    /// <summary>
    /// The major currency Plaid states, or null when it is missing, unofficial or not a major unit.
    /// Plaid documents this field as ISO 4217, so GBp here is not evidence for pence or for pounds.
    /// </summary>
    private static string? StatedCurrency(string? iso, string? unofficial)
        => unofficial is null && ProviderCurrencyCodes.TryNormalizeMajorUnit(iso, out var code, out _)
            && CurrencyCodeCatalog.IsRecognized(code) ? code : null;

    private static PlaidTransactionDto MapTransaction(PlaidTransaction? transaction)
    {
        if (transaction is null || string.IsNullOrWhiteSpace(transaction.TransactionId) ||
            string.IsNullOrWhiteSpace(transaction.AccountId) || transaction.Amount is null ||
            transaction.Pending is null || transaction.Name is null)
            throw new InvalidDataException("A Plaid transaction is missing required identity, amount, name or booking status.");

        if (transaction.Amount.Value.ValueKind != JsonValueKind.Number ||
            !SecurityScheduleDecimal.TryRead(transaction.Amount.Value, out var amount) || !BankStatementLineDto.CanRetainAmount(amount))
            throw new InvalidDataException("The Plaid amount cannot be represented exactly.");
        if (StatedCurrency(transaction.IsoCurrencyCode, transaction.UnofficialCurrencyCode) is not { } currency)
            throw new InvalidDataException("A Plaid transaction requires a supported, unambiguous bank statement currency.");

        return new PlaidTransactionDto(
            transaction.TransactionId,
            transaction.AccountId,
            ParseTransactionDate(transaction.Date),
            transaction.AuthorizedDate is null ? null : ParseTransactionDate(transaction.AuthorizedDate),
            amount,
            currency,
            transaction.Name,
            transaction.MerchantName,
            transaction.Category is { Length: > 0 } ? string.Join(" / ", transaction.Category) : null,
            transaction.PaymentChannel,
            transaction.Pending.Value,
            transaction.TransactionType)
        { PendingTransactionId = transaction.PendingTransactionId };
    }

    private static DateOnly ParseTransactionDate(string? value)
        => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new InvalidDataException("A Plaid transaction date is missing or invalid.");

    private static IReadOnlyList<PlaidProductDto> ResolveProducts(IReadOnlyList<PlaidProductDto>? products)
        => products is { Count: > 0 }
            ? products.Distinct().ToArray()
            : [PlaidProductDto.Transactions, PlaidProductDto.Auth, PlaidProductDto.Identity];

    private static PlaidInstitutionDto MapInstitution(PlaidInstitution institution)
        => new(
            institution.InstitutionId,
            institution.Name,
            institution.Products.Select(ParseProduct).Where(static product => product is not null).Select(static product => product!.Value).Distinct().ToArray(),
            institution.CountryCodes,
            institution.Url,
            institution.PrimaryColor,
            institution.Logo);

    private static PlaidProductDto? ParseProduct(string value)
        => Enum.TryParse<PlaidProductDto>(value, ignoreCase: true, out var parsed) ? parsed : null;

    private static string ToPlaidProduct(PlaidProductDto product)
        => product.ToString().ToLowerInvariant();

    private static DateOnly? ParseDate(string? value)
        => ProviderDateParsing.ParseProviderDateOrNull(value);

    private sealed record LinkTokenCreateResponse(
        [property: JsonPropertyName("link_token")] string LinkToken,
        [property: JsonPropertyName("expiration")] DateTimeOffset? Expiration,
        [property: JsonPropertyName("request_id")] string? RequestId);

    private sealed record ItemGetResponse([property: JsonPropertyName("item")] ItemResponse? Item);

    private sealed record ItemResponse(
        [property: JsonPropertyName("item_id")] string? ItemId,
        [property: JsonPropertyName("error")] ItemErrorResponse? Error,
        [property: JsonPropertyName("consent_expiration_time")] DateTimeOffset? ConsentExpiresAt);

    private sealed record ItemErrorResponse([property: JsonPropertyName("error_code")] string? ErrorCode);

    private sealed record ItemPublicTokenExchangeResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("item_id")] string ItemId,
        [property: JsonPropertyName("request_id")] string? RequestId);

    private sealed record InstitutionsSearchResponse(
        [property: JsonPropertyName("institutions")] PlaidInstitution[] Institutions,
        [property: JsonPropertyName("request_id")] string? RequestId);

    private sealed record PlaidInstitution(
        [property: JsonPropertyName("institution_id")] string InstitutionId,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("products")] string[] Products,
        [property: JsonPropertyName("country_codes")] string[] CountryCodes,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("primary_color")] string? PrimaryColor,
        [property: JsonPropertyName("logo")] string? Logo);

    private sealed record AccountsGetResponse(
        [property: JsonPropertyName("accounts")] PlaidAccountResponse?[]? Accounts,
        [property: JsonPropertyName("item")] PlaidBalanceItemResponse? Item);

    private sealed record PlaidBalanceItemResponse(
        [property: JsonPropertyName("item_id")] string? ItemId,
        [property: JsonPropertyName("consent_expiration_time")] DateTimeOffset? ConsentExpiresAt = null);

    private sealed record PlaidAccountResponse(
        [property: JsonPropertyName("account_id")] string AccountId,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("balances")] PlaidBalanceResponse? Balances,
        [property: JsonPropertyName("owners")] PlaidOwnerResponse[] Owners);

    private static decimal? ExactAmount(JsonElement? field)
    {
        if (field is null || field.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (field.Value.ValueKind == JsonValueKind.Number && SecurityScheduleDecimal.TryRead(field.Value, out var amount))
            return amount;
        throw new InvalidDataException("Plaid returned a number outside the exact decimal range.");
    }

    private sealed record PlaidBalanceResponse(
        [property: JsonPropertyName("last_updated_datetime")] DateTimeOffset? LastUpdated,
        [property: JsonPropertyName("available")] JsonElement? Available,
        [property: JsonPropertyName("current")] JsonElement? Current,
        [property: JsonPropertyName("iso_currency_code")] string? IsoCurrencyCode,
        [property: JsonPropertyName("unofficial_currency_code")] string? UnofficialCurrencyCode);

    private sealed record TransactionsSyncResponse(
        [property: JsonPropertyName("added")] PlaidTransaction?[]? Added,
        [property: JsonPropertyName("modified")] PlaidTransaction?[]? Modified,
        [property: JsonPropertyName("removed")] PlaidRemovedTransaction?[]? Removed,
        [property: JsonPropertyName("next_cursor")] string? NextCursor,
        [property: JsonPropertyName("has_more")] bool? HasMore,
        [property: JsonPropertyName("request_id")] string? RequestId);

    private sealed record PlaidTransaction(
        [property: JsonPropertyName("transaction_id")] string TransactionId,
        [property: JsonPropertyName("account_id")] string AccountId,
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("authorized_date")] string? AuthorizedDate,
        [property: JsonPropertyName("amount")] JsonElement? Amount,
        [property: JsonPropertyName("pending_transaction_id")] string? PendingTransactionId,
        [property: JsonPropertyName("iso_currency_code")] string? IsoCurrencyCode,
        [property: JsonPropertyName("unofficial_currency_code")] string? UnofficialCurrencyCode,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("merchant_name")] string? MerchantName,
        [property: JsonPropertyName("category")] string[]? Category,
        [property: JsonPropertyName("payment_channel")] string? PaymentChannel,
        [property: JsonPropertyName("pending")] bool? Pending,
        [property: JsonPropertyName("transaction_type")] string? TransactionType);

    private sealed record PlaidRemovedTransaction(
        [property: JsonPropertyName("transaction_id")] string TransactionId,
        [property: JsonPropertyName("account_id")] string AccountId);

    private sealed record InvestmentsHoldingsGetResponse(
        [property: JsonPropertyName("holdings")] PlaidHolding[] Holdings,
        [property: JsonPropertyName("securities")] PlaidSecurity[] Securities,
        [property: JsonPropertyName("request_id")] string? RequestId);

    private sealed record PlaidHolding(
        [property: JsonPropertyName("account_id")] string AccountId,
        [property: JsonPropertyName("security_id")] string SecurityId,
        [property: JsonPropertyName("quantity")] decimal Quantity,
        [property: JsonPropertyName("institution_value")] decimal? InstitutionValue,
        [property: JsonPropertyName("iso_currency_code")] string? IsoCurrencyCode,
        [property: JsonPropertyName("unofficial_currency_code")] string? UnofficialCurrencyCode);

    private sealed record PlaidSecurity(
        [property: JsonPropertyName("security_id")] string SecurityId,
        [property: JsonPropertyName("ticker_symbol")] string? TickerSymbol,
        [property: JsonPropertyName("name")] string? Name);

    private sealed record InvestmentsTransactionsGetResponse(
        [property: JsonPropertyName("investment_transactions")] PlaidInvestmentTransaction[] InvestmentTransactions,
        [property: JsonPropertyName("request_id")] string? RequestId);

    private sealed record PlaidInvestmentTransaction(
        [property: JsonPropertyName("investment_transaction_id")] string InvestmentTransactionId,
        [property: JsonPropertyName("account_id")] string AccountId,
        [property: JsonPropertyName("security_id")] string? SecurityId,
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("quantity")] decimal? Quantity,
        [property: JsonPropertyName("amount")] decimal Amount,
        [property: JsonPropertyName("iso_currency_code")] string? IsoCurrencyCode,
        [property: JsonPropertyName("unofficial_currency_code")] string? UnofficialCurrencyCode);

    private sealed record IdentityGetResponse(
        [property: JsonPropertyName("accounts")] PlaidAccountResponse[] Accounts);

    private sealed record PlaidOwnerResponse(
        [property: JsonPropertyName("names")] string[] Names,
        [property: JsonPropertyName("emails")] PlaidContactPoint[] Emails,
        [property: JsonPropertyName("phone_numbers")] PlaidContactPoint[] PhoneNumbers);

    private sealed record PlaidContactPoint(
        [property: JsonPropertyName("data")] string? Data);

    private sealed record TransferAuthorizationCreateResponse(
        [property: JsonPropertyName("authorization")] TransferAuthorization Authorization);

    private sealed record TransferAuthorization(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("decision")] string Decision,
        [property: JsonPropertyName("decision_rationale")] TransferDecisionRationale? DecisionRationale);

    private sealed record TransferDecisionRationale(
        [property: JsonPropertyName("description")] string? Description);

    private sealed record TransferCreateResponse(
        [property: JsonPropertyName("transfer")] TransferResponse Transfer);

    private sealed record TransferResponse(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("status")] string Status);
}
