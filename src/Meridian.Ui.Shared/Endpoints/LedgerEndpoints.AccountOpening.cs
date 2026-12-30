using System.Text.Json;
using Meridian.Application.Accounting.AccountOpening;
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
    private static void MapAccountOpeningEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerAccountOpening, (Guid ledgerBookId, Guid? accountId, DateOnly? statementDate, string? lotFileId, HttpContext context)
                => AccountOpeningAsync(context, jsonOptions, ledgerBookId, (service, tenant, company, actor)
                    => service.ReviewAsync(ledgerBookId, accountId, statementDate, lotFileId, tenant, company, actor, context.RequestAborted), post: false))
            .WithName("ReviewLedgerAccountOpening")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope()
            .Produces<LedgerAccountOpeningDto>().Produces(403).Produces(404).Produces(409).Produces(501);

        app.MapPost(UiApiRoutes.LedgerAccountOpening, (Guid ledgerBookId, PostLedgerAccountOpeningRequest request, HttpContext context)
                => AccountOpeningAsync(context, jsonOptions, ledgerBookId, (service, tenant, company, actor)
                    => service.PostAsync(ledgerBookId, request, tenant, company, actor, context.RequestAborted), post: true))
            .WithName("PostLedgerAccountOpening")
            .RequirePermission(UserPermission.AdminMaintenance)
            .RequireWorkstationTenantCompanyScope()
            .RequireAuthenticatedSession()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<LedgerAccountOpeningDto>().Produces(403).Produces(404).Produces(409).Produces(501);
    }

    private static async Task<IResult> AccountOpeningAsync(HttpContext context, JsonSerializerOptions jsonOptions, Guid ledgerBookId,
        Func<AccountOpeningService, string, string, string, Task<LedgerAccountOpeningDto?>> run, bool post)
    {
        context.Response.Headers.CacheControl = "no-store";
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        // Posting an opening sets the starting point of the books, so it needs the same authority as lot corrections.
        var canPost = TryResolveActor(context, out var actor) && !EndpointAuthorization.IsNonSessionPrincipal(context)
            && HasLedgerCertificationPermission(context);
        if (!HasLedgerReadPermission(context) || post && !canPost
            || string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId))
            return EndpointHelpers.Forbidden();
        if (context.RequestServices.GetService<AccountOpeningService>() is not { } service)
            return ServiceUnavailable("Opening an account requires a durable ledger, account records and the Security Master.");
        if (await ResolveAccessiblePreparationBookAsync(context, ledgerBookId).ConfigureAwait(false) is null)
            return Results.NotFound();
        try
        {
            var opening = await run(service, tenant.TenantId, tenant.CompanyId, actor ?? string.Empty).ConfigureAwait(false);
            return opening is null ? Results.NotFound() : Results.Json(opening with { CanPost = canPost }, jsonOptions);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (Exception ex) when (ex is AccountOpeningReviewException or LedgerValidationException or ArgumentException)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or NotSupportedException
            or InvalidOperationException or TimeoutException or OverflowException)
        {
            // Do not expose storage paths or external account identifiers.
            return Results.Problem("The retained statement, lot file or account could not be verified. Reload the review before trying again.", statusCode: 409);
        }
    }
}
