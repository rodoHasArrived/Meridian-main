using System.Text.Json;
using Meridian.Application.Backfill;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using BackfillCoordinator = Meridian.Ui.Shared.Services.BackfillCoordinator;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class BackfillEndpoints
{
    private sealed record BudgetPreviewRequest(BackfillBudgetEdit? Draft, BackfillRequestDto? Job);

    private static void MapBudgets(RouteGroupBuilder group, JsonSerializerOptions json)
    {
        const string route = UiApiRoutes.BackfillProviders + "/budgets";
        const UserPermission edit = UserPermission.ManageProviders | UserPermission.ModifyConfig;

        static BackfillRoutingSnapshot? Visible(BackfillRoutingRuntime? runtime, HttpContext context) =>
            runtime?.Current?.ForTenant(HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId);

        static object Describe(BackfillRoutingSnapshot routing, BackfillConfig? config, bool canEdit) => new
        {
            canEdit,
            defaults = BackfillBudgetEdit.Read(null, ""),
            providers = routing.Providers.Select(entry => new
            {
                id = entry.Provider.Name,
                entry.Provider.DisplayName,
                saved = BackfillBudgetEdit.Read(config, entry.Provider.Name),
                active = routing.GetBudget(entry.Provider.Name)
            }).ToArray()
        };

        group.MapGet(route, (HttpContext context, [FromServices] ConfigStore store,
            [FromServices] BackfillRoutingRuntime? runtime) =>
            Visible(runtime, context) is { } routing
                ? Results.Json(Describe(routing, store.Load().Backfill, EndpointAuthorization.HasPermission(context, edit)), json)
                : ApiProblemDetails.ServiceUnavailable(context, "backfill routing runtime"))
            .WithName("GetBackfillBudgets")
            .RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.ManageProviders);

        group.MapPost(route + "/preview", async (BudgetPreviewRequest request, HttpContext context,
            [FromServices] BackfillCoordinator? backfill, [FromServices] WorkstationBackfillQueue? queue,
            [FromServices] BackfillRoutingRuntime? runtime, CancellationToken ct) =>
        {
            if (queue is null || backfill is null || Visible(runtime, context) is not { } routing)
                return ApiProblemDetails.ServiceUnavailable(context, "backfill budget preview");
            if (request.Job is not { } job || request.Draft is not { } draft ||
                !routing.Providers.Any(entry => entry.Provider.Name == job.Provider))
                return ApiProblemDetails.Validation(context, "job", "Choose an available historical provider and a budget.");
            try
            {
                var example = CreateBackfillRequest(job);
                var validation = ValidateBackfillRequest(context, job, example, backfill, validateProvider: false);
                if (validation is not null)
                    return validation;
                var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId;
                if (string.IsNullOrWhiteSpace(tenant))
                    return Results.Forbid();
                var (active, proposed) = await queue.PreviewBudgetAsync(example, tenant, draft, ct).ConfigureAwait(false);
                return Results.Json(new { active, draft = proposed }, json);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                return ApiProblemDetails.Validation(context, "budget", error.Message);
            }
        })
        .WithName("PreviewBackfillBudget")
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequirePermission(UserPermission.ManageProviders);

        group.MapPut(route + "/{id}", async (string id, BackfillBudgetEdit request, HttpContext context,
            [FromServices] ConfigStore store, [FromServices] BackfillRoutingRuntime? runtime, CancellationToken ct) =>
        {
            if (Visible(runtime, context) is not { } routing)
                return ApiProblemDetails.ServiceUnavailable(context, "backfill routing runtime");
            if (!routing.Providers.Any(entry => entry.Provider.Name == id))
                return ApiProblemDetails.NotFound(context, "Unknown historical provider.");
            try
            {
                var (saved, impact) = await store.UpdateWithChangeStatusAsync(config =>
                {
                    var next = request.Apply(config.Backfill, id);
                    return (config with { Backfill = next }, next);
                }, ct).ConfigureAwait(false);
                return Results.Json(new
                {
                    snapshot = Describe(Visible(runtime, context) ?? routing, saved, true),
                    changeImpact = impact
                }, json);
            }
            catch (Exception error) when (error is ArgumentException or UiConfigurationValidationException)
            {
                return ApiProblemDetails.Validation(context, "budget", error.Message);
            }
        })
        .WithName("UpdateBackfillBudget")
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireAllPermissions(UserPermission.ManageProviders, UserPermission.ModifyConfig);
    }
}
