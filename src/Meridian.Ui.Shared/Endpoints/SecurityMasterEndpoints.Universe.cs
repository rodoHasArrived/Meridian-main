using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class SecurityMasterEndpoints
{
    /// <summary>The securities that existed on a date, as known at a time (default now).</summary>
    private static void MapSecurityUniverse(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(UiApiRoutes.SecurityMasterUniverse, async (
            DateOnly activeOn, DateTimeOffset? knownOn, string? assetClass, Guid? after, int? take,
            [FromServices] ISecurityMasterQueryService queryService, CancellationToken ct) =>
        {
            if (queryService is not ISecurityUniverseReader reader)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (after is not null && knownOn is null)
                return Results.BadRequest(new { error = "Repeat the first page's knownOnUtc as knownOn to read the next page." });
            if (knownOn > DateTimeOffset.UtcNow)
                return Results.BadRequest(new { error = "The known-on time is in the future." });

            try
            {
                return Results.Json(await reader.ReadUniverseAsync(new(
                    AppliedOn.StartOf(activeOn), knownOn is { } at ? new KnownOn(at) : KnownOn.Now(), assetClass, after,
                    take ?? SecurityUniverseRequest.DefaultTake), ct).ConfigureAwait(false), jsonOptions);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = EndpointHelpers.RefusalDetail(exception) });
            }
            catch (NotSupportedException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        })
        .WithName("GetSecurityMasterUniverse")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityUniversePage>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status503ServiceUnavailable);
    }
}
