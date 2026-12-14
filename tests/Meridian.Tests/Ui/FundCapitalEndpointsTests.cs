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

    private static readonly object[] StatementMovements =
    [
        new { movementId = "m1", investorId = "investor-a", dealingDate = "2026-01-02", kind = "Subscription", navPerUnit = 10m, cashAmount = 1_000_000m, units = 100_000m },
        new { movementId = "m2", investorId = "investor-b", dealingDate = "2026-07-01", kind = "Subscription", navPerUnit = 10m, cashAmount = 200_000m, units = 20_000m },
        new { movementId = "m3", investorId = "investor-a", dealingDate = "2026-10-01", kind = "Redemption", navPerUnit = 11m, cashAmount = 110_000m, units = 10_000m },
    ];

    private static object StatementRequest(decimal? closingNav) => new
    {
        fundId = "synthetic-fund",
        shareClassId = "class-a",
        currency = "USD",
        periodStart = "2026-06-30",
        periodEnd = "2026-12-31",
        openingNavPerUnit = 10m,
        closingNavPerUnit = closingNav,
        movements = StatementMovements,
    };

    [Fact]
    public async Task DistributionPreview_AllocatesToHoldersOfRecord()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalDistributionPreview, new
        {
            fundId = "synthetic-fund",
            shareClassId = "class-a",
            distributionId = "dist-1",
            currency = "USD",
            recordDate = "2026-12-15",
            paymentDate = "2026-12-22",
            declaredAmount = 11_000m,
            netAssetsAtRecordDate = 1_210_000m,
            movements = StatementMovements,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Allocated", body.RootElement.GetProperty("status").GetString());
        // 110,000 units of record: a 90,000 → 9,000, b 20,000 → 2,000; NAV 11.00 → 10.90.
        var amounts = body.RootElement.GetProperty("lines").EnumerateArray().Select(line => line.GetProperty("amount").GetDecimal()).ToArray();
        Assert.Equal(new[] { 9_000m, 2_000m }, amounts);
        Assert.Equal(10.9m, body.RootElement.GetProperty("navPerUnitAfter").GetDecimal());
    }

    [Fact]
    public async Task InvestorStatementPreview_SeparatesFlowsFromResult_AndBlocksOnMissingNav()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageLedgerReports);
        var client = app.GetTestClient();

        var complete = await client.PostAsJsonAsync(UiApiRoutes.FundCapitalInvestorStatementPreview, StatementRequest(11m));
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        using (var body = JsonDocument.Parse(await complete.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Complete", body.RootElement.GetProperty("status").GetString());
            Assert.Equal(120_000m, body.RootElement.GetProperty("totalInvestmentResult").GetDecimal());
            var a = body.RootElement.GetProperty("lines")[0];
            Assert.Equal("investor-a", a.GetProperty("investorId").GetString());
            Assert.Equal(100_000m, a.GetProperty("investmentResult").GetDecimal());
        }

        var blocked = await client.PostAsJsonAsync(UiApiRoutes.FundCapitalInvestorStatementPreview, StatementRequest(null));
        using (var body = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Blocked", body.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("classClosingValue").ValueKind);
        }
    }

    [Fact]
    public async Task RestatementPreview_ChecksTheRetainedDigest()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports);
        var client = app.GetTestClient();
        var retained = await client.PostAsJsonAsync(UiApiRoutes.FundCapitalInvestorStatementPreview, StatementRequest(11m));
        string digest;
        using (var body = JsonDocument.Parse(await retained.Content.ReadAsStringAsync()))
            digest = body.RootElement.GetProperty("inputDigest").GetString()!;

        var response = await client.PostAsJsonAsync(UiApiRoutes.FundCapitalInvestorStatementRestatementPreview, new
        {
            original = StatementRequest(11m),
            corrected = StatementRequest(10.95m),
            retainedOriginalInputDigest = digest,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.True(body.RootElement.GetProperty("inputsChanged").GetBoolean());
            // a: 90,000 × −0.05 = −4,500; b: 20,000 × −0.05 = −1,000.
            var changes = body.RootElement.GetProperty("changes").EnumerateArray().Select(change => change.GetProperty("closingValueChange").GetDecimal()).ToArray();
            Assert.Equal(new[] { -4_500m, -1_000m }, changes);
        }

        var forged = await client.PostAsJsonAsync(UiApiRoutes.FundCapitalInvestorStatementRestatementPreview, new
        {
            original = StatementRequest(11.5m),
            corrected = StatementRequest(10.95m),
            retainedOriginalInputDigest = digest,
        });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
    }

    [Fact]
    public async Task LiquidityLadderPreview_KeepsCommitmentOutOfCashAndNamesTheShortfall()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalLiquidityLadderPreview, new
        {
            fundId = "synthetic-fund",
            asOf = "2026-12-14",
            horizonEnd = "2027-03-31",
            settledCash = new[] { new { currency = "USD", amount = (decimal?)50_000m, source = "synthetic-bank" } },
            commitments = new[] { new { commitmentId = "commit-a", investorId = "investor-a", currency = "USD", totalCommitment = 500_000m } },
            calls = new[] { new { callId = "call-1", commitmentId = "commit-a", dueDate = "2027-01-15", calledAmount = 100_000m } },
            receipts = new[] { new { receiptId = "rcpt-1", callId = "call-1", receivedDate = "2026-12-10", amount = 80_000m } },
            redemptions = new[] { new { obligationId = "red-1", investorId = "investor-c", currency = "USD", status = "Dealt", paymentDueDate = "2027-01-10", amount = (decimal?)110_000m } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var usd = body.RootElement.GetProperty("currencies")[0];
        Assert.Equal("Complete", usd.GetProperty("status").GetString());
        Assert.Equal(400_000m, usd.GetProperty("uncalled").GetDecimal());
        Assert.Equal(20_000m, usd.GetProperty("calledUnpaid").GetDecimal());
        Assert.Equal(420_000m, usd.GetProperty("unfunded").GetDecimal());
        // 50,000 − 110,000 on 10 Jan = −60,000; + 20,000 owed on the call on 15 Jan = −40,000.
        var rows = usd.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("contractualBalance").GetDecimal()).ToArray();
        Assert.Equal(new[] { 50_000m, -60_000m, -40_000m }, rows);
        Assert.Equal("Contractual", usd.GetProperty("flows")[0].GetProperty("certainty").GetString());
        Assert.Equal(60_000m, usd.GetProperty("gaps")[0].GetProperty("shortfall").GetDecimal());
    }

    [Fact]
    public async Task ClassReturnPreview_LinksMarksAndBlocksOnMissingPrice()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageLedgerReports);
        var client = app.GetTestClient();
        var response = await client.PostAsJsonAsync(UiApiRoutes.FundCapitalClassReturnPreview, new
        {
            fundId = "synthetic-fund",
            shareClassId = "class-a",
            currency = "USD",
            marks = new[]
            {
                new { date = "2026-06-30", navPerUnit = (decimal?)10m, source = "approved" },
                new { date = "2026-09-30", navPerUnit = (decimal?)11m, source = "approved" },
                new { date = "2026-12-15", navPerUnit = (decimal?)10.9m, source = "approved" },
            },
            distributions = new[] { new { distributionId = "dist-1", exDate = "2026-12-15", amountPerUnit = 0.1m } },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Complete", body.RootElement.GetProperty("status").GetString());
            Assert.Equal(0.1m, body.RootElement.GetProperty("cumulativeReturn").GetDecimal());
        }

        var blocked = await client.PostAsJsonAsync(UiApiRoutes.FundCapitalClassReturnPreview, new
        {
            fundId = "synthetic-fund",
            shareClassId = "class-a",
            currency = "USD",
            marks = new[]
            {
                new { date = "2026-06-30", navPerUnit = (decimal?)10m, source = "approved" },
                new { date = "2026-12-31", navPerUnit = (decimal?)null, source = "pending" },
            },
        });
        using (var body = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Blocked", body.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("cumulativeReturn").ValueKind);
        }

        var single = await client.PostAsJsonAsync(UiApiRoutes.FundCapitalClassReturnPreview, new
        {
            fundId = "synthetic-fund",
            shareClassId = "class-a",
            currency = "USD",
            marks = new[] { new { date = "2026-06-30", navPerUnit = (decimal?)10m, source = "approved" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, single.StatusCode);
    }

    [Fact]
    public async Task SleeveRebalancePreview_NetsSleevesAndScalesPurchasesToSettledCash()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalSleeveRebalancePreview, new
        {
            parentScopeId = "synthetic-account",
            currency = "USD",
            settledCash = 5_000m,
            buyingPower = 40_000m,
            sleeves = new[]
            {
                new { sleeveId = "momentum", capital = 60_000m, targets = new[] { new { symbol = "AAPL", weight = 0.5m } } },
                new { sleeveId = "value", capital = 40_000m, targets = new[] { new { symbol = "AAPL", weight = 0.25m } } },
            },
            holdings = new[] { new { symbol = "AAPL", quantity = 100m } },
            prices = new[] { new { symbol = "AAPL", price = 200m } },
            workingOrders = new[] { new { orderId = "ord-1", symbol = "AAPL", side = "Buy", remainingQuantity = 10m, limitPrice = 100m } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        // Momentum 30,000 / 200 = 150, value 10,000 / 200 = 50: target 200. Held 100 + working 10: buy 90 = 18,000.
        var line = body.RootElement.GetProperty("lines")[0];
        Assert.Equal("Proposed", line.GetProperty("status").GetString());
        Assert.Equal("Buy", line.GetProperty("side").GetString());
        Assert.Equal(200m, line.GetProperty("targetQuantity").GetDecimal());
        Assert.Equal(90m, line.GetProperty("proposedQuantity").GetDecimal());
        // Settled 5,000 less the working buy's 10 × 100 = 4,000 available: 4,000 / 18,000 of 90 = 20.
        Assert.Equal(20m, line.GetProperty("fundedQuantity").GetDecimal());
        var funding = body.RootElement.GetProperty("funding");
        Assert.Equal("Shortfall", funding.GetProperty("status").GetString());
        Assert.Equal(14_000m, funding.GetProperty("shortfall").GetDecimal());
        Assert.Equal(40_000m, funding.GetProperty("buyingPower").GetDecimal());
    }

    [Fact]
    public async Task SleeveRebalancePreview_RefusesWeightsThatNeedFinancing()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalSleeveRebalancePreview, new
        {
            parentScopeId = "synthetic-account",
            currency = "USD",
            settledCash = 5_000m,
            sleeves = new[] { new { sleeveId = "momentum", capital = 60_000m, targets = new[] { new { symbol = "AAPL", weight = 1.5m } } } },
            prices = new[] { new { symbol = "AAPL", price = 200m } },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("financing", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OutOfRangeMagnitudes_AreABadRequestNotAServerError()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports);
        var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.FundCapitalDistributionPreview, new
        {
            fundId = "synthetic-fund",
            shareClassId = "class-a",
            distributionId = "dist-1",
            currency = "USD",
            recordDate = "2026-12-15",
            paymentDate = "2026-12-22",
            declaredAmount = 10_000_000_000_000_000m,
            movements = new[]
            {
                new { movementId = "m1", investorId = "investor-a", dealingDate = "2026-01-02", kind = "Subscription", navPerUnit = 1m, cashAmount = 10_000_000_000_000m, units = 10_000_000_000_000m },
            },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(UiApiRoutes.FundCapitalAllocationPreview)]
    [InlineData(UiApiRoutes.FundCapitalDealingStrikePreview)]
    [InlineData(UiApiRoutes.FundCapitalSleeveReservationPreview)]
    [InlineData(UiApiRoutes.FundCapitalSleeveRebalancePreview)]
    [InlineData(UiApiRoutes.FundCapitalDistributionPreview)]
    [InlineData(UiApiRoutes.FundCapitalInvestorStatementPreview)]
    [InlineData(UiApiRoutes.FundCapitalInvestorStatementRestatementPreview)]
    [InlineData(UiApiRoutes.FundCapitalLiquidityLadderPreview)]
    [InlineData(UiApiRoutes.FundCapitalClassReturnPreview)]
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
