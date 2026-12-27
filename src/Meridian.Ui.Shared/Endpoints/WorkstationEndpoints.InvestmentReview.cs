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
                string.IsNullOrWhiteSpace(user.CompanyId))
                return Results.StatusCode(403);
            var scope = new ReviewScope(user.TenantId!, user.CompanyId, entity, account,
                instrumentRevision, population, currency, family);
            var config = context.RequestServices.GetRequiredService<IConfiguration>();
            try
            {
                var grants = config.GetSection("InvestmentReview:Grants").Get<ReviewGrant[]>() ?? [];
                var result = await new ReviewReader(grants).ReadAsync(user.Actor, scope, asOf, cutoff, ct)
                    .ConfigureAwait(false);
                return result is null ? Results.NotFound() : Results.Json(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException
                or ArithmeticException or ArgumentException or UnauthorizedAccessException)
            {
                return Results.UnprocessableEntity();
            }
        }).WithName("GetInvestmentReview").RequirePermission(UserPermission.ViewTrades);
    }
}
