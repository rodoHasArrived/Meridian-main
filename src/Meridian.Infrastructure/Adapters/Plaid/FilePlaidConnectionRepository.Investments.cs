using Meridian.Contracts.Plaid;

namespace Meridian.Infrastructure.Adapters.Plaid;

public sealed partial class FilePlaidConnectionRepository : IPlaidInvestmentRepository
{
    public async Task<PlaidInvestmentCapture?> GetInvestmentCaptureAsync(string itemId, CancellationToken ct)
    {
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        var item = RequireItem(state, itemId);
        if (!state.Investments.TryGetValue(itemId, out var capture))
            return null;
        if (item.InvestmentBindingKey != capture.BindingKey || item.Status != PlaidItemStatusDto.InvestmentOnly ||
            capture.Source.ItemId != itemId)
            throw new InvalidDataException("The retained investment observation is inconsistent.");
        return item.ConsentExpiresAt <= DateTimeOffset.UtcNow || capture.Source.ConsentExpiresAt <= DateTimeOffset.UtcNow
            ? null : capture;
    }

    public Task SaveInvestmentCaptureAsync(PlaidItemDto prior, PlaidInvestmentCapture capture, CancellationToken ct)
        => MutateStateAsync(state =>
        {
            var item = RequireItem(state, prior.ItemId);
            var source = capture.Source;
            var now = DateTimeOffset.UtcNow;
            var first = item.Status == PlaidItemStatusDto.PendingMapping && item.InvestmentBindingKey is null &&
                item.PendingExternalAccountId is not null;
            if (item != prior || state.Removals.ContainsKey(item.ItemId) || item.FinancialOwnerKey is null ||
                (!first && (item.Status != PlaidItemStatusDto.InvestmentOnly || item.InvestmentBindingKey != capture.BindingKey)) ||
                string.IsNullOrWhiteSpace(capture.BindingKey) || string.IsNullOrWhiteSpace(capture.ApprovedBy) ||
                source.ItemId != item.ItemId || item.ConsentExpiresAt <= now || source.ConsentExpiresAt <= now ||
                capture.FundAccountId == Guid.Empty || capture.EntityId == Guid.Empty ||
                state.Accounts.Values.Where(a => a.ItemId == item.ItemId).ToArray() is not [var account] ||
                account.Type != "investment" || account.PlaidAccountId != source.PlaidAccountId ||
                (first ? account.MeridianAccountId.HasValue || account.EntityId.HasValue :
                    account.MeridianAccountId != capture.FundAccountId || account.EntityId != capture.EntityId) ||
                state.Accounts.Values.Any(a => a.ItemId != item.ItemId && a.MeridianAccountId == capture.FundAccountId))
                throw new UnauthorizedAccessException("The investment mapping is unavailable.");

            state.Items[item.ItemId] = item with
            {
                Status = PlaidItemStatusDto.InvestmentOnly,
                PendingExternalAccountId = null,
                InvestmentBindingKey = capture.BindingKey,
                InvestmentRevision = Guid.NewGuid(),
                ConsentExpiresAt = item.ConsentExpiresAt is null || source.ConsentExpiresAt < item.ConsentExpiresAt
                    ? source.ConsentExpiresAt : item.ConsentExpiresAt
            };
            StoreAccounts(state, item.ItemId, [account with { MeridianAccountId = capture.FundAccountId, EntityId = capture.EntityId }]);
            state.Investments[item.ItemId] = capture;
        }, ct);

    public Task ForgetInvestmentCaptureAsync(PlaidItemDto prior, string connectionAccountId, CancellationToken ct)
        => MutateStateAsync(state =>
        {
            var item = RequireItem(state, prior.ItemId);
            if (item != prior || item.InvestmentBindingKey is null || string.IsNullOrWhiteSpace(connectionAccountId) ||
                state.Removals.ContainsKey(item.ItemId) ||
                state.Accounts.Values.Where(a => a.ItemId == item.ItemId).ToArray() is not [var account])
                throw new UnauthorizedAccessException("The investment mapping is unavailable.");
            state.Investments.Remove(item.ItemId);
            StoreAccounts(state, item.ItemId, [account with { MeridianAccountId = null, EntityId = null }]);
            state.Items[item.ItemId] = item with
            {
                Status = item.Status == PlaidItemStatusDto.InvestmentOnly ? PlaidItemStatusDto.PendingMapping : item.Status,
                InvestmentBindingKey = null,
                InvestmentRevision = null,
                PendingExternalAccountId = connectionAccountId
            };
        }, ct);
}
