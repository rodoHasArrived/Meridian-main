using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.DataIntegration.Credentials;

namespace Meridian.Ui.Shared.Services;

public sealed partial class PlaidWorkstationService
{
    private async Task<(PlaidClientCredentials Credentials, PlaidLinkAccess? Pending, PlaidScopedAccess? Bound)>
        ResolveLinkAsync(string? connectionId, Guid? accountId, bool institutionSearch, CancellationToken ct)
    {
        if (_scopes is not null)
        {
            var pending = await _scopes.ForNewLinkAsync(connectionId, accountId, ct).ConfigureAwait(false);
            if (pending is not null)
                return (pending.Credentials, pending, null);
            // Search previously reported the missing tenant-aware runtime on an owned host
            // without bindings. Preserve that diagnostic without trying provider-wide credentials.
            if (institutionSearch && _scopes.Bindings.Count == 0 && _scopes.Governed)
                throw new ProviderCredentialOwnershipRequiredException();
            var bound = await _scopes.ForLinkAsync(accountId, ct).ConfigureAwait(false);
            if (bound is not null)
            {
                var item = await _repository.GetItemAsync(bound.Binding.ItemId, ct).ConfigureAwait(false);
                if (item?.PendingExternalAccountId is not null || item?.InvestmentBindingKey is not null)
                    throw PlaidSyncScopeResolver.Denied();
                return (bound.Credentials, null, bound);
            }
        }
        if (connectionId is not null)
            throw PlaidSyncScopeResolver.Denied();
        return (await ResolveCredentialsAsync(ct).ConfigureAwait(false), null, null);
    }

    /// <summary>Apply only the mapping the host has reviewed. No request-supplied account or entity is trusted.</summary>
    public Task<PlaidItemDto> ApproveMappingAsync(string itemId, CancellationToken ct = default) =>
        ApproveReviewedMappingAsync(itemId, null, ct);

    public async Task<PlaidItemDto> ApproveReviewedMappingAsync(string itemId, string? mappingVersion, CancellationToken ct)
    {
        if (_scopes is null || _syncStore is null)
            throw PlaidSyncScopeResolver.Denied();

        var access = await _scopes.ResolveAsync(itemId, false, ct).ConfigureAwait(false);
        if (mappingVersion is not null && mappingVersion != access.Version)
            throw new InvalidOperationException("Account mapping changed. Refresh the review.");
        if (!await _scopes.CanManageAsync(access, ct).ConfigureAwait(false))
            throw PlaidSyncScopeResolver.Denied();
        await using var lease = await _repository.AcquireItemSyncLeaseAsync(itemId, ct).ConfigureAwait(false);
        var item = await _repository.GetItemAsync(itemId, ct).ConfigureAwait(false);
        if (item is null || item.Status != PlaidItemStatusDto.PendingMapping ||
            item.FinancialOwnerKey != access.Binding.Scope.Key || item.PendingExternalAccountId != access.Binding.ExternalAccountId ||
            !_scopes.CanManageLinks)
            throw PlaidSyncScopeResolver.Denied();

        var linked = item with { PendingExternalAccountId = null, Status = PlaidItemStatusDto.Linked };
        var token = access.AccessToken(linked);
        var accounts = await _repository.ListAccountsAsync(itemId, ct).ConfigureAwait(false);
        if (accounts.Count != access.Accounts.Count ||
            accounts.Select(a => a.PlaidAccountId).Distinct(StringComparer.Ordinal).Count() != accounts.Count)
            throw PlaidSyncScopeResolver.Denied();
        var mapped = accounts.Select(a =>
        {
            var target = access.Accounts.SingleOrDefault(t => t.ExternalAccountId == a.PlaidAccountId);
            if (a.ItemId != itemId || !string.Equals(a.Type, "depository", StringComparison.OrdinalIgnoreCase) ||
                a.MeridianAccountId.HasValue || a.EntityId.HasValue || target is null)
                throw PlaidSyncScopeResolver.Denied();
            return a with { MeridianAccountId = target.AccountId, EntityId = target.EntityId };
        }).ToArray();
        await _syncStore.VerifyAccountsAsync(new FinancialSyncRequest(access.Binding.Scope, Guid.NewGuid(),
            access.Actor, access.Version, access.Version, access.Accounts), ct).ConfigureAwait(false);

        if (_client is not IPlaidBankAccountVerifier verifier)
            throw PlaidSyncScopeResolver.Denied();
        var verification = await verifier.VerifyDepositsAsync(access.Credentials, token, itemId,
            accounts.Select(a => a.PlaidAccountId).ToHashSet(StringComparer.Ordinal), ct).ConfigureAwait(false);
        if (verification is not { Matches: true })
            throw PlaidSyncScopeResolver.Denied();
        if (verification.ConsentExpiresAt is { } expires && (linked.ConsentExpiresAt is null || expires < linked.ConsentExpiresAt))
            linked = linked with { ConsentExpiresAt = expires };
        _ = access.AccessToken(linked);
        using var authority = await _scopes.RecheckAsync(access, false, ct).ConfigureAwait(false);
        if (!_scopes.CanManageLinks || !await _scopes.CanManageAsync(access, ct).ConfigureAwait(false))
            throw PlaidSyncScopeResolver.Denied();
        await _repository.UpsertItemAsync(linked, mapped, ct).ConfigureAwait(false);
        return linked;
    }
}
