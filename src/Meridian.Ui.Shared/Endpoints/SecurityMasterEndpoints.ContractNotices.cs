using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class SecurityMasterEndpoints
{
    /// <summary>
    /// Notice, last-trade, expiry, call, put and fixing dates in the next <c>days</c> (1-180, default 30),
    /// for every active security or for the positions of one account the caller may read.
    /// </summary>
    private static void MapContractNoticeEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(UiApiRoutes.SecurityMasterContractNotices, async (
            HttpContext context,
            [FromQuery] int? days,
            [FromQuery] Guid? accountId,
            [FromServices] ISecurityContractNoticeService service,
            CancellationToken ct) =>
        {
            var window = days ?? ISecurityContractNoticeService.DefaultDays;
            if (window is < 1 or > ISecurityContractNoticeService.MaxDays)
            {
                return Results.BadRequest(new { error = $"days must be between 1 and {ISecurityContractNoticeService.MaxDays}." });
            }

            if (accountId is { } account
                && !await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(account, context).ConfigureAwait(false))
            {
                return EndpointHelpers.Forbidden();
            }

            var asOf = DateOnly.FromDateTime(DateTime.UtcNow);
            var list = await service.ListAsync(asOf, window, accountId, ct).ConfigureAwait(false);
            return list is null
                ? Results.NotFound(new { error = "This account has no recorded position statement to limit the list by." })
                : Results.Json(list, jsonOptions);
        })
        .WithName("ListSecurityMasterContractNotices")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityContractNoticeListDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound);
    }
}
