using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>Fund capital previews over HTTP: authorization, string enums and fail-closed refusals.</summary>
public sealed class FundCapitalEndpointsTests
{
    [Fact]
    public async Task DealingPreview_StrikesSubscriptionAtExistingNav()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalDealingStrikePreview, new
        {
            fundId = "synthetic-fund",
            shareClassId = "class-a",
            currency = "USD",
            dealingDate = "2026-11-30",
            valuationDate = "2026-11-30",
            inceptionNavPerUnit = 10m,
            valuation = new[] { new { lineId = "investments", kind = "Asset", amount = 1_000_000m, source = "synthetic" } },
            holdings = new[] { new { investorId = "investor-a", units = 100_000m } },
            orders = new[] { new { orderId = "sub-1", investorId = "investor-b", kind = "Subscription", cashAmount = 200_000m, cashStatus = "Confirmed" } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Struck", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(10m, body.RootElement.GetProperty("navPerUnit").GetDecimal());
        Assert.Equal(120_000m, body.RootElement.GetProperty("unitsAfter").GetDecimal());
        Assert.Equal("Dealt", body.RootElement.GetProperty("orders")[0].GetProperty("outcome").GetString());
        Assert.Equal(64, body.RootElement.GetProperty("inputDigest").GetString()!.Length);
    }

    [Fact]
    public async Task DealingPreview_WithMissingMark_ReturnsBlockedWithNullNav()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageLedgerReports);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalDealingStrikePreview, new
        {
            fundId = "synthetic-fund",
            shareClassId = "class-a",
            currency = "USD",
            dealingDate = "2026-11-30",
            valuationDate = "2026-11-30",
            inceptionNavPerUnit = 10m,
            valuation = new object[]
            {
                new { lineId = "listed", kind = "Asset", amount = (decimal?)600_000m, source = "synthetic" },
                new { lineId = "private", kind = "Asset", amount = (decimal?)null, source = "synthetic" },
            },
            holdings = new[] { new { investorId = "investor-a", units = 100_000m } },
            orders = Array.Empty<object>(),
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Blocked", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("navPerUnit").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("netAssetsBefore").ValueKind);
    }

    [Fact]
    public async Task AllocationPreview_ConservesTheSource()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalAllocationPreview, new
        {
            sourceId = "expense-1",
            amount = 100m,
            currency = "USD",
            basisKind = "units-held",
            participants = new[] { new { participantId = "a", basis = 1m }, new { participantId = "b", basis = 1m }, new { participantId = "c", basis = 1m } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var amounts = body.RootElement.GetProperty("lines").EnumerateArray().Select(line => line.GetProperty("allocatedAmount").GetDecimal()).ToArray();
        Assert.Equal(new[] { 33.34m, 33.33m, 33.33m }, amounts);
    }

    [Fact]
    public async Task SleevePreview_RefusesOverReservation()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalSleeveReservationPreview, new
        {
            parentScopeId = "synthetic-portfolio",
            currency = "USD",
            settledCash = 100_000m,
            budgets = new[] { new { sleeveId = "a", budgetAmount = 60_000m }, new { sleeveId = "b", budgetAmount = 60_000m } },
            requests = new[]
            {
                new { requestId = "r-a", sleeveId = "a", amount = 60_000m, requestedAt = "2026-12-01T14:00:00Z" },
                new { requestId = "r-b", sleeveId = "b", amount = 60_000m, requestedAt = "2026-12-01T14:01:00Z" },
            },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(60_000m, body.RootElement.GetProperty("totalReserved").GetDecimal());
        Assert.Equal("RefusedParentCash", body.RootElement.GetProperty("decisions")[1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task InvalidRequest_IsABadRequest()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalAllocationPreview, new
        {
            sourceId = "expense-1",
            amount = 100m,
            currency = "USD",
            basisKind = "units-held",
            participants = new[] { new { participantId = "a", basis = 0m } },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(UiApiRoutes.FundCapitalAllocationPreview)]
    [InlineData(UiApiRoutes.FundCapitalDealingStrikePreview)]
    [InlineData(UiApiRoutes.FundCapitalSleeveReservationPreview)]
    public async Task CallerWithoutPermission_IsForbidden(string route)
    {
        await using var app = await CreateAppAsync(UserPermission.ViewMarketData);
        var response = await app.GetTestClient().PostAsJsonAsync(route, new { });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static async Task<WebApplication> CreateAppAsync(UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "fund-capital-test-tenant";
            await next();
        });
        app.MapFundCapitalEndpoints(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await app.StartAsync();
        return app;
    }
}
