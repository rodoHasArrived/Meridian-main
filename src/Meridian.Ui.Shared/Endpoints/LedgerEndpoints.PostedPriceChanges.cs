using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Meridian.Application.Accounting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>Maps the review of posted prices whose source later changed. Reading drafts and posts nothing.</summary>
    private static void MapPostedPriceChangeEndpoints(WebApplication app)
    {
        app.MapGet(UiApiRoutes.LedgerPostedPriceChanges, async (HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var query = context.Request.Query;
            var fund = query["fundProfileId"].ToString().Trim();
            if (fund.Length == 0 || !Guid.TryParse(query["ledgerBookId"], out var book) || book == Guid.Empty)
                return Results.BadRequest(new { error = "Select a fund and ledger book." });
            if (!TryReadDate(query["from"], out var from) || !TryReadDate(query["to"], out var to))
                return Results.BadRequest(new { error = "Give both dates as yyyy-MM-dd." });
            return await PostedPriceChangeResultAsync(context, fund, async (service, scope) => Results.Json(
                await service.ReadAsync(scope, fund, book, from, to, context.RequestAborted).ConfigureAwait(false) with
                {
                    CanReview = HasLedgerMutationPermission(context) && TryResolveActor(context, out _)
                },
                PostedPriceChangeJsonContext.Default.PostedPriceChangeReport)).ConfigureAwait(false);
        })
        .WithName("GetPostedPriceChanges")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .RequireWorkstationTenantCompanyScope()
        // Each check reads the price source, so it shares the bounded budget of the check it wraps.
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PostedPriceChangeReport>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost(UiApiRoutes.LedgerPostedPriceChangeReviews, async (HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context) || !TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            AcceptPostedPriceChangeRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync(
                    PostedPriceChangeJsonContext.Default.AcceptPostedPriceChangeRequest, context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.FundProfileId))
                return Results.BadRequest(new { error = "The review request is not valid." });
            return await PostedPriceChangeResultAsync(context, request.FundProfileId, async (service, scope) => Results.Json(
                await service.AcceptAsync(scope, request, actor, context.RequestAborted).ConfigureAwait(false),
                PostedPriceChangeJsonContext.Default.PostedPriceReview)).ConfigureAwait(false);
        })
        .WithName("AcceptPostedPriceChange").Accepts<AcceptPostedPriceChangeRequest>("application/json")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PostedPriceReview>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .Produces(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> PostedPriceChangeResultAsync(
        HttpContext context, string fundProfileId, Func<PostedPriceChangeReviewService, PostedPriceReviewScope, Task<IResult>> action)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!HasAccountingPackageTenantScope(tenant)
            || !await IsBodyFundScopeAccessibleAsync(context, tenant, fundProfileId).ConfigureAwait(false))
        {
            return EndpointHelpers.Forbidden();
        }

        if (ResolveValuationMarkCorrectionService(context) is not { } corrections)
            return ServiceUnavailable("Posted prices cannot be checked on this host: it has no price source or no journal store.");
        var logger = context.RequestServices.GetRequiredService<ILogger<PostedPriceChangeReviewService>>();
        var service = new PostedPriceChangeReviewService(
            corrections,
            context.RequestServices.GetService<IPostedPriceReviewStore>(),
            ResolveJournalStore(context),
            logger,
            context.RequestServices.GetService<TimeProvider>());
        try
        {
            return await action(service, new PostedPriceReviewScope(tenant.TenantId!, tenant.CompanyId!)).ConfigureAwait(false);
        }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (PostedPriceChangeStaleException ex) { return ApiProblemDetails.Conflict(context, ex.Message); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or DbException)
        {
            logger.LogWarning(ex, "Posted prices could not be checked for fund {FundProfileId}", Meridian.Execution.Logging.LogSanitizer.Sanitize(fundProfileId));
            return Results.Problem("Posted prices could not be checked. Nothing was changed; try again.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>
    /// Composed per request from the same provider registry the valuation run prices from. Without a
    /// price source there is nothing to compare posted marks against, so this returns null instead of
    /// calling every mark "unavailable".
    /// </summary>
    private static ValuationMarkCorrectionService? ResolveValuationMarkCorrectionService(HttpContext context)
        => context.RequestServices.GetService<ValuationMarkCorrectionService>()
            ?? (context.RequestServices.GetService<ProviderRegistry>() is { } providers
                && context.RequestServices.GetService<IManualJournalEntryDraftStore>() is { } drafts
                    ? new ValuationMarkCorrectionService(
                        drafts, new RegisteredHistoricalCloseMarkPriceSource(providers), context.RequestServices.GetService<TimeProvider>())
                    : null);

    private static bool TryReadDate(string? value, out DateOnly date)
        => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
