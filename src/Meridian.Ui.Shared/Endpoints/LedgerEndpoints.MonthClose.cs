using System.Text.Json;
using Meridian.Application.Accounting.MonthClose;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>What one month of a book still needs before it can be locked, and the list of statements it waits for.</summary>
    private static void MapMonthCloseEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        MapMonthCloseEvidence(app);

        app.MapGet(UiApiRoutes.LedgerMonthClose, (Guid ledgerBookId, Guid? periodId, HttpContext context)
                => MonthCloseAsync(context, jsonOptions, ledgerBookId, periodId, null))
            .WithName("GetLedgerMonthClose")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope()
            .Produces<LedgerMonthCloseDto>().Produces(403).Produces(404).Produces(501).Produces(503);

        app.MapPost(UiApiRoutes.LedgerMonthCloseExpectedStatements, (Guid ledgerBookId, ExpectLedgerMonthStatementsRequest request, HttpContext context)
                => MonthCloseAsync(context, jsonOptions, ledgerBookId, request.PeriodId, request))
            .WithName("ExpectLedgerMonthStatements")
            .RequirePermission(UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope()
            .RequireAuthenticatedSession()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<LedgerMonthCloseDto>().Produces(403).Produces(404).Produces(409).Produces(501).Produces(503);
    }

    private static async Task<IResult> MonthCloseAsync(HttpContext context, JsonSerializerOptions jsonOptions, Guid ledgerBookId, Guid? periodId,
        ExpectLedgerMonthStatementsRequest? expected)
    {
        context.Response.Headers.CacheControl = "no-store";
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var signedIn = TryResolveActor(context, out var actor) && !EndpointAuthorization.IsNonSessionPrincipal(context);
        if (!HasLedgerReadPermission(context) || expected is not null && !signedIn
            || string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId))
            return EndpointHelpers.Forbidden();
        var statements = context.RequestServices.GetService<ExpectedStatementService>();
        if (context.RequestServices.GetService<MonthCloseReadService>() is not { } service || expected is not null && statements is null)
            return ServiceUnavailable("The month view requires a durable ledger, statement accounting and the Security Master.");
        if (await ResolveAccessiblePreparationBookAsync(context, ledgerBookId).ConfigureAwait(false) is not { } book)
            return Results.NotFound();
        try
        {
            if (expected is not null && !await statements!.ExpectAsync(book, expected, tenant.TenantId, tenant.CompanyId, actor!, context.RequestAborted).ConfigureAwait(false))
                return Results.NotFound();
            var month = await service.ReadAsync(book, periodId, tenant.TenantId, tenant.CompanyId, actor ?? string.Empty, context.RequestAborted).ConfigureAwait(false);
            return month is null ? Results.NotFound() : Results.Json(month with
            {
                CanManage = signedIn && statements is not null && EndpointAuthorization.HasPermission(context, UserPermission.ManageLedgerReports)
            }, jsonOptions);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (ExpectedStatementException ex)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or TimeoutException or System.Data.Common.DbException)
        {
            // Do not expose storage paths or external account identifiers.
            return Results.Problem("The month could not be read. Reload before relying on it.", statusCode: 503);
        }
    }
}
