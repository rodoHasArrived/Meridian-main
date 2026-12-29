using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// Journal file import: a read-only preview and a fingerprint-bound acceptance that creates
    /// ordinary workbench drafts. Neither route approves or posts anything.
    /// </summary>
    private static void MapJournalFileImportEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerJournalFileImportGeneralLedgerProfile, (string? sourceNamespace, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            return Results.Json(JournalFileStaging.MeridianGeneralLedgerV1(
                string.IsNullOrWhiteSpace(sourceNamespace) ? "meridian-export" : sourceNamespace.Trim(), []), jsonOptions);
        })
        .WithName("GetJournalFileImportGeneralLedgerProfile")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportProfileDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden);

        app.MapPost(UiApiRoutes.LedgerJournalFileImportPreview, async (PreviewJournalFileImportRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var service = ResolveJournalFileImportService(context);
            if (service is null)
                return ServiceUnavailable();
            try
            {
                var scoped = await ScopeJournalFileImportAsync(context, request).ConfigureAwait(false);
                if (scoped is null)
                    return EndpointHelpers.Forbidden();
                return Results.Json(await service.PreviewAsync(scoped, context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (OverflowException)
            {
                return Results.Problem("The amounts are too large to be totalled exactly.", statusCode: StatusCodes.Status422UnprocessableEntity);
            }
            catch (InvalidDataException ex)
            {
                // The saved profile the request names no longer passes its integrity check.
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("PreviewJournalFileImport")
        // Read-only, but declared like the other ledger POSTs: read authority never satisfies a POST.
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportPreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalFileImportAccept, async (AcceptJournalFileImportRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
                return EndpointHelpers.Forbidden();
            var service = ResolveJournalFileImportService(context);
            if (service is null)
                return ServiceUnavailable();
            try
            {
                if (request?.Preview is null)
                    return Results.BadRequest(new { error = "The previewed import request is required." });
                var scoped = await ScopeJournalFileImportAsync(context, request.Preview).ConfigureAwait(false);
                if (scoped is null)
                    return EndpointHelpers.Forbidden();
                var receipt = await service.AcceptAsync(request with { Preview = scoped }, context.RequestAborted,
                    EndpointAuthorization.ResolveReportGroupPrincipalIds(context)).ConfigureAwait(false);
                return Results.Json(receipt, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (OverflowException)
            {
                return Results.Problem("The amounts are too large to be totalled exactly.", statusCode: StatusCodes.Status422UnprocessableEntity);
            }
            catch (InvalidDataException ex)
            {
                // The saved profile the request names no longer passes its integrity check.
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("AcceptJournalFileImport")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportReceiptDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    /// <summary>Retained import profiles, the layout of a file about to be mapped, and past imports.</summary>
    private static void MapJournalFileImportRegistryEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerJournalFileImportProfiles, (string? fundProfileId, HttpContext context)
            => WithImportRegistryAsync(context, fundProfileId, HasLedgerReadPermission, async (registry, scope)
                => Results.Json(await registry.ListProfilesAsync(scope, context.RequestAborted).ConfigureAwait(false), jsonOptions)))
        .WithName("ListJournalFileImportProfiles")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportProfileListDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden);

        app.MapGet(UiApiRoutes.LedgerJournalFileImportProfile, (string profileId, string? fundProfileId, int? revision, HttpContext context)
            => WithImportRegistryAsync(context, fundProfileId, HasLedgerReadPermission, async (registry, scope)
                => await registry.GetProfileAsync(scope, profileId, revision, context.RequestAborted).ConfigureAwait(false) is { } record
                    ? Results.Json(record, jsonOptions) : Results.NotFound()))
        .WithName("GetJournalFileImportProfile")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportProfileRecordDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound);

        app.MapPut(UiApiRoutes.LedgerJournalFileImportProfile, (string profileId, SaveJournalFileImportProfileRequestDto request, HttpContext context)
            => WithImportRegistryAsync(context, request?.FundProfileId, HasLedgerMutationPermission, async (registry, scope) =>
            {
                if (request?.Profile is null || request.Profile.ProfileId?.Trim() != profileId)
                    return Results.BadRequest(new { error = "The route and body profile ids differ." });
                return Results.Json(await registry.SaveProfileAsync(scope, request.Profile, request.ExpectedRevision,
                    ResolveMutationActor(context, request.Actor ?? string.Empty), context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }))
        .WithName("SaveJournalFileImportProfile")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportProfileRecordDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalFileImportInspect, (InspectLedgerFileRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
                return EndpointHelpers.Forbidden();
            try
            {
                var layout = LedgerFileInspector.Inspect(request, JournalFileStaging.MaxFileBytes, context.RequestAborted);
                return Results.Json(layout with { Suggestions = LedgerColumnSuggester.ForJournal(layout.Columns) }, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("InspectJournalFile")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<LedgerFileLayoutDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapGet(UiApiRoutes.LedgerJournalFileImportReceipts, (string? fundProfileId, Guid ledgerBookId, int? limit, HttpContext context)
            => WithImportRegistryAsync(context, fundProfileId, HasLedgerReadPermission, async (registry, scope)
                => Results.Json(await registry.ListReceiptsAsync(scope, ledgerBookId, limit, context.RequestAborted).ConfigureAwait(false), jsonOptions)))
        .WithName("ListJournalFileImportReceipts")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportReceiptListDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden);
    }

    /// <summary>Checks the permission, then the fund, and only then opens the registry under the session's own tenant and company.</summary>
    private static async Task<IResult> WithImportRegistryAsync(HttpContext context, string? fundProfileId, Func<HttpContext, bool> permitted,
        Func<JournalFileImportRegistry, JournalFileImportScope, Task<IResult>> run)
    {
        if (!permitted(context))
            return EndpointHelpers.Forbidden();
        if (string.IsNullOrWhiteSpace(fundProfileId))
            return Results.BadRequest(new { error = "Select the fund profile the journals belong to." });
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!await IsBodyFundScopeAccessibleAsync(context, tenant, fundProfileId).ConfigureAwait(false))
            return EndpointHelpers.Forbidden();
        if (context.RequestServices.GetService<JournalFileImportRegistry>() is not { } registry)
            return ServiceUnavailable();
        try
        {
            return await run(registry, new(tenant.TenantId, tenant.CompanyId, fundProfileId)).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidDataException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static JournalFileImportService? ResolveJournalFileImportService(HttpContext context)
    {
        var workbench = ResolveManualJournalEntryWorkbenchService(context);
        var drafts = context.RequestServices.GetService<IManualJournalEntryDraftStore>();
        return workbench is null || drafts is null ? null : new JournalFileImportService(workbench, drafts,
            registry: context.RequestServices.GetService<JournalFileImportRegistry>());
    }

    /// <summary>The caller's server-resolved tenant and actor replace any client-supplied values.</summary>
    private static async Task<PreviewJournalFileImportRequestDto?> ScopeJournalFileImportAsync(
        HttpContext context, PreviewJournalFileImportRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FundProfileId))
            throw new ArgumentException("Select the fund profile the journals belong to.");
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
            return null;
        return request with
        {
            Actor = ResolveMutationActor(context, request.Actor),
            TenantId = tenantContext.TenantId,
            CompanyId = tenantContext.CompanyId
        };
    }
}
