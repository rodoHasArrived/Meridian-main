using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

/// <summary>The caller and fund selection captured at the start of one read.</summary>
internal sealed record WorkspaceReadContext(
    string? TenantId, string? CompanyId, string? FundProfileId, DateTimeOffset AsOfUtc)
{
    public StrategyRunReadScope RunScope => new(TenantId, CompanyId);
}
