using System.Collections.Immutable;
using Meridian.Contracts.Tenancy;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Services;

internal sealed record SecurityWorkspaceSelection(
    WorkspaceReadContext Context, Guid SecurityId, IReadOnlyList<StrategyRunEntry> Runs);

/// <summary>
/// Resolves identity before any await and verifies ownership before reading the visible run
/// store. One materialized set supplies both downstream exposure and open lots.
/// </summary>
internal sealed class SecurityWorkspaceSelectionReader(
    IStrategyRepository strategyRepository,
    IFundProfileTenancyRegistry? tenancyRegistry,
    IHttpContextAccessor? httpContextAccessor)
{
    public async Task<SecurityWorkspaceSelection> CaptureAsync(
        Guid securityId, string? requestedFund, DateTimeOffset asOfUtc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tenant = httpContextAccessor?.HttpContext is { } http
            ? HttpContextWorkstationTenantContextAccessor.Resolve(http)
            : null;
        var fund = requestedFund?.Trim();
        if (string.IsNullOrEmpty(fund) || !await CanReadAsync(tenant, fund, ct).ConfigureAwait(false))
            fund = null;

        var context = new WorkspaceReadContext(tenant?.TenantId, tenant?.CompanyId, fund, asOfUtc);
        var runs = fund is null ? [] : await LoadFundRunsAsync(context, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new SecurityWorkspaceSelection(context, securityId, runs);
    }

    private async Task<IReadOnlyList<StrategyRunEntry>> LoadFundRunsAsync(
        WorkspaceReadContext context, CancellationToken ct)
    {
        var visible = await strategyRepository.QueryVisibleRunsAsync(
            new StrategyRunRepositoryQuery(Limit: 0), context.RunScope, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return visible
            .Where(run => string.Equals(run.FundProfileId, context.FundProfileId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static run => run.StartedAt)
            .ThenBy(static run => run.RunId, StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
    }

    /// <summary>
    /// A deployment without a tenancy registry retains its single-deployment scope. Once a
    /// registry is configured, absent caller identity and indeterminate ownership withhold data.
    /// </summary>
    private async Task<bool> CanReadAsync(WorkstationTenantContext? tenant, string fundProfileId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (tenancyRegistry is null)
        {
            return true;
        }

        if (tenant is not { HasTenantScope: true })
        {
            return false;
        }

        try
        {
            // IsAccessibleAsync alone also allows unbound funds. Never infer zero exposure
            // from an unknown fund and never claim an owner as a side effect of a read.
            var fund = fundProfileId.Trim();
            var owner = await tenancyRegistry.ResolveAsync(fund, ct).ConfigureAwait(false);
            return owner is not null
                && string.Equals(owner.FundProfileId, fund, StringComparison.OrdinalIgnoreCase)
                && owner.IsHeldBy(tenant.TenantId)
                && (string.IsNullOrWhiteSpace(owner.CompanyId)
                    || string.Equals(owner.CompanyId.Trim(), tenant.CompanyId?.Trim(), StringComparison.OrdinalIgnoreCase))
                && await tenancyRegistry.IsAccessibleAsync(fund, tenant.TenantId!, tenant.CompanyId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}
