using Meridian.Contracts.Workstation;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    /// <summary>
    /// The account states linked brokers last reported, limited to the accounts the caller may see.
    /// Retained sync views only; no broker is contacted.
    /// </summary>
    internal static async Task<IReadOnlyList<BrokerReportedAccountStateDto>> ReadVisibleBrokerReportsAsync(
        HttpContext context, CancellationToken ct)
    {
        if (!HasBrokerageSyncAccess(context) || ResolveBrokerageSyncService(context) is not { } sync)
            return [];

        return await sync.GetReportedAccountStatesAsync(
            (fundAccountIds, token) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, token), ct)
            .ConfigureAwait(false);
    }
}
