using Meridian.Risk.Scenarios;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Adapts the Margin Control Center read to <see cref="IMarginStressBaselineSource"/>, so a stress
/// run starts from exactly the account snapshots the margin screen shows and the same scoping.
/// </summary>
public sealed class MarginControlStressBaselineSource(MarginControlCenterReadService marginControl) : IMarginStressBaselineSource
{
    public async Task<IReadOnlyList<MarginStressSourceAccount>> ReadAccountsAsync(
        Func<MarginStressRunOwner, bool>? isVisible,
        CancellationToken ct = default)
    {
        // Record every evidence owner that contributed a visible snapshot, so a retained run can
        // later be shown only to callers who may see all of the evidence it was built from.
        var owners = new Dictionary<string, List<MarginStressRunOwner>>(StringComparer.OrdinalIgnoreCase);
        var center = await marginControl.GetAsync(owner =>
        {
            var runOwner = new MarginStressRunOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId);
            var visible = isVisible?.Invoke(runOwner) ?? true;
            if (visible)
            {
                var key = $"{owner.ProviderId}\u001f{owner.AccountId}";
                if (!owners.TryGetValue(key, out var list))
                    owners[key] = list = [];
                if (!list.Contains(runOwner))
                    list.Add(runOwner);
            }

            return visible;
        }, ct).ConfigureAwait(false);

        return center.Accounts
            .Select(account => new MarginStressSourceAccount(
                account,
                owners.TryGetValue($"{account.ProviderId}\u001f{account.AccountId}", out var found)
                    ? found
                    : [new MarginStressRunOwner(null, account.ProviderId, account.AccountId)]))
            .ToArray();
    }
}
