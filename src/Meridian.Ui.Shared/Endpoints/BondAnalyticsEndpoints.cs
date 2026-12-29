using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>Read-only, explicitly dated bond analysis. No valuation result grants posting authority.</summary>
public static class BondAnalyticsEndpoints
{
    public static void MapBondAnalyticsEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        jsonOptions = FixedIncomeHttpJson.Options(jsonOptions);
        // Analytics read retained Security Master terms, so the same tenant scope that gates the
        // migration routes applies here; an unscoped request is refused rather than served globally.
        var group = app.MapGroup(string.Empty).RequireWorkstationTenantScope();
        group.MapPost(UiApiRoutes.ReferenceDataBondSettlementConsideration, async (
            BondSettlementConsiderationRequest request,
            HttpContext context, CancellationToken ct) =>
        {
            var service = context.RequestServices.GetService<IBondSettlementConsiderationService>();
            return service is null
                ? Results.Json(new { error = "Bond settlement preparation is unavailable on this host. Configure the retained bond settlement service." }, statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Json(await service.PrepareAsync(request, ct).ConfigureAwait(false), jsonOptions);
        })
            .WithTags("BondAnalytics")
            .WithName("PrepareBondSettlementConsideration")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<BondSettlementPreparationResult>();

        group.MapGet(UiApiRoutes.ReferenceDataBondAnalytics, async (
            Guid securityId,
            [FromQuery] DateTimeOffset asOf,
            [FromQuery] DateOnly? settlementDate,
            [FromQuery] DateTimeOffset? knownAt,
            [FromQuery] long? securityVersion,
            [FromQuery] decimal? cleanPrice,
            [FromQuery(Name = "yield")] decimal? annualYield,
            [FromQuery] string? yieldConvention,
            [FromQuery] Guid? selectionReceiptId,
            [FromQuery] string? priceAccountId,
            [FromQuery] string? calculationVersion,
            [FromQuery] string? observedFixingReceiptIds,
            [FromQuery] bool? independentCheck,
            [FromServices] IBondAnalyticsService service,
            CancellationToken ct) =>
        {
            BondYieldConvention? convention = null;
            if (yieldConvention is not null)
            {
                if (!Enum.TryParse<BondYieldConvention>(yieldConvention, ignoreCase: true, out var parsed)
                    || !Enum.IsDefined(parsed)
                    || !Enum.GetNames<BondYieldConvention>().Contains(yieldConvention, StringComparer.OrdinalIgnoreCase))
                {
                    return Results.BadRequest(new { error = "yieldConvention must be NominalPeriodic, AnnualEffective, or Simple." });
                }
                convention = parsed;
            }

            if (asOf == default || asOf.Offset != TimeSpan.Zero || knownAt?.Offset is { } offset && offset != TimeSpan.Zero)
            {
                return Results.BadRequest(new { error = "asOf and knownAt must be explicit UTC timestamps." });
            }
            if ((cleanPrice.HasValue ? 1 : 0) + (annualYield.HasValue ? 1 : 0) + (selectionReceiptId.HasValue ? 1 : 0) != 1)
            {
                return Results.BadRequest(new { error = "Supply exactly one retained selectionReceiptId, cleanPrice per 100 face, or annual fractional yield." });
            }

            IReadOnlyList<Guid>? fixingIds = null;
            if (!string.IsNullOrWhiteSpace(observedFixingReceiptIds))
            {
                var tokens = observedFixingReceiptIds.Split(',', StringSplitOptions.TrimEntries);
                if (tokens.Length > 64 || tokens.Any(token => !Guid.TryParse(token, out var id) || id == Guid.Empty))
                    return Results.BadRequest(new { error = "observedFixingReceiptIds must contain at most 64 distinct receipt UUIDs." });
                fixingIds = tokens.Select(Guid.Parse).ToArray();
                if (fixingIds.Distinct().Count() != fixingIds.Count)
                    return Results.BadRequest(new { error = "Select each observed fixing receipt once." });
            }

            if (securityVersion is <= 0)
                return Results.BadRequest(new { error = "securityVersion must name a positive retained version." });

            var result = await service.CalculateAsync(new BondAnalyticsRequest(
                securityId, new BondCalculationContext(asOf, settlementDate, knownAt, securityVersion) { ObservedFixingReceiptIds = fixingIds },
                cleanPrice, annualYield, convention)
            {
                SelectionReceiptId = selectionReceiptId,
                PriceAccountId = priceAccountId,
                CalculationVersion = calculationVersion,
                IncludeIndependentCheck = independentCheck == true
            }, ct).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
        })
        .WithTags("BondAnalytics")
        .WithName("GetBondAnalytics")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<BondAnalyticsResult>()
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet(UiApiRoutes.ReferenceDataBondExerciseNotices, async (
            Guid securityId,
            [FromQuery] DateTimeOffset asOf,
            [FromQuery] int? horizonDays,
            [FromQuery] DateTimeOffset? knownAt,
            [FromServices] BondExerciseNoticeReadService service,
            CancellationToken ct) =>
        {
            if (asOf == default || asOf.Offset != TimeSpan.Zero || knownAt?.Offset is { } offset && offset != TimeSpan.Zero)
            {
                return Results.BadRequest(new { error = "asOf and knownAt must be explicit UTC timestamps." });
            }
            var horizon = horizonDays ?? BondExerciseNoticeWatch.DefaultHorizonDays;
            if (horizon is < 1 or > BondExerciseNoticeWatch.MaxHorizonDays)
            {
                return Results.BadRequest(new { error = $"horizonDays must be between 1 and {BondExerciseNoticeWatch.MaxHorizonDays}." });
            }

            var result = await service.GetAsync(securityId, asOf, horizon, knownAt, ct).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
        })
        .WithTags("BondAnalytics")
        .WithName("GetBondExerciseNotices")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<BondExerciseNoticeWatchResult>()
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound);
    }
}
