using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>Whole-unit allocation over HTTP, through the real table reader, allocator and solver with synthetic inputs.</summary>
public sealed class WholeUnitAllocationEndpointsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 21, 0, 0, TimeSpan.Zero);
    private const string Table = "asset, weight, price\nA, 80%, 300\n# B is quoted as a fraction\nB, 0.2, 90";

    private static WholeUnitAllocationPreviewRequest Request(string table = Table) =>
        new("usd", 1_000m, table) { PricesAsOf = Now.AddHours(-1), MaximumPriceAgeHours = 24m };

    [Fact]
    public async Task Preview_AllocatesWholeQuantities_BesideSimpleRounding()
    {
        var result = await PreviewAsync(Request());

        Assert.Equal("Optimal", result.Status);
        Assert.True(result.IsUsable, string.Join(" ", result.Diagnostics));
        Assert.Equal("USD", result.Currency);
        Assert.Equal(Now, result.EvaluatedAt);
        // Three A and one B miss by 100 + 110 with 10 left; rounding down to two and two misses by 440.
        Assert.Equal([3m, 1m], result.Plan!.Lines.Select(static line => line.TradeQuantity));
        Assert.Equal(220m, result.Plan.TrackingCost);
        Assert.Equal(440m, result.Comparison.Single(static plan => plan.Method == "RoundDown").TrackingCost);
        Assert.StartsWith("HiGHS", result.Solver, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preview_ReadsEveryOptionalColumn()
    {
        var result = await PreviewAsync(Request("""
            Asset, Weight, Price, Held, Bid, Ask, Increment, Multiplier, Min, Max, Accrued, Fee per unit, Fee rate, Minimum fee, Order fee, Purchase tax, Gain tax, Cost, Settles, Price time
            OLD, 0, 100, 10, 99, 101, 1, 1, , , 2, 0, 0, 5, 1, , 20%, 60, 2026-12-23, 2026-12-22T20:00:00Z
            NEW, 50%, 100, , 99, 101, 1, 1, 1, 6, , 0.01, 0.1%, , , 0.5%, , , 2026-12-24, 2026-12-22T15:00:00-05:00
            """) with { AvailableCash = 0m, AllowSales = true, SaleProceedsFundPurchases = true, PricesAsOf = null });

        Assert.True(result.IsUsable, string.Join(" ", result.Diagnostics));
        var old = result.Plan!.Lines[0];
        // Ten at 99 with 2 accrued; tax is 20% of (99 - 60) each; the 5 minimum and 1 order charge apply.
        Assert.Equal((-10m, 6m, 10m, 78m), (old.TradeQuantity, old.Fee, old.SpreadCost, old.Tax));
        Assert.Equal(926m, result.Plan.SaleCash);
        // The purchase settles a day later, so it can use those proceeds.
        Assert.Equal(5m, result.Plan.Lines[1].TradeQuantity);
    }

    [Theory]
    [InlineData("asset, weight\nA, 1", "missing the \"price\" column")]
    [InlineData("asset, weight, price, colour\nA, 1, 10, red", "\"colour\" is not a known column")]
    [InlineData("asset, weight, price, price\nA, 1, 10, 10", "appears more than once")]
    [InlineData("asset, weight, price\nA, 100%, 1,000", "without thousands separators")]
    [InlineData("asset, weight, price\nA, lots, 10", "\"lots\" is not a valid weight")]
    [InlineData("asset, weight, price\nA, 1,", "Line 2 has no price")]
    [InlineData("asset, weight, price, price time\nA, 1, 10, 2026-12-22T20:00:00", "with an offset")]
    [InlineData("asset, weight, price, settles\nA, 1, 10, 23/12/2026", "YYYY-MM-DD")]
    [InlineData("asset, weight, price", "at least one asset")]
    public async Task Preview_NamesWhatToFixInTheTable(string table, string expected)
    {
        var result = await PreviewAsync(Request(table));

        Assert.Equal("InvalidProblem", result.Status);
        Assert.Null(result.Plan);
        Assert.Contains(expected, string.Join(" ", result.Diagnostics), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preview_MeasuresPriceAgeFromTheHostClock()
    {
        var stale = await PreviewAsync(Request() with { PricesAsOf = Now.AddHours(-30) });
        Assert.Equal("InvalidProblem", stale.Status);
        Assert.Contains("30 hours before evaluation; the limit is 24", string.Join(" ", stale.Diagnostics), StringComparison.Ordinal);

        var unlimited = await PreviewAsync(Request() with { MaximumPriceAgeHours = null });
        Assert.Contains("accept unchecked prices explicitly", string.Join(" ", unlimited.Diagnostics), StringComparison.Ordinal);

        var accepted = await PreviewAsync(Request() with { PricesAsOf = null, MaximumPriceAgeHours = null, AcceptUncheckedPrices = true });
        Assert.True(accepted.IsUsable);
        Assert.Contains(accepted.Assumptions, static text => text.Contains("not checked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preview_WithoutPermission_IsForbidden()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewMarketData);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.PortfolioWholeUnitAllocationPreview, Request());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static async Task<WholeUnitAllocationPreviewResult> PreviewAsync(WholeUnitAllocationPreviewRequest request)
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.PortfolioWholeUnitAllocationPreview, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<WholeUnitAllocationPreviewResult>())!;
    }

    private static async Task<WebApplication> CreateAppAsync(UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        builder.Services.AddRateLimiter(static options => options.AddFixedWindowLimiter(UiEndpoints.MutationRateLimitPolicy, static limit =>
        {
            limit.PermitLimit = 1_000;
            limit.Window = TimeSpan.FromMinutes(1);
        }));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "whole-unit-test-tenant";
            await next();
        });
        app.UseRateLimiter();
        app.MapWholeUnitAllocationEndpoints(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await app.StartAsync();
        return app;
    }
}
