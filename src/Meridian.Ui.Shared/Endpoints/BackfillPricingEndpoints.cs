using Meridian.Application.Backfill;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Ui.Shared.Endpoints;

internal static class BackfillPricingEndpoints
{
    internal static void MapPricing(this RouteGroupBuilder group)
    {
        group.MapGet(UiApiRoutes.BackfillPricing, ([FromServices] ConfigStore store, string provider) =>
        {
            try
            {
                return Results.Ok(ProviderPricingSchedule.Read(store.Load(), provider));
            }
            catch (ArgumentException ex)
            {
                return Results.Problem(statusCode: 400, detail: ex.Message);
            }
        }).WithName("ReadBackfillPricing").RequirePermission(UserPermission.ManageProviders);

        group.MapPost(UiApiRoutes.BackfillPricingPreview, ([FromServices] ConfigStore store,
            string provider, PricingDraft draft, CancellationToken ct) => EvaluateAsync(store, provider, draft, false, ct))
            .WithName("PreviewBackfillPricing").RequirePermission(UserPermission.ManageProviders)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.BackfillPricing, ([FromServices] ConfigStore store,
            string provider, PricingDraft draft, CancellationToken ct) => EvaluateAsync(store, provider, draft, true, ct))
            .WithName("SaveBackfillPricing").RequirePermission(UserPermission.ManageProviders)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static async Task<IResult> EvaluateAsync(ConfigStore store, string provider, PricingDraft draft,
        bool save, CancellationToken ct)
    {
        try
        {
            // Recheck the schedule revision inside the cross-process configuration write lock.
            var comparison = save
                ? await store.UpdateAsync(config => ProviderPricingSchedule.Evaluate(
                    config, provider, draft, DateTimeOffset.UtcNow, true), ct).ConfigureAwait(false)
                : ProviderPricingSchedule.Evaluate(store.Load(), provider, draft, DateTimeOffset.UtcNow, false).Result;
            return Results.Ok(comparison);
        }
        catch (PricingConflictException ex)
        {
            return Results.Problem(statusCode: 409, detail: ex.Message);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(statusCode: 400, detail: ex.Message);
        }
        catch (OverflowException)
        {
            return Results.Problem(statusCode: 400, detail: "The sample exceeds the supported numerical range.");
        }
    }
}
