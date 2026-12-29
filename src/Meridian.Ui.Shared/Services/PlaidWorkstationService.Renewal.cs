using Meridian.Application.Integrations;
using Meridian.Contracts.Plaid;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Renews access to an item that is already linked. The item keeps its id, access token, accounts and
/// owner, so a governed binding still holds. Nothing here reads bank data.
/// </summary>
public sealed partial class PlaidWorkstationService
{
    // Plaid gives this much notice before access ends, so a nearer date means it was not renewed.
    private static readonly TimeSpan EndingNotice = TimeSpan.FromDays(7);

    private async Task<PlaidLinkTokenResponse> CreateRenewalLinkTokenAsync(string itemId, PlaidLinkTokenRequest request, CancellationToken ct)
    {
        var (_, item, credentials, token) = await ResolveRenewalAsync(itemId, ct).ConfigureAwait(false);
        return await _client.CreateUpdateLinkTokenAsync(credentials, token, request with
        {
            // Plaid takes both from the item. A caller cannot redirect the item's callbacks either.
            Products = null,
            WebhookUrl = BuildWebhookUrl(),
            InstitutionId = item.InstitutionId,
            InstitutionName = item.InstitutionName
        }, selectAccounts: item.Status == PlaidItemStatusDto.Revoked, ct).ConfigureAwait(false);
    }

    public async Task<PlaidItemDto> RestoreItemAccessAsync(string itemId, string? publicToken = null, CancellationToken ct = default)
    {
        // Authorize before taking the lease, then read the item again once no sync or relink can change it.
        await ResolveRenewalAsync(itemId, ct).ConfigureAwait(false);
        await using var lease = await _repository.AcquireItemSyncLeaseAsync(itemId, ct).ConfigureAwait(false);
        var (access, item, credentials, token) = await ResolveRenewalAsync(itemId, ct).ConfigureAwait(false);

        var state = await _client.GetItemAccessAsync(credentials, token, item.ItemId, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        // A restored item keeps its last notice, which no longer says anything about it.
        var notice = item.Status == PlaidItemStatusDto.Linked ? null : item.LastWebhookCode;
        var wasEnding = notice is "PENDING_EXPIRATION" or "PENDING_DISCONNECT";
        if (state.ErrorCode is not null || state.ConsentExpiresAt <= (wasEnding ? now + EndingNotice : now))
            throw new InvalidOperationException("The bank has not renewed access yet. Finish signing in at the bank, then check again.");

        // The item still works after these notices, so only a new sign-in, or for ending consent a later date, shows renewal.
        if ((notice == "PENDING_DISCONNECT" || (notice == "PENDING_EXPIRATION" && state.ConsentExpiresAt is null))
            && !await SignedInAgainAsync(item, credentials, publicToken, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Plaid cannot show that this bank was renewed. Choose Sign in to bank again and finish signing in.");
        if (item.Status == PlaidItemStatusDto.Revoked && !await SharesMappedAccountsAsync(access, item, credentials, token, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The bank no longer shares every mapped account. Choose Sign in to bank again and select them all.");

        using (access is null ? null : await _scopes!.RecheckAsync(access, false, ct).ConfigureAwait(false))
            await _repository.RestoreItemAccessAsync(item.ItemId, state.ConsentExpiresAt, ct).ConfigureAwait(false);
        return await _repository.GetItemAsync(item.ItemId, ct).ConfigureAwait(false) ?? item;
    }

    /// <summary>Marks a linked item as needing a new sign-in. The caller holds the item lease.</summary>
    private async Task RecordAccessLostAsync(string itemId)
    {
        // Losing the browser connection must not discard an explicit loss of consent.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cleanup.Token;
        // A webhook may have recorded a more exact loss while the sync ran.
        if (await _repository.GetItemAsync(itemId, ct).ConfigureAwait(false) is { Status: PlaidItemStatusDto.Linked })
            await _repository.UpdateItemStatusAsync(itemId, PlaidItemStatusDto.RequiresUpdate, null, null, null, ct).ConfigureAwait(false);
    }

    // Plaid issues a public token only when Link finishes, and it lasts 30 minutes. The access token that
    // comes back is dropped: update mode leaves the retained one in force.
    private async Task<bool> SignedInAgainAsync(PlaidItemDto item, PlaidClientCredentials credentials, string? publicToken, CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(publicToken) &&
        (await _client.ExchangePublicTokenAsync(credentials, publicToken, ct).ConfigureAwait(false)).ItemId == item.ItemId;

    private async Task<bool> SharesMappedAccountsAsync(PlaidScopedAccess? access, PlaidItemDto item, PlaidClientCredentials credentials,
        string token, CancellationToken ct)
    {
        var mapped = access is not null ? access.Binding.Accounts.Keys
            : (await _repository.ListAccountsAsync(item.ItemId, ct).ConfigureAwait(false))
                .Where(static account => account.MeridianAccountId.HasValue).Select(static account => account.PlaidAccountId);
        var shared = await _client.GetSharedAccountIdsAsync(credentials, token, item.ItemId, ct).ConfigureAwait(false);
        return !mapped.Except(shared, StringComparer.Ordinal).Any();
    }

    private async Task<(PlaidScopedAccess? Access, PlaidItemDto Item, PlaidClientCredentials Credentials, string Token)> ResolveRenewalAsync(
        string itemId, CancellationToken ct)
    {
        if (_scopes?.Governed == true)
        {
            var access = await _scopes.ResolveAsync(itemId, false, ct).ConfigureAwait(false);
            var governed = await _repository.GetItemAsync(access.Binding.ItemId, ct).ConfigureAwait(false) ?? throw PlaidSyncScopeResolver.Denied();
            return (access, governed, access.Credentials, access.RenewalToken(governed));
        }

        var item = await _repository.GetItemAsync(itemId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("This bank is not linked.");
        if (item.FinancialOwnerKey is not null)
            throw new InvalidOperationException("Governed bank access requires its configured connection.");
        var credentials = await ResolveCredentialsAsync(ct).ConfigureAwait(false);
        if (item.Environment != credentials.Environment)
            throw new InvalidOperationException("This bank was linked in a different Plaid environment.");
        return (null, item, credentials, await ResolveAccessTokenAsync(item, ct).ConfigureAwait(false));
    }
}
