using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Financing;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    /// <summary>
    /// Provider-reported financing charges across the caller's external accounts. Read-only, and
    /// scoped exactly as the margin control read is: evidence is visible only for a fund account
    /// the caller's tenant and company own.
    /// </summary>
    private static void MapFinancingCostEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationFinancingCosts), async (
            HttpContext context,
            [FromQuery] string? from,
            [FromQuery] string? to,
            [FromQuery] bool? includeEvents,
            [FromServices] FinancingCostReadService? financingCosts) =>
        {
            if (financingCosts is null)
                return StatementConnectorsNotRegistered();

            if (!TryParseFinancingDate(from, out var fromDate) || !TryParseFinancingDate(to, out var toDate))
                return Results.BadRequest(new { error = "Dates must be written as yyyy-MM-dd." });
            if (fromDate.HasValue && toDate.HasValue && fromDate.Value > toDate.Value)
                return Results.BadRequest(new { error = "The start date must not be after the end date." });

            var visibleAccounts = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            if (visibleAccounts is null)
                return EndpointHelpers.Forbidden();

            var result = await financingCosts.GetAsync(
                includeEvents == true,
                fromDate,
                toDate,
                owner => IsMarginEvidenceVisible(
                    visibleAccounts,
                    new MarginEvidenceOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId)),
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetFinancingCosts").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<FinancingCostCenterDto>(200)
        .Produces(400)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();
    }

    /// <summary>An absent date is no bound; a present one must be an ISO calendar date.</summary>
    private static bool TryParseFinancingDate(string? text, out DateOnly? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (!DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        date = parsed;
        return true;
    }
}
