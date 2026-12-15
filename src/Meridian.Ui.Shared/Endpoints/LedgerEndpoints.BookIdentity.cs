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
    /// Read-only, append-only history of a ledger book's accounting identity: basis, functional
    /// currency, reporting scope and the current accounting policy at each revision. Postings keep
    /// their own policy stamp; this shows what the book itself declared and when it changed.
    /// </summary>
    private static void MapBookIdentityHistoryEndpoint(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet("/api/ledger/books/{ledgerBookId:guid}/identity-revisions", async (Guid ledgerBookId, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant) || !EndpointAuthorization.TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            var journalStore = ResolveJournalStore(context);
            if (journalStore is not ILedgerBookIdentityHistory history)
                return Results.Problem("Retained ledger-book identity history requires the authoritative posted ledger.", statusCode: 503);
            try
            {
                if (!await CanAccessPreparationBookAsync(context, ledgerBookId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                var book = await journalStore.GetLedgerBookAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false);
                if (book is null || book.LedgerBookId != ledgerBookId)
                    return Results.NotFound(new { error = "The ledger book is unavailable." });
                var revisions = await history.ListLedgerBookIdentityRevisionsAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false);
                if (revisions.Any(revision => revision.LedgerBookId != ledgerBookId))
                    return Results.Problem("The retained identity history includes another ledger book.", statusCode: 503);
                return Results.Json(new LedgerBookIdentityHistoryDto(book.LedgerBookId, book.DisplayName, book.AccountingBasis,
                    book.AccountingPolicyId, book.AccountingPolicyVersion,
                    revisions.Select(LedgerBookIdentityRules.ToDto).ToArray()), jsonOptions);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArgumentException or System.Data.Common.DbException)
            {
                return Results.Problem("The retained ledger-book identity history could not be read.", statusCode: 503);
            }
        }).WithName("GetLedgerBookIdentityRevisions")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending,
                UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<LedgerBookIdentityHistoryDto>(200).Produces(403).Produces(404).Produces(503);
    }

    /// <summary>
    /// Governed, forward-only revision of a ledger book's accounting policy. The revision states the
    /// first accounting date it governs, which must fall after every closed period and retained
    /// posting of the book; the actor is the authenticated caller. Nothing posted is restated.
    /// </summary>
    private static void MapBookPolicyRevisionEndpoint(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapPost("/api/ledger/books/{ledgerBookId:guid}/policy-revisions", async (
            Guid ledgerBookId, ReviseLedgerBookPolicyRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerCertificationPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant)
                || !EndpointAuthorization.TryResolveActor(context, out var actor) || string.IsNullOrWhiteSpace(actor))
                return EndpointHelpers.Forbidden();
            if (request is null)
                return Results.BadRequest(new { error = "A policy revision request is required." });
            var journalStore = ResolveJournalStore(context);
            if (journalStore is not ILedgerBookPolicyRevisionStore revisions || journalStore is not ILedgerBookIdentityHistory history)
                return Results.Problem("Governed policy revision requires the authoritative posted ledger.", statusCode: 503);
            try
            {
                if (!await CanAccessPreparationBookAsync(context, ledgerBookId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                var saved = await revisions.ReviseLedgerBookPolicyAsync(new LedgerBookPolicyRevisionRequest(
                    ledgerBookId, request.ExpectedPolicyId, request.ExpectedPolicyVersion, request.PolicyId,
                    request.PolicyVersion, request.EffectiveFrom, actor, request.Reason), context.RequestAborted).ConfigureAwait(false);
                var retained = await history.ListLedgerBookIdentityRevisionsAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(new LedgerBookIdentityHistoryDto(saved.LedgerBookId, saved.DisplayName, saved.AccountingBasis,
                    saved.AccountingPolicyId, saved.AccountingPolicyVersion,
                    retained.Select(LedgerBookIdentityRules.ToDto).ToArray()), jsonOptions);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "The ledger book is unavailable." }); }
            catch (LedgerBookValidationException exception)
                when (exception.Message.StartsWith(LedgerBookPolicyRevisionRules.RequestInvalidCode, StringComparison.Ordinal))
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (LedgerBookValidationException exception) { return Results.Conflict(new { error = exception.Message }); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or System.Data.Common.DbException)
            {
                return Results.Problem("The ledger book policy could not be safely revised. Refresh and retry.", statusCode: 503);
            }
        }).WithName("ReviseLedgerBookPolicy")
            .RequireAnyPermission(UserPermission.AdminMaintenance)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<LedgerBookIdentityHistoryDto>(200).Produces(400).Produces(403).Produces(404).Produces(409).Produces(503);
    }
}
