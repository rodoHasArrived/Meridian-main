using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class ExecutionEndpoints
{
    private static readonly object AuthorizedBrokerageAccountKey = new();

    internal static async Task<IReadOnlyList<OrderState>> ReadVisibleOrdersAsync(
        HttpContext context, IReadOnlyList<OrderState> orders)
    {
        // Pending orders can lack a broker identifier until the gateway acknowledges them.
        // Keep the exact account authorized by the filter even if the observation changes.
        if (context.Items[AuthorizedBrokerageAccountKey] is Guid owner)
            orders = orders.Where(order => order.FundAccountId == owner).ToArray();

        var accounts = orders.Select(order => order.FundAccountId).OfType<Guid>()
            .Where(id => id != Guid.Empty).Distinct().ToArray();
        var allowed = await EndpointAuthorization.AuthorizeScopedManyAsync(context, UserPermission.ViewTrades,
            AccessScopeKindDto.Account, accounts, context.RequestAborted).ConfigureAwait(false);
        var brokerAccess = new Dictionary<Guid, bool>();
        var visible = new List<OrderState>();
        foreach (var order in orders)
        {
            var broker = !string.IsNullOrWhiteSpace(order.BrokerAccountId);
            if (order.FundAccountId is not { } account)
            {
                // Only legacy paper orders can lack an owning account.
                if (!broker && !order.IntentId.HasValue)
                    visible.Add(order);
                continue;
            }
            if (!allowed.Contains(account))
                continue;
            if (broker)
            {
                if (!brokerAccess.TryGetValue(account, out var granted))
                    brokerAccess[account] = granted = await FundAccountEndpoints
                        .CanAccessFundAccountBrokerageSyncAsync(account, context).ConfigureAwait(false);
                if (!granted)
                    continue;
            }
            visible.Add(order);
        }
        return visible;
    }
}
