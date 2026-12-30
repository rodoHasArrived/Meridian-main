using System.Globalization;
using System.Text.Json;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    private static void MapStatementTieOut(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        var route = UiApiRoutes.FundAccountStatementTieOut["/api/fund-accounts".Length..];
        group.MapGet(route, (Guid accountId, HttpContext context) =>
        {
            DateOnly? date = null;
            if (context.Request.Query.TryGetValue("date", out var text))
            {
                if (!DateOnly.TryParseExact(text.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    return Task.FromResult(Results.Problem("date must be in the form yyyy-MM-dd.", statusCode: StatusCodes.Status400BadRequest));
                date = parsed;
            }

            return StatementTieOutAsync(accountId, date, record: false, context, jsonOptions);
        })
        .WithName("GetStatementTieOut").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .WithDescription("Compares the account with its accepted statement for one date (yyyy-MM-dd; the latest accepted statement when omitted). Retained records only; nothing is recorded and no broker is contacted.")
        .Produces<StatementTieOutDto>().Produces(400).Produces(403).Produces(404).Produces(409).Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(route, (Guid accountId, StatementTieOutCommand command, HttpContext context) =>
            StatementTieOutAsync(accountId, command.StatementDate, record: true, context, jsonOptions))
        .WithName("RecordStatementTieOut").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .WithDescription("Records the comparison for one statement date. Each difference stays an open break until a later check of the same date agrees.")
        .Produces<StatementTieOutDto>().Produces(400).Produces(403).Produces(404).Produces(409).Produces(501)
        .RequireWorkstationTenantCompanyScope();
    }

    private static async Task<IResult> StatementTieOutAsync(
        Guid accountId, DateOnly? date, bool record, HttpContext context, JsonSerializerOptions jsonOptions)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false) is { } refusal)
            return refusal;
        // The comparison shows synced balances and positions, so it needs the same access as reading them.
        if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
            return EndpointHelpers.Forbidden();
        if (context.RequestServices.GetService<StatementTieOutService>() is not { } service)
            return ServiceUnavailable();

        var canRecord = EndpointAuthorization.TryResolveActor(context, out var actor) && !EndpointAuthorization.IsNonSessionPrincipal(context);
        if (record && !canRecord)
            return EndpointHelpers.Forbidden();

        try
        {
            var result = record
                ? await service.RecordAsync(accountId, date!.Value, actor!, context.RequestAborted).ConfigureAwait(false)
                : await service.ReviewAsync(accountId, date, context.RequestAborted).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result with { CanRecord = canRecord }, jsonOptions);
        }
        catch (ArgumentOutOfRangeException)
        {
            return Results.Problem("The statement date cannot be in the future.", statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or NotSupportedException or InvalidOperationException)
        {
            // Do not expose storage paths or external account identifiers.
            return Results.Problem("The retained statement or account records could not be read. Reload before trying again.", statusCode: StatusCodes.Status409Conflict);
        }
    }
}
