using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

/// <summary>Reading or reviewing a fund must never claim ownership of it.</summary>
public static class SecurityMasterReviewOwnership
{
    public static async Task<bool> AllowsAsync(IFundProfileTenancyRegistry? registry,
        SecurityMasterImpactScope? scope, string fund, CancellationToken ct)
    {
        if (registry is null || scope is null || string.IsNullOrWhiteSpace(scope.TenantId) || string.IsNullOrWhiteSpace(fund))
            return false;
        var owner = await registry.ResolveAsync(fund, ct).ConfigureAwait(false);
        return Matches(scope, fund, owner);
    }

    public static bool Matches(SecurityMasterImpactScope scope, string fund, FundProfileOwnership? owner)
        => owner is not null && owner.IsHeldBy(scope.TenantId)
            && string.Equals(owner.FundProfileId.Trim(), fund.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(owner.CompanyId?.Trim(), scope.CompanyId?.Trim(), StringComparison.OrdinalIgnoreCase);
}
