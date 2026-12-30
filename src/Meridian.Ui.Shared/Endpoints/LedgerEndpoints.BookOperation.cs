using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>Whether one person may prepare and approve a book's work, and every change of that setting.</summary>
    private static void MapBookOperationEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerBookOperation, async (Guid ledgerBookId, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant) || !EndpointAuthorization.TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            if (ResolveJournalStore(context) is not ILedgerBookOperationStore store)
                return Results.Problem("The approval setting requires the authoritative posted ledger.", statusCode: 503);
            try
            {
                if (!await CanAccessPreparationBookAsync(context, ledgerBookId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                return Results.Json(await ReadBookOperationAsync(context, store, ledgerBookId).ConfigureAwait(false), jsonOptions);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArgumentException or System.Data.Common.DbException)
            {
                return Results.Problem("The book's approval setting could not be read.", statusCode: 503);
            }
        }).WithName("GetLedgerBookOperation")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending,
                UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<LedgerBookOperationDto>(200).Produces(403).Produces(503);

        app.MapPost(UiApiRoutes.LedgerBookOperation, async (
            Guid ledgerBookId, ChangeLedgerBookOperationRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerCertificationPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant)
                || !EndpointAuthorization.TryResolveActor(context, out var actor) || string.IsNullOrWhiteSpace(actor))
                return EndpointHelpers.Forbidden();
            if (request is null)
                return Results.BadRequest(new { error = "Choose who may approve this book's work and write a reason." });
            if (ResolveJournalStore(context) is not ILedgerBookOperationStore store)
                return Results.Problem("The approval setting requires the authoritative posted ledger.", statusCode: 503);
            try
            {
                if (!await CanAccessPreparationBookAsync(context, ledgerBookId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                await store.ChangeBookOperationAsync(new LedgerBookOperationChange(ledgerBookId, request.Mode,
                    request.ExpectedSequence, actor, request.Reason), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(await ReadBookOperationAsync(context, store, ledgerBookId).ConfigureAwait(false), jsonOptions);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "The ledger book is unavailable." }); }
            catch (LedgerBookValidationException exception)
                when (exception.Message.StartsWith(ILedgerBookOperationStore.ChangeConflictCode, StringComparison.Ordinal))
            {
                return Results.Conflict(new { error = exception.Message });
            }
            catch (LedgerBookValidationException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or System.Data.Common.DbException)
            {
                return Results.Problem("The change could not be safely retained. Refresh and retry.", statusCode: 503);
            }
        }).WithName("ChangeLedgerBookOperation")
            .RequireAnyPermission(UserPermission.AdminMaintenance)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<LedgerBookOperationDto>(200).Produces(400).Produces(403).Produces(404).Produces(409).Produces(503);
    }

    private static async Task<LedgerBookOperationDto> ReadBookOperationAsync(
        HttpContext context, ILedgerBookOperationStore store, Guid ledgerBookId)
    {
        var changes = await store.ListBookOperationChangesAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false);
        if (changes.Any(change => change.LedgerBookId != ledgerBookId))
            throw new InvalidDataException("The retained changes include another ledger book.");
        return new(ledgerBookId, changes.LastOrDefault()?.Mode ?? LedgerBookOperationMode.SeparateReviewers,
            changes.LastOrDefault()?.Sequence ?? 0, HasLedgerCertificationPermission(context), changes.Reverse().ToArray());
    }
}
