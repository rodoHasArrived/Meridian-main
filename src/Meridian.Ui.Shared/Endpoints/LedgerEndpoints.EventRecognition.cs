using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// A book's declarations of the source event types it recognizes, one per policy version. Coverage
    /// in Policy mode and the period-close gate read them; nothing is inferred for a book without one.
    /// </summary>
    private static void MapBookEventRecognitionEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet("/api/ledger/books/{ledgerBookId:guid}/event-recognition", async (Guid ledgerBookId, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant) || !EndpointAuthorization.TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            if (ResolveJournalStore(context) is not ILedgerBookEventRecognitionStore store)
                return Results.Problem("Event-recognition declarations require the authoritative posted ledger.", statusCode: 503);
            try
            {
                if (!await CanAccessPreparationBookAsync(context, ledgerBookId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                var declarations = await store.ListEventRecognitionDeclarationsAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false);
                if (declarations.Any(declaration => declaration.LedgerBookId != ledgerBookId))
                    return Results.Problem("The retained declarations include another ledger book.", statusCode: 503);
                return Results.Json(declarations.Select(static declaration => declaration.ToDto()).ToArray(), jsonOptions);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArgumentException or System.Data.Common.DbException)
            {
                return Results.Problem("The retained event-recognition declarations could not be read.", statusCode: 503);
            }
        }).WithName("GetLedgerBookEventRecognitionDeclarations")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending,
                UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<LedgerBookEventRecognitionDeclarationDto[]>(200).Produces(403).Produces(503);

        app.MapPost("/api/ledger/books/{ledgerBookId:guid}/event-recognition", async (
            Guid ledgerBookId, DeclareLedgerBookEventRecognitionRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerCertificationPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant)
                || !EndpointAuthorization.TryResolveActor(context, out var actor) || string.IsNullOrWhiteSpace(actor))
                return EndpointHelpers.Forbidden();
            if (request is null)
                return Results.BadRequest(new { error = "An event-recognition declaration is required." });
            if (ResolveJournalStore(context) is not ILedgerBookEventRecognitionStore store)
                return Results.Problem("Event-recognition declarations require the authoritative posted ledger.", statusCode: 503);
            try
            {
                if (!await CanAccessPreparationBookAsync(context, ledgerBookId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                var declared = await store.DeclareEventRecognitionAsync(new LedgerBookEventRecognitionDeclarationRequest(
                    ledgerBookId, request.AccountingPolicyId, request.AccountingPolicyVersion, request.SourceEventTypes, actor,
                    request.Reason), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(declared.ToDto(), jsonOptions);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "The ledger book is unavailable." }); }
            catch (LedgerBookValidationException exception)
                when (exception.Message.StartsWith(LedgerEventRecognitionRequirements.DeclarationConflictCode, StringComparison.Ordinal))
            {
                return Results.Conflict(new { error = exception.Message });
            }
            catch (LedgerBookValidationException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or System.Data.Common.DbException)
            {
                return Results.Problem("The declaration could not be safely retained. Refresh and retry.", statusCode: 503);
            }
        }).WithName("DeclareLedgerBookEventRecognition")
            .RequireAnyPermission(UserPermission.AdminMaintenance)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<LedgerBookEventRecognitionDeclarationDto>(200).Produces(400).Produces(403).Produces(404).Produces(409).Produces(503);
    }
}
