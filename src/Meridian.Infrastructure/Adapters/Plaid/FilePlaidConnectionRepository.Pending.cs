using Meridian.Contracts.Plaid;

namespace Meridian.Infrastructure.Adapters.Plaid;

public sealed partial class FilePlaidConnectionRepository : IPlaidPendingLinkRepository
{
    // A receipt survives local cleanup. An interrupted vendor request is never automatically repeated.
    private sealed record RemovalRecord(string OwnerKey, string Actor, DateTimeOffset RequestedAt,
        string? RequestId = null, DateTimeOffset? ConfirmedAt = null, DateTimeOffset? CompletedAt = null,
        PlaidConfirmedRemoval? HostEvidence = null, string? ReconciledBy = null);

    public async Task<IReadOnlyList<PlaidUnresolvedExchange>> UnresolvedAsync(string tenant, string company,
        IReadOnlySet<string> connections, CancellationToken ct)
    {
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        return state.UnresolvedLinkAttempts.Where(p => p.Value.TenantId == tenant && p.Value.CompanyId == company &&
                connections.Contains(p.Value.ConnectionId))
            .Select(p => new PlaidUnresolvedExchange(p.Key, p.Value.ConnectionId, p.Value.StartedAt))
            .OrderByDescending(p => p.StartedAt).ToArray();
    }

    private static PlaidItemDto RequirePending(PlaidRepositoryState state, PlaidItemDto item)
    {
        if (!state.Items.TryGetValue(item.ItemId, out var current) ||
            current.FinancialOwnerKey is null || current.PendingExternalAccountId is null ||
            current.FinancialOwnerKey != item.FinancialOwnerKey ||
            current.PendingExternalAccountId != item.PendingExternalAccountId ||
            current.AccessTokenKey != BuildAccessTokenKey(item.ItemId) || current.LinkedAt != item.LinkedAt ||
            current.Environment != item.Environment || current.Status == PlaidItemStatusDto.Linked ||
            state.Accounts.Values.Any(a => a.ItemId == item.ItemId && (a.MeridianAccountId.HasValue || a.EntityId.HasValue)))
            throw new UnauthorizedAccessException();
        return current;
    }

    public Task BeginRemovalAsync(PlaidItemDto item, string actor, CancellationToken ct) =>
        MutateStateAsync(state =>
        {
            var current = RequirePending(state, item);
            if (current.Status != item.Status || string.IsNullOrWhiteSpace(actor) ||
                current.Status is PlaidItemStatusDto.RemovalUncertain or PlaidItemStatusDto.RemovedAtProvider ||
                !state.Removals.TryAdd(item.ItemId, new(current.FinancialOwnerKey!, actor, DateTimeOffset.UtcNow)))
                throw new InvalidOperationException("A removal may already be in progress.");
            state.Items[item.ItemId] = current with { Status = PlaidItemStatusDto.RemovalUncertain };
        }, ct);

    public Task RecordRemovalAsync(PlaidItemDto item, string requestId, CancellationToken ct) =>
        MutateStateAsync(state =>
        {
            var current = RequirePending(state, item);
            if (current.Status != PlaidItemStatusDto.RemovalUncertain || string.IsNullOrWhiteSpace(requestId) ||
                !state.Removals.TryGetValue(item.ItemId, out var removal) || removal.OwnerKey != current.FinancialOwnerKey)
                throw new InvalidOperationException("Cannot reconcile this removal confirmation.");
            state.Removals[item.ItemId] = removal with { RequestId = requestId, ConfirmedAt = DateTimeOffset.UtcNow };
            state.Items[item.ItemId] = current with { Status = PlaidItemStatusDto.RemovedAtProvider };
        }, ct);

    public Task ConfirmPriorRemovalAsync(PlaidItemDto item, PlaidConfirmedRemoval confirmation, string actor, CancellationToken ct) =>
        MutateStateAsync(state =>
        {
            var current = RequirePending(state, item);
            if (current.Status != PlaidItemStatusDto.RemovalUncertain || string.IsNullOrWhiteSpace(actor) ||
                confirmation.ItemId != current.ItemId || confirmation.LinkedAt != current.LinkedAt ||
                string.IsNullOrWhiteSpace(confirmation.ProviderReceipt) || string.IsNullOrWhiteSpace(confirmation.VerifiedBy) ||
                !state.Removals.TryGetValue(item.ItemId, out var removal) || removal.OwnerKey != current.FinancialOwnerKey ||
                confirmation.VerifiedAt < removal.RequestedAt || confirmation.VerifiedAt > DateTimeOffset.UtcNow ||
                state.Removals.Values.Any(r => r.RequestId == confirmation.ProviderReceipt))
                throw new InvalidOperationException("The host confirmation does not match this removal.");
            state.Removals[item.ItemId] = removal with
            {
                RequestId = confirmation.ProviderReceipt,
                ConfirmedAt = DateTimeOffset.UtcNow,
                HostEvidence = confirmation,
                ReconciledBy = actor
            };
            state.Items[item.ItemId] = current with { Status = PlaidItemStatusDto.RemovedAtProvider };
        }, ct);

    public Task CompleteRemovalAsync(PlaidItemDto item, CancellationToken ct) =>
        MutateStateAsync(state =>
        {
            var current = RequirePending(state, item);
            if (current.Status != PlaidItemStatusDto.RemovedAtProvider ||
                !state.Removals.TryGetValue(item.ItemId, out var removal) || removal.OwnerKey != current.FinancialOwnerKey ||
                removal.ConfirmedAt is null || string.IsNullOrWhiteSpace(removal.RequestId))
                throw new InvalidOperationException("Remote removal is unconfirmed.");
            state.Removals[item.ItemId] = removal with { CompletedAt = DateTimeOffset.UtcNow };
            foreach (var pair in state.Accounts.Where(p => p.Value.ItemId == item.ItemId).ToArray())
                state.Accounts.Remove(pair.Key);
            state.Items.Remove(item.ItemId);
        }, ct);

    public Task RestorePendingAsync(PlaidItemDto item, DateTimeOffset? consentExpiresAt, CancellationToken ct) =>
        MutateStateAsync(state =>
        {
            var current = RequirePending(state, item);
            if (current.Status != PlaidItemStatusDto.ExchangeIncomplete || state.Removals.ContainsKey(item.ItemId))
                throw new InvalidOperationException("This exchange cannot be recovered.");
            state.Items[item.ItemId] = current with
            {
                Status = PlaidItemStatusDto.PendingMapping,
                ConsentExpiresAt = consentExpiresAt
            };
        }, ct);
}
