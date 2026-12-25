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
        }, ct).ConfigureAwait(false);
    }

    public async Task<PlaidItemDto> RestoreItemAccessAsync(string itemId, CancellationToken ct = default)
    {
        // Authorize before taking the lease, then read the item again once no sync or relink can change it.
        await ResolveRenewalAsync(itemId, ct).ConfigureAwait(false);
        await using var lease = await _repository.AcquireItemSyncLeaseAsync(itemId, ct).ConfigureAwait(false);
        var (access, item, credentials, token) = await ResolveRenewalAsync(itemId, ct).ConfigureAwait(false);

        var state = await _client.GetItemAccessAsync(credentials, token, item.ItemId, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var wasEnding = item.Status == PlaidItemStatusDto.RequiresUpdate && item.LastWebhookCode is "PENDING_EXPIRATION" or "PENDING_DISCONNECT";
        if (state.ErrorCode is not null || state.ConsentExpiresAt <= (wasEnding ? now + EndingNotice : now))
            throw new InvalidOperationException("The bank has not renewed access yet. Finish signing in at the bank, then check again.");

        using (access is null ? null : await _scopes!.RecheckAsync(access, false, ct).ConfigureAwait(false))
            await _repository.RestoreItemAccessAsync(item.ItemId, state.ConsentExpiresAt, ct).ConfigureAwait(false);
        return await _repository.GetItemAsync(item.ItemId, ct).ConfigureAwait(false) ?? item;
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
