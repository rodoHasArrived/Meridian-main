using System.Text.Json.Serialization;
using Meridian.Contracts.Plaid;

namespace Meridian.Infrastructure.Adapters.Plaid;

public sealed partial class PlaidHttpClient : IPlaidItemRemovalClient, IPlaidBankAccountVerifier
{
    private sealed record SharedResponse(
        [property: JsonPropertyName("item")] ItemResponse? Item,
        [property: JsonPropertyName("accounts")] PlaidAccountResponse?[]? Accounts);

    public async Task<PlaidDepositVerification> VerifyDepositsAsync(PlaidClientCredentials credentials, string accessToken,
        string itemId, IReadOnlySet<string> accountIds, CancellationToken ct)
    {
        var response = await PostAsync<SharedResponse>(credentials, "/accounts/get",
            AuthenticatedPayload(credentials, accessToken), ct).ConfigureAwait(false);
        var matches = response.Item is { Error: null } item && item.ItemId == itemId &&
            !(item.ConsentExpiresAt <= DateTimeOffset.UtcNow) && response.Accounts is { Length: > 0 } accounts &&
            accounts.Length == accountIds.Count && accounts.All(a => a is { Type: "depository" } && !string.IsNullOrWhiteSpace(a.AccountId)) &&
            accounts.Select(a => a!.AccountId).ToHashSet(StringComparer.Ordinal).SetEquals(accountIds);
        return new(matches, matches ? response.Item!.ConsentExpiresAt : null);
    }

    private sealed record RemovalResponse([property: JsonPropertyName("request_id")] string? RequestId);

    public async Task<string> RemoveItemAsync(PlaidClientCredentials credentials, string accessToken, CancellationToken ct)
    {
        var receipt = await PostAsync<RemovalResponse>(credentials, "/item/remove",
            AuthenticatedPayload(credentials, accessToken), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(receipt.RequestId))
            throw new InvalidDataException("Plaid did not confirm item removal.");
        return receipt.RequestId;
    }
}
