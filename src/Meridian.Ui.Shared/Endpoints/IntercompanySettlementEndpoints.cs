using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Settlement of confirmed intercompany balances and multi-entity netting (ADR-039). Each side acts through its own
/// book, which the service checks against the caller's tenant and company. Approval prepares ordinary journal drafts for
/// the sides the caller holds; they are reviewed, approved and posted through the journal workbench, and nothing posts here.
/// </summary>
public static class IntercompanySettlementEndpoints
{
    public static void MapIntercompanySettlementEndpoints(this WebApplication app, JsonSerializerOptions endpointOptions)
    {
        // Amounts travel as exact decimal strings, as confirmation balances do, so no client rounds them.
        var options = new JsonSerializerOptions(endpointOptions);
        options.Converters.Insert(0, new IntercompanyDecimalJsonConverter());

        app.MapGet(UiApiRoutes.IntercompanySettlements, (Guid accountingArrangementId, HttpContext context) => ExecuteAsync(context, options,
            (service, tenant, company, _) => service.ListAsync(tenant, company, accountingArrangementId, context.RequestAborted)))
            .RequireWorkstationTenantCompanyScope().RequireReadPermission();

        app.MapGet(UiApiRoutes.IntercompanySettlement, (Guid instructionId, HttpContext context) => ExecuteAsync(context, options,
            async (service, tenant, company, _) => await service.GetAsync(tenant, company, instructionId, context.RequestAborted).ConfigureAwait(false)
                ?? throw new KeyNotFoundException()))
            .RequireWorkstationTenantCompanyScope().RequireReadPermission();

        // The body is read with the exact-decimal options, so the amount may travel as a decimal string and is never rounded.
        app.MapPost(UiApiRoutes.IntercompanySettlements, (Delegate)((HttpContext context) => ExecuteAsync(context, options,
            async (service, tenant, company, actor) => await service.ProposeAsync(tenant, company, actor!,
                await ReadAsync<ProposeIntercompanySettlementRequest>(context, options).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false),
            requiresActor: true))).RequireWrite();

        app.MapPost(UiApiRoutes.IntercompanySettlementActions, (Guid instructionId, IntercompanySettlementActionRequest request, HttpContext context)
            => ExecuteAsync(context, options, async (service, tenant, company, actor) =>
            {
                // Cancelling an approved settlement checks both sides' journals first, which only the draft service can read.
                var next = request.Action == IntercompanySettlementActionDto.Cancel
                        && context.RequestServices.GetService<IntercompanySettlementDraftService>() is { } drafter
                    ? await drafter.CancelAsync(tenant, company, actor!, instructionId, request, context.RequestAborted).ConfigureAwait(false)
                    : await service.ActAsync(tenant, company, actor!, instructionId, request, context.RequestAborted).ConfigureAwait(false);
                if (next.Status != IntercompanySettlementStatusDto.Approved || request.Action != IntercompanySettlementActionDto.Approve)
                    return new IntercompanySettlementActionResultDto(next, null);
                // The approval stands whatever happens while drafting; a drafting refusal is reported and can be retried.
                try
                {
                    return new IntercompanySettlementActionResultDto(next,
                        await DraftAsync(context, tenant, company, actor!, instructionId, new(), context.RequestAborted).ConfigureAwait(false));
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or UnauthorizedAccessException)
                {
                    return new IntercompanySettlementActionResultDto(next, new(instructionId, [], [$"Drafts were not prepared: {error.Message}"]));
                }
            }, requiresActor: true)).RequireWrite();

        app.MapPost(UiApiRoutes.IntercompanySettlementDrafts, (Guid instructionId, CreateIntercompanySettlementDraftsRequest request, HttpContext context)
            => ExecuteAsync(context, options, (_, tenant, company, actor)
                => DraftAsync(context, tenant, company, actor!, instructionId, request, context.RequestAborted), requiresActor: true)).RequireWrite();

        MapNetting(app, options);
    }

