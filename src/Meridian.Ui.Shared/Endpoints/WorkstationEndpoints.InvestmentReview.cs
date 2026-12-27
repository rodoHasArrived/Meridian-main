using System.Text.Json;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapInvestmentReview(RouteGroupBuilder group)
    {
        group.MapGet("/investment-review", async (HttpContext context, string entity, string account,
            string instrumentRevision, string population, string currency, string family,
            DateOnly asOf, DateTimeOffset cutoff, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var user = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!user.HasTenantScope || string.IsNullOrWhiteSpace(user.Actor) ||
                string.IsNullOrWhiteSpace(user.CompanyId) ||
                (family == "G" && !user.Permissions.HasFlag(UserPermission.ViewDirectLending)) ||
                (family is "F" or "H" && !user.Permissions.HasFlag(UserPermission.ViewReporting)))
                return Results.StatusCode(403);
            var scope = new ReviewScope(user.TenantId!, user.CompanyId, entity, account,
                instrumentRevision, population, currency, family);
            var config = context.RequestServices.GetRequiredService<IConfiguration>();
            try
            {
                var grants = config.GetSection("InvestmentReview:Grants").Get<ReviewGrant[]>() ?? [];
                var reader = context.RequestServices.GetService<ReviewReader>() ?? new ReviewReader(grants, new MeridianReviewSource(context.RequestServices));
                var result = await reader.ReadAsync(user.Actor, scope, asOf, cutoff, ct)
                    .ConfigureAwait(false);
                if (result is null)
                    return Results.NotFound();
                // Keep native decimal literals intact through browser display and JSON re-export.
                var snapshot = result.Snapshot;
                return Results.Json(result with
                {
                    Snapshot = snapshot with { Facts = JsonSerializer.SerializeToElement(snapshot.Facts.GetRawText()) }
                }, JsonSerializerOptions.Web);
            }
            catch (ReviewChangedException)
            {
                return Results.Conflict();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException
                or NotSupportedException or KeyNotFoundException or InvalidOperationException or FormatException or ArithmeticException or ArgumentException or UnauthorizedAccessException)
            {
                return Results.UnprocessableEntity();
            }
        }).WithName("GetInvestmentReview").RequirePermission(UserPermission.ViewTrades);
    }
}
