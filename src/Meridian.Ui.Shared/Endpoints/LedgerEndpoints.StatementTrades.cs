using System.Text.Json;
using Meridian.Application.Accounting.StatementTrades;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    private static void MapStatementTradesEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerStatementTrades, (Guid ledgerBookId, Guid? accountId, Guid? periodId, OpenLotReliefMethod? saleMethod, HttpContext context)
                => StatementTradesAsync(context, jsonOptions, ledgerBookId, (service, tenant, company, actor)
                    => service.ReviewAsync(ledgerBookId, accountId, periodId, saleMethod, tenant, company, actor, context.RequestAborted), post: false))
            .WithName("ReviewLedgerStatementTrades")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope()
            .Produces<LedgerStatementTradesDto>().Produces(403).Produces(404).Produces(409).Produces(501);

        app.MapPost(UiApiRoutes.LedgerStatementTrades, (Guid ledgerBookId, PostLedgerStatementTradesRequest request, HttpContext context)
                => StatementTradesAsync(context, jsonOptions, ledgerBookId, (service, tenant, company, actor)
                    => service.PostAsync(ledgerBookId, request, tenant, company, actor, context.RequestAborted), post: true))
            .WithName("PostLedgerStatementTrades")
            .RequirePermission(UserPermission.AdminMaintenance)
            .RequireWorkstationTenantCompanyScope()
            .RequireAuthenticatedSession()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<LedgerStatementTradesDto>().Produces(403).Produces(404).Produces(409).Produces(501);
    }

    private static async Task<IResult> StatementTradesAsync(HttpContext context, JsonSerializerOptions jsonOptions, Guid ledgerBookId,
        Func<StatementTradeService, string, string, string, Task<LedgerStatementTradesDto?>> run, bool post)
    {
        context.Response.Headers.CacheControl = "no-store";
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        // Posting trades changes tax lots, so it needs the same authority as lot corrections.
        var canPost = TryResolveActor(context, out var actor) && !EndpointAuthorization.IsNonSessionPrincipal(context)
            && HasLedgerCertificationPermission(context);
        if (!HasLedgerReadPermission(context) || post && !canPost
            || string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId))
            return EndpointHelpers.Forbidden();
        if (context.RequestServices.GetService<StatementTradeService>() is not { } service)
            return ServiceUnavailable("Posting statement trades requires a durable ledger, statement accounting and the Security Master.");
        if (await ResolveAccessiblePreparationBookAsync(context, ledgerBookId).ConfigureAwait(false) is null)
            return Results.NotFound();
        try
        {
            var trades = await run(service, tenant.TenantId, tenant.CompanyId, actor ?? string.Empty).ConfigureAwait(false);
            return trades is null ? Results.NotFound() : Results.Json(trades with { CanPost = canPost }, jsonOptions);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (Exception ex) when (ex is StatementTradeReviewException or LedgerValidationException or ArgumentException)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or NotSupportedException
            or InvalidOperationException or TimeoutException or OverflowException)
        {
            // Do not expose storage paths or external account identifiers.
            return Results.Problem("The retained statements, lots or account could not be verified. Reload the review before trying again.", statusCode: 409);
        }
    }
}
