using System.Text.Json;
using Meridian.Application.DirectLending;
using Meridian.Application.ReferenceRates;
using Meridian.Contracts.Api;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Public reference-rate publishers as connected sources: what each offers, exchange fixings and a
/// pair rate derived from one date's fixings, and the comparison of recorded loan index fixings with
/// a publisher. Every read contacts the publisher on request; nothing is fetched in the background.
/// The only write records loan index fixings through the existing fixing command.
/// </summary>
public static class ReferenceRateEndpoints
{
    private static readonly UserPermission[] ReadPermissions =
    [
        UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster,
        UserPermission.ViewDirectLending, UserPermission.ManageDirectLending,
        UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports,
        UserPermission.AdminMaintenance
    ];

    public static void MapReferenceRateEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup(string.Empty).WithTags("Reference Rates");

        group.MapGet(UiApiRoutes.ReferenceRateSources, (HttpContext context) =>
        {
            var rateSources = context.RequestServices.GetServices<ISecurityRateObservationProvider>()
                .Select(static source => source is IReferenceRateSourceDescriptor descriptor
                    ? new ReferenceRateSourceDto(source.Name, descriptor.DisplayName, ReferenceRateSourceKind.InterestRateFixings,
                        descriptor.RequiresCredential, null, descriptor.Series, descriptor.Notes)
                    : new ReferenceRateSourceDto(source.Name, source.Name, ReferenceRateSourceKind.InterestRateFixings,
                        true, null, [], "Series are addressed by the provider's own identifiers. Units come from the provider's series metadata."));
            var fxSources = context.RequestServices.GetServices<IReferenceFxFixingSource>()
                .Select(static source => source is IReferenceRateSourceDescriptor descriptor
                    ? new ReferenceRateSourceDto(source.Name, source.DisplayName, ReferenceRateSourceKind.ExchangeRateFixings,
                        descriptor.RequiresCredential, source.BaseCurrency, descriptor.Series, descriptor.Notes)
                    : new ReferenceRateSourceDto(source.Name, source.DisplayName, ReferenceRateSourceKind.ExchangeRateFixings,
                        false, source.BaseCurrency, [],
                        $"Reference fixings quoted as units of currency per one {source.BaseCurrency}, once per publishing day. Not a tradable rate."));
            return Results.Json(rateSources.Concat(fxSources).OrderBy(static source => source.Kind).ThenBy(static source => source.Name, StringComparer.Ordinal).ToArray(), jsonOptions);
        })
        .WithName("ListReferenceRateSources")
        .RequireAnyPermission(ReadPermissions)
        .Produces<IReadOnlyList<ReferenceRateSourceDto>>();

        group.MapGet(UiApiRoutes.ReferenceFxFixings, async (string? source, string? currencies, DateOnly? from, DateOnly? to, HttpContext context) =>
            await WithFxSourceAsync(context, source, async fx =>
            {
                if (from is null || to is null)
                    return Results.BadRequest(new { error = "Give a start and an end date." });
                var codes = (currencies ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                return Results.Json(await fx.GetFixingsAsync(codes, from.Value, to.Value, context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }).ConfigureAwait(false))
        .WithName("GetReferenceFxFixings")
        .RequireAnyPermission(ReadPermissions)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<ReferenceFxFixingBatch>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status409Conflict);

        group.MapGet(UiApiRoutes.ReferenceFxResolve, async (string? source, string? from, string? to, DateOnly? date, HttpContext context) =>
            await WithFxSourceAsync(context, source, async fx =>
            {
                if (date is null)
                    return Results.BadRequest(new { error = "Give the date the rate is for." });
                return Results.Json(await ReferenceFxPairResolver.ResolveAsync(fx, from ?? string.Empty, to ?? string.Empty, date.Value, context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }).ConfigureAwait(false))
        .WithName("ResolveReferenceFxRate")
        .RequireAnyPermission(ReadPermissions)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<ReferenceFxResolutionDto>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status409Conflict);

        group.MapGet(UiApiRoutes.DirectLendingPublishedIndexFixings, async (
            string? index, string? provider, string? series, DateOnly? from, DateOnly? to, HttpContext context) =>
            await WithLoanFixingSourceAsync(context, provider, async (loans, rates) =>
            {
                if (from is null || to is null)
                    return Results.BadRequest(new { error = "Give a start and an end date." });
                var review = await PublishedIndexFixingReview.BuildAsync(loans, rates, index ?? string.Empty, series, from.Value, to.Value, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(review, jsonOptions);
            }).ConfigureAwait(false))
        .WithName("ReviewPublishedLoanIndexFixings")
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .Produces<PublishedIndexFixingReviewDto>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status409Conflict);

        group.MapPost(UiApiRoutes.DirectLendingRecordPublishedIndexFixings, async (RecordPublishedIndexFixingsRequest? request, HttpContext context) =>
        {
            if (request is null)
                return Results.BadRequest(new { error = "Name the index, the source and the dates to record." });
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            return await WithLoanFixingSourceAsync(context, request.Provider, async (loans, rates) =>
                Results.Json(await PublishedIndexFixingReview.RecordAsync(loans, rates, request, actor, context.RequestAborted).ConfigureAwait(false), jsonOptions))
                .ConfigureAwait(false);
        })
        .WithName("RecordPublishedLoanIndexFixings")
        .AddEndpointFilter(EndpointAuthorization.Require(UserPermission.ManageDirectLending))
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .Produces<RecordPublishedIndexFixingsResultDto>().Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden).Produces(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> WithFxSourceAsync(HttpContext context, string? name, Func<IReferenceFxFixingSource, Task<IResult>> action)
    {
        var sources = context.RequestServices.GetServices<IReferenceFxFixingSource>().ToArray();
        var source = string.IsNullOrWhiteSpace(name) && sources.Length == 1
            ? sources[0]
            : sources.SingleOrDefault(candidate => string.Equals(candidate.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (source is null && string.IsNullOrWhiteSpace(name) && sources.Length > 1)
            // Publishers fix different rates for the same date, so one is never chosen for the caller.
            return Results.BadRequest(new { error = $"Several exchange-rate fixing sources are connected. Name one: {string.Join(", ", sources.Select(static s => s.Name).Order(StringComparer.Ordinal))}." });
        if (source is null)
            return Results.Conflict(new { error = "No exchange-rate fixing source by that name is connected." });
        return await GuardAsync(() => action(source), "exchange-rate publisher").ConfigureAwait(false);
    }

    private static async Task<IResult> WithLoanFixingSourceAsync(
        HttpContext context, string? provider, Func<IDirectLendingService, ISecurityRateObservationProvider, Task<IResult>> action)
    {
        var loans = context.RequestServices.GetService<IDirectLendingService>();
        if (loans is null)
            return Results.Problem("Direct lending service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
        var source = context.RequestServices.GetServices<ISecurityRateObservationProvider>()
            .SingleOrDefault(candidate => string.Equals(candidate.Name, provider?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (source is null)
            return Results.Conflict(new { error = "No interest-rate fixing source by that name is connected." });
        return await GuardAsync(() => action(loans, source), "rate publisher").ConfigureAwait(false);
    }

    private static async Task<IResult> GuardAsync(Func<Task<IResult>> action, string what)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidDataException
            or Meridian.Core.Exceptions.DataProviderException
            or TimeoutException or TaskCanceledException { InnerException: TimeoutException })
        {
            // A publisher that could not be read is not a publisher with no rates; nothing was recorded.
            return Results.Conflict(new { error = $"The {what} could not be read or returned data that could not be trusted. Nothing was recorded. {exception.Message}" });
        }
    }
}
