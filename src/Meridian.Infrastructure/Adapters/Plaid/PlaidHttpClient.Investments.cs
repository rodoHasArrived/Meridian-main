using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Plaid;

namespace Meridian.Infrastructure.Adapters.Plaid;

public sealed partial class PlaidHttpClient : IPlaidHoldingReader
{
    private sealed record HoldingResponse(
        [property: JsonPropertyName("item")] ItemResponse? Item,
        [property: JsonPropertyName("accounts")] InvestmentAccount?[]? Accounts,
        [property: JsonPropertyName("holdings")] InvestmentPosition?[]? Holdings,
        [property: JsonPropertyName("securities")] InvestmentSecurity?[]? Securities,
        [property: JsonPropertyName("request_id")] string? RequestId);

    private sealed record InvestmentAccount(
        [property: JsonPropertyName("account_id")] string? AccountId,
        [property: JsonPropertyName("type")] string? Type);

    private sealed record InvestmentPosition(
        [property: JsonPropertyName("account_id")] string? AccountId,
        [property: JsonPropertyName("security_id")] string? SecurityId,
        [property: JsonPropertyName("quantity")] JsonElement? Quantity,
        [property: JsonPropertyName("institution_value")] JsonElement? MarketValue,
        [property: JsonPropertyName("institution_price_as_of")] DateOnly? PriceDate,
        [property: JsonPropertyName("iso_currency_code")] string? Currency,
        [property: JsonPropertyName("unofficial_currency_code")] string? UnofficialCurrencyCode);

    private sealed record InvestmentSecurity(
        [property: JsonPropertyName("security_id")] string? SecurityId,
        [property: JsonPropertyName("ticker_symbol")] string? Symbol,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("isin")] string? Isin,
        [property: JsonPropertyName("cusip")] string? Cusip);

    public async Task<PlaidHoldingRead> ReadHoldingsAsync(PlaidClientCredentials credentials, string accessToken,
        string itemId, string accountId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        var data = await PostAsync<HoldingResponse>(credentials, "/investments/holdings/get",
            new
            {
                client_id = credentials.ClientId,
                secret = credentials.Secret,
                access_token = accessToken,
                options = new { account_ids = new[] { accountId } }
            }, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        if (data.Item is not { } item || item.ItemId != itemId)
            throw new InvalidDataException("The investment response did not verify the selected item.");
        if (item.Error is not null || item.ConsentExpiresAt <= now)
            throw new PlaidProviderException(PlaidFailureKind.ConsentRequired) { ItemAccessLost = true };
        if (data.Accounts is not [{ Type: "investment" } account] || account.AccountId != accountId ||
            data.Holdings is null || data.Securities is null || string.IsNullOrWhiteSpace(data.RequestId))
            throw new InvalidDataException("The investment response did not verify the selected item and account.");

        var securities = new Dictionary<string, InvestmentSecurity>(StringComparer.Ordinal);
        foreach (var security in data.Securities)
        {
            if (security is null || string.IsNullOrWhiteSpace(security.SecurityId) || !securities.TryAdd(security.SecurityId, security))
                throw new InvalidDataException("The investment response contains ambiguous identifiers.");
        }
        var positions = new List<InvestmentHoldingObservation>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in data.Holdings)
        {
            if (row?.AccountId != accountId || ExactAmount(row.Quantity) is not decimal quantity || string.IsNullOrWhiteSpace(row.SecurityId) ||
                !seen.Add(row.SecurityId))
                throw new InvalidDataException("Incomplete or duplicate investment holding.");
            securities.TryGetValue(row.SecurityId, out var security);
            var currency = StatedCurrency(row.Currency, row.UnofficialCurrencyCode);
            positions.Add(new(row.SecurityId, security?.Symbol, security?.Name, quantity, currency, ExactAmount(row.MarketValue),
                row.PriceDate, security?.Isin, security?.Cusip));
        }
        return new(itemId, accountId, data.RequestId, now, item.ConsentExpiresAt, positions);
    }
}
