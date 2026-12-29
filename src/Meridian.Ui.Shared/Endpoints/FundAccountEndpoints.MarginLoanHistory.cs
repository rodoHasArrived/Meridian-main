using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    private const int MarginLoanHistoryDefaultDays = 92;
    private const int MarginLoanHistoryMaximumDays = 366;

    private static void MapMarginLoanHistory(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        MapMarginRateComparison(app, jsonOptions);
        app.MapGet(UiApiRoutes.PortfolioMarginLoanHistory, async (HttpContext context) =>
        {
            if (!HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();

            var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            if (!TryReadMarginLoanDates(context.Request.Query, DateOnly.FromDateTime(now.UtcDateTime), out var from, out var to, out var problem))
                return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var history = await sync.GetMarginLoanHistoryAsync(
                    (fundAccountIds, ct) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, ct),
                    from, to, now, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(history, jsonOptions);
        })
        .WithName("GetMarginLoanHistory").RequirePermission(UserPermission.ViewTrades)
        .WithDescription("Returns the margin loan each linked broker account last reported on each recorded UTC day. Optional from and to are yyyy-MM-dd; the default is the last 92 days and the maximum is 366. Retained sync evidence only; missing days stay missing, and no borrowing rate, average or total is given.")
        .Produces<MarginLoanHistoryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();
    }

    private static bool TryReadMarginLoanDates(
        IQueryCollection query, DateOnly today, out DateOnly from, out DateOnly to, out string? problem)
    {
        from = default;
        to = today;
        problem = "from and to must be dates in the form yyyy-MM-dd.";
        if (query.TryGetValue("to", out var toText) && !TryReadDate(toText.ToString(), out to))
            return false;
        if (query.TryGetValue("from", out var fromText))
        {
            if (!TryReadDate(fromText.ToString(), out from))
                return false;
        }
        else
        {
            from = DateOnly.FromDayNumber(Math.Max(0, to.DayNumber - (MarginLoanHistoryDefaultDays - 1)));
        }

        problem = from > to ? "from must not be after to."
            : to.DayNumber - from.DayNumber >= MarginLoanHistoryMaximumDays
                ? $"The dates may cover at most {MarginLoanHistoryMaximumDays} days."
                : null;
        return problem is null;

        static bool TryReadDate(string text, out DateOnly date)
            => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
