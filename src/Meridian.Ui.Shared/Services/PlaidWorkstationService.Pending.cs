using Meridian.Application.Integrations;
using Meridian.Contracts.Plaid;

namespace Meridian.Ui.Shared.Services;

public sealed partial class PlaidWorkstationService
{
    private IPlaidPendingLinkRepository PendingStore()
    {
        if (_scopes is not { Governed: true, CanManageLinks: true } || _repository is not IPlaidPendingLinkRepository store)
            throw PlaidSyncScopeResolver.Denied();
        return store;
    }

    public async Task<PlaidPendingLinks> ListPendingAsync(CancellationToken ct)
    {
        var store = PendingStore();
        var pending = new List<PlaidPendingLink>();
        var items = await _repository.ListItemsAsync(ct).ConfigureAwait(false);
        foreach (var item in items.Where(i => i.PendingExternalAccountId is not null))
        {
            try
            {
                using var access = await _scopes!.RequirePendingAsync(item, ct).ConfigureAwait(false);
                var linked = await _repository.ListAccountsAsync(item.ItemId, ct).ConfigureAwait(false);
                if (linked.Any(a => a.ItemId != item.ItemId || a.MeridianAccountId.HasValue || a.EntityId.HasValue))
                    continue;
                var accounts = linked.Select(a =>
                {
                    var mapped = access.Mapping?.Accounts.SingleOrDefault(b => b.ExternalAccountId == a.PlaidAccountId);
                    return new PlaidPendingAccount(a.PlaidAccountId, a.Name, MaskOnly(a.Mask), a.Type,
                        mapped?.AccountId, mapped is null ? null : access.Mapping!.AccountNames.GetValueOrDefault(mapped.AccountId));
                }).ToArray();
                var hasToken = !string.IsNullOrWhiteSpace(access.Link.Read.Get(item.AccessTokenKey));
                pending.Add(new(item.ItemId, access.Link.Target.ConnectionId, item.InstitutionName,
                    item.StatusName, item.LinkedAt, accounts,
                    CanApprove: hasToken && item.Status == PlaidItemStatusDto.PendingMapping && _syncStore is not null &&
                        accounts.Length > 0 && accounts.Length == access.Mapping?.Accounts.Count &&
                        accounts.All(a => a.TargetId.HasValue && string.Equals(a.Type, "depository", StringComparison.OrdinalIgnoreCase)),
                    CanRecover: (hasToken && item.Status == PlaidItemStatusDto.ExchangeIncomplete) ||
                        item.Status == PlaidItemStatusDto.RemovedAtProvider || _scopes.ConfirmedRemoval(access, item) is not null,
                    CanRemove: hasToken && _client is IPlaidItemRemovalClient &&
                        item.Status is not (PlaidItemStatusDto.RemovalUncertain or PlaidItemStatusDto.RemovedAtProvider),
                    MappingVersion: access.Mapping?.Version));
            }
            catch (UnauthorizedAccessException) { }
        }
        return new(pending.OrderByDescending(p => p.LinkedAt).ToArray(),
            await _scopes!.UnresolvedAsync(store, ct).ConfigureAwait(false));
    }