    private static void MapNetting(WebApplication app, JsonSerializerOptions options)
    {
        app.MapGet(UiApiRoutes.IntercompanyNettingPermissions, (Guid accountingArrangementId, HttpContext context) => ExecuteAsync(context, options,
            (service, tenant, _, _) => service.ListPermissionsAsync(tenant, accountingArrangementId, context.RequestAborted)))
            .RequireWorkstationTenantCompanyScope().RequireReadPermission();

        app.MapPost(UiApiRoutes.IntercompanyNettingPermissions, (ProposeIntercompanyNettingPermissionRequest request, HttpContext context)
            => ExecuteAsync(context, options, (service, tenant, company, actor)
                => service.ProposePermissionAsync(tenant, company, actor!, request, context.RequestAborted), requiresActor: true)).RequireWrite();

        app.MapPost(UiApiRoutes.IntercompanyNettingPermissionActions, (Guid permissionId, IntercompanyNettingPermissionActionRequest request,
            HttpContext context) => ExecuteAsync(context, options, (service, tenant, company, actor)
                => service.DecidePermissionAsync(tenant, company, actor!, permissionId, request, context.RequestAborted), requiresActor: true)).RequireWrite();

        // A preview computes the run and retains nothing.
        app.MapPost(UiApiRoutes.IntercompanyNettingRunPreview, (RunIntercompanyNettingRequest request, HttpContext context)
            => ExecuteAsync(context, options, (service, tenant, company, actor)
                => service.PreviewNettingAsync(tenant, company, actor!, request, context.RequestAborted), requiresActor: true))
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireReadPermission();

        app.MapPost(UiApiRoutes.IntercompanyNettingRuns, (RunIntercompanyNettingRequest request, HttpContext context)
            => ExecuteAsync(context, options, (service, tenant, company, actor)
                => service.RunNettingAsync(tenant, company, actor!, request, context.RequestAborted), requiresActor: true)).RequireWrite();

        app.MapGet(UiApiRoutes.IntercompanyNettingRun, (Guid runId, HttpContext context) => ExecuteAsync(context, options,
            async (service, tenant, company, _) => await service.GetRunAsync(tenant, company, runId, context.RequestAborted).ConfigureAwait(false)
                ?? throw new KeyNotFoundException()))
            .RequireWorkstationTenantCompanyScope().RequireReadPermission();
    }

    // FinancialOperations prepares the drafts; this adapter only saves them through the journal workbench.
    private static async Task<IntercompanySettlementDraftResultDto> DraftAsync(HttpContext context, string tenant, string? company, string actor,
        Guid instructionId, CreateIntercompanySettlementDraftsRequest request, CancellationToken ct)
    {
        var drafter = context.RequestServices.GetService<IntercompanySettlementDraftService>();
        var workbench = context.RequestServices.GetService<ManualJournalEntryWorkbenchService>();
        if (drafter is null || workbench is null)
            throw new InvalidOperationException("Intercompany settlement drafting is unavailable on this host.");
        var (drafts, skipped) = await drafter.PrepareAsync(tenant, company, actor, instructionId, request, ct).ConfigureAwait(false);
        var references = new List<IntercompanySettlementDraftReferenceDto>();
        foreach (var (party, draft, retained) in drafts)
        {
            var saved = retained ? draft : await workbench.SaveAutomatedDraftAsync(new(draft, actor,
                IntercompanySettlementDraftService.SourcePrefix + draft.JournalEntryId.ToString("D"),
                LedgerBookId: draft.LedgerBookId, TenantId: tenant, CompanyId: company), ct).ConfigureAwait(false);
            references.Add(new(party, saved.LedgerBookId ?? draft.LedgerBookId!.Value, saved.JournalEntryId, retained));
        }
        return new(instructionId, references, skipped);
    }

    private static async Task<T> ReadAsync<T>(HttpContext context, JsonSerializerOptions options)
        => await context.Request.ReadFromJsonAsync<T>(options, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ArgumentException("A request body is required.");

    private static RouteHandlerBuilder RequireReadPermission(this RouteHandlerBuilder builder)
        => builder.RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance);

    private static RouteHandlerBuilder RequireWrite(this RouteHandlerBuilder builder)
        => builder.RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireAnyPermission(UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

    private static async Task<IResult> ExecuteAsync<T>(HttpContext context, JsonSerializerOptions options,
        Func<IntercompanySettlementService, string, string?, string?, Task<T>> operation, bool requiresActor = false)
    {
        var service = context.RequestServices.GetService<IntercompanySettlementService>();
        if (service is null)
            return Results.Problem("Intercompany settlement is unavailable.", statusCode: 503);
        string? actor = null;
        if (requiresActor && !EndpointAuthorization.TryResolveActor(context, out actor))
            return Results.Unauthorized();
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        try
        {
            return Results.Json(await operation(service, scope.TenantId!, scope.CompanyId, actor).ConfigureAwait(false), options);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or Meridian.Contracts.Tenancy.TenantScopeRejectedException)
        { return EndpointHelpers.Forbidden(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (JsonException) { return Results.BadRequest(new { error = "The request is malformed." }); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        { return Results.Conflict(new { error = error.Message }); }
    }
}
