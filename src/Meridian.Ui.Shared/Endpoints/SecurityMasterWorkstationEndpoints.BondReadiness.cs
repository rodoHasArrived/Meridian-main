using System.Globalization;
using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class SecurityMasterWorkstationEndpoints
{
    // A separate passport read keeps historical calculation checks out of class coverage and
    // avoids running either financial model when an operator simply opens an instrument.
    internal static void MapBondReadiness(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
        => group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterBondReadiness), async (
            Guid securityId, string? asOf, string? knownAt, string? fundProfileId, HttpContext context,
            [FromServices] ISecurityMasterOperationalReadinessService? readiness) =>
        {
            var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            if (securityId == Guid.Empty || !TryReadUtc(asOf, out var economicDate)
                || !TryReadUtc(knownAt, out var cutoff) || cutoff > now || economicDate == DateTimeOffset.MaxValue)
                return Results.BadRequest(new { error = "Supply a security and UTC timestamps. The knowledge cutoff cannot be in the future." });
            if (readiness is null)
                return WorkbenchServiceUnavailable();

            // No arbitrary account parameter and no fallback from an unverified fund to a global quote.
            var ct = context.RequestAborted;
            if (fundProfileId is not null)
            {
                var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var registry = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
                if (registry is null || !TenantReadPredicate.IsResolvedTenant(fundProfileId))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var fund = fundProfileId.Trim();
                var owner = await registry.ResolveAsync(fund, ct).ConfigureAwait(false);
                if (owner is null || !string.Equals(owner.FundProfileId, fund, StringComparison.OrdinalIgnoreCase)
                    || !owner.IsHeldBy(tenant.TenantId) || !string.Equals(owner.CompanyId, tenant.CompanyId, StringComparison.OrdinalIgnoreCase)
                    || !await registry.IsAccessibleAsync(fund, tenant.TenantId!, tenant.CompanyId, ct).ConfigureAwait(false))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                fundProfileId = owner.FundProfileId;
            }

            var result = await readiness.GetBondReadinessAsync(securityId, economicDate, cutoff, fundProfileId, ct).ConfigureAwait(false);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetSecurityMasterBondReadiness")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .RequireAuthenticatedSession()
        .RequireWorkstationTenantCompanyScope()
        .Produces<SecurityBondReadinessDto>()
        .Produces(400).Produces(401).Produces(403).Produces(503);

    private static bool TryReadUtc(string? input, out DateTimeOffset value)
        => DateTimeOffset.TryParseExact(input, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value)
            && value != default && value.Offset == TimeSpan.Zero;
}