    public async Task<PlaidPendingActionResult> RecoverPendingAsync(string itemId, CancellationToken ct)
    {
        var store = PendingStore();
        await using var lease = await _repository.AcquireItemSyncLeaseAsync(itemId, ct).ConfigureAwait(false);
        var item = await _repository.GetItemAsync(itemId, ct).ConfigureAwait(false) ?? throw PlaidSyncScopeResolver.Denied();
        using var access = await _scopes!.RequirePendingAsync(item, ct).ConfigureAwait(false);
        if (_scopes.ConfirmedRemoval(access, item) is { } confirmation)
        {
            await store.ConfirmPriorRemovalAsync(item, confirmation, access.Link.Actor, ct).ConfigureAwait(false);
            return await FinishRemovalAsync(store, access, item, ct).ConfigureAwait(false);
        }
        if (item.Status == PlaidItemStatusDto.RemovedAtProvider)
            return await FinishRemovalAsync(store, access, item, ct).ConfigureAwait(false);
        if (item.Status != PlaidItemStatusDto.ExchangeIncomplete || access.Link.Read.Get(item.AccessTokenKey) is not { Length: > 0 } token)
            throw new InvalidOperationException("This exchange requires provider review.");

        var state = await _client.GetItemAccessAsync(access.Link.Credentials, token, itemId, ct).ConfigureAwait(false);
        if (state.ErrorCode is not null || state.ConsentExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Plaid access requires review.");
        var shared = await _client.GetSharedAccountIdsAsync(access.Link.Credentials, token, itemId, ct).ConfigureAwait(false);
        var accounts = await _repository.ListAccountsAsync(itemId, ct).ConfigureAwait(false);
        if (accounts.Count == 0 || shared.Count != accounts.Count || shared.Distinct(StringComparer.Ordinal).Count() != shared.Count ||
            !shared.ToHashSet(StringComparer.Ordinal).SetEquals(accounts.Select(a => a.PlaidAccountId)))
            throw new InvalidOperationException("Plaid returned a different account selection.");
        await _scopes.RecheckPendingAsync(access, ct).ConfigureAwait(false);
        await store.RestorePendingAsync(item, state.ConsentExpiresAt, ct).ConfigureAwait(false);
        return new(itemId, nameof(PlaidItemStatusDto.PendingMapping));
    }

    public async Task<PlaidPendingActionResult> RemovePendingAsync(string itemId, PlaidPendingRemovalRequest confirmation, CancellationToken ct)
    {
        var store = PendingStore();
        await using var lease = await _repository.AcquireItemSyncLeaseAsync(itemId, ct).ConfigureAwait(false);
        var item = await _repository.GetItemAsync(itemId, ct).ConfigureAwait(false) ?? throw PlaidSyncScopeResolver.Denied();
        using var access = await _scopes!.RequirePendingAsync(item, ct).ConfigureAwait(false);
        if (_client is not IPlaidItemRemovalClient remover ||
            confirmation.ConfirmItemId != itemId || confirmation.LinkedAt != item.LinkedAt ||
            item.Status is PlaidItemStatusDto.RemovalUncertain or PlaidItemStatusDto.RemovedAtProvider ||
            access.Link.Read.Get(item.AccessTokenKey) is not { Length: > 0 } token)
            throw new InvalidOperationException("Confirm the original pending item. Never retry an uncertain removal.");
        // Confirm that the token actually addresses this item before the irreversible operation.
        _ = await _client.GetItemAccessAsync(access.Link.Credentials, token, itemId, ct).ConfigureAwait(false);
        await _scopes.RecheckPendingAsync(access, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await store.BeginRemovalAsync(item, access.Link.Actor, ct).ConfigureAwait(false);
        // The removal intent is durable. A closed browser must not cancel the only send.
        // A provider timeout still leaves an uncertain result that must never be retried.
        using var completion = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var receipt = await remover.RemoveItemAsync(access.Link.Credentials, token, completion.Token).ConfigureAwait(false);
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await store.RecordRemovalAsync(item, receipt, cleanup.Token).ConfigureAwait(false);
        return await FinishRemovalAsync(store, access, item, cleanup.Token).ConfigureAwait(false);
    }

    private async Task<PlaidPendingActionResult> FinishRemovalAsync(IPlaidPendingLinkRepository store,
        PendingItemAccess access, PlaidItemDto item, CancellationToken ct)
    {
        await _scopes!.ClearRemovedTokenAsync(access, item, ct).ConfigureAwait(false);
        await store.CompleteRemovalAsync(item, ct).ConfigureAwait(false);
        return new(item.ItemId, "Removed");
    }
}
