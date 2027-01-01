using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Theory]
    [InlineData("110.00000000000000000000000000001")]
    [InlineData("\"110.00000000000000000000000000001\"")]
    [InlineData("1e-29")]
    [InlineData("\"1,100\"")]
    [InlineData("\"110-\"")]
    [InlineData("\" 110\"")]
    [InlineData("\"1.1e2\"")]
    public async Task AssetLiabilityRejectsInexactOrInvalidPaymentsBeforeRetainingRuns(string token)
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        var client = app.GetTestClient();
        var profile = new AlmLiabilityProfileDto("payments", "Payments", "v1", "synthetic", [],
            [new("y1", fixture.Date.AddYears(1), "USD", 110m, AlmLiabilityBasis.Contractual, "Payment")]);
        var analysis = new AssetLiabilityAnalysisRequest(fixture.Context, profile, [new("USD", 100m, "statement")],
            null, fixture.Date.AddYears(1), AlmBucketFrequency.Monthly)
        { RunId = "precision" };
        var dedication = new AssetLiabilityDedicationRequest(fixture.Context, profile, "USD", analysis.OpeningLiquidity, [], analysis.HorizonEnd)
        { RunId = "precision" };

        async Task RejectAsync<T>(string path, T request)
        {
            var body = JsonSerializer.SerializeToNode(request, BondWorkflowEndpointsTests.Transport)!;
            body["liabilities"]!["flows"]![0]!["amount"] = System.Text.Json.Nodes.JsonNode.Parse(token);
            using var content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            using var rejected = await client.PostAsync(path, content);
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await rejected.Content.ReadAsStringAsync()).Should().Contain("exact decimal");
            using var missing = await client.GetAsync(path + "/precision");
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await RejectAsync(fixture.Route + "/asset-liability", analysis);
        await RejectAsync(fixture.Route + "/asset-liability-dedication", dedication);
    }

    [Theory]
    [InlineData("1.1e2")]
    [InlineData("\"110\"")]
    [InlineData("110")]
    public async Task AssetLiabilityAnalysisIsRetainedImmutableListedAndComparableThroughTheAccountRoute(string token)
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        var client = app.GetTestClient();
        var profile = new AlmLiabilityProfileDto("synthetic-obligations", "Synthetic obligations", "v1", "synthetic fixture", [],
            [new("y1", fixture.Date.AddYears(1), "USD", 110m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var request = new AssetLiabilityAnalysisRequest(fixture.Context, profile, [new("USD", 0m, "synthetic statement")],
            new AlmLiabilityDiscountDto(FlatAnnualEffectiveRate: 0.10m, Currency: "USD", AssumptionLabel: "Synthetic 10% liability rate"),
            fixture.Date.AddYears(1), AlmBucketFrequency.Quarterly)
        { RunId = "alm-endpoint-1" };

        var body = JsonSerializer.SerializeToNode(request, BondWorkflowEndpointsTests.Transport)!;
        body["liabilities"]!["flows"]![0]!["amount"] = System.Text.Json.Nodes.JsonNode.Parse(token);
        using var content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        using var analyzed = await client.PostAsync(fixture.Route + "/asset-liability", content);
        analyzed.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var json = JsonDocument.Parse(await analyzed.Content.ReadAsStringAsync()))
        {
            json.RootElement.GetProperty("runId").GetString().Should().Be("alm-endpoint-1");
            json.RootElement.GetProperty("scope").GetProperty("accountId").GetString().Should().Be(fixture.Scope.AccountId);
            var flow = json.RootElement.GetProperty("liabilities")[0];
            flow.GetProperty("amount").GetString().Should().Be("110");
            decimal.Parse(flow.GetProperty("presentValue").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                .Should().BeApproximately(100m, 0.0000001m, "110 discounted one year (365 days) at 10% annual effective");
        }

        var original = await client.GetStringAsync(fixture.Route + "/asset-liability/alm-endpoint-1");
        using var retry = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", request, BondWorkflowEndpointsTests.Transport);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        using var conflict = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", request with
        { Liabilities = profile with { Version = "v2" } }, BondWorkflowEndpointsTests.Transport);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetStringAsync(fixture.Route + "/asset-liability/alm-endpoint-1")).Should().Be(original);

        using var revised = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", request with
        {
            Liabilities = profile with { Version = "v2", Flows = [profile.Flows[0] with { Amount = 121m }] },
            RunId = "alm-endpoint-2"
        }, BondWorkflowEndpointsTests.Transport);
        revised.StatusCode.Should().Be(HttpStatusCode.OK);

        using var history = JsonDocument.Parse(await client.GetStringAsync(fixture.Route + "/asset-liability"));
        history.RootElement.EnumerateArray().Select(row => row.GetProperty("runId").GetString())
            .Should().BeEquivalentTo(["alm-endpoint-1", "alm-endpoint-2"]);
        using var comparison = JsonDocument.Parse(await client.GetStringAsync(fixture.Route + "/asset-liability/alm-endpoint-1/compare/alm-endpoint-2"));
        comparison.RootElement.GetProperty("liabilityProfileChanged").GetBoolean().Should().BeTrue();
        comparison.RootElement.GetProperty("holdingsChanged").GetBoolean().Should().BeFalse();
        var attribution = comparison.RootElement.GetProperty("surplusAttribution")[0];
        // This fixture's bond has no discount curve, so its value is unavailable. The route must say so, not attribute a partial change.
        attribution.GetProperty("isAvailable").GetBoolean().Should().BeFalse();
        attribution.GetProperty("effects").GetArrayLength().Should().Be(0);
        attribution.GetProperty("notes")[0].GetString().Should().Contain("holding has no retained economic value");
        using var missing = await client.GetAsync(fixture.Route + "/asset-liability/unknown-run");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AssetLiabilityResilienceAndSecondCurrencyBasis_AreReturnedAndReopenedThroughTheAccountRoute()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        var client = app.GetTestClient();
        var profile = new AlmLiabilityProfileDto("two-currencies", "Synthetic obligations", "v1", "synthetic fixture", [],
        [
            new("usd", fixture.Date.AddYears(1), "USD", 110m, AlmLiabilityBasis.Contractual, "Scheduled payment"),
            new("eur", fixture.Date.AddYears(1), "EUR", 103m, AlmLiabilityBasis.Contractual, "Scheduled payment")
        ]);
        var request = new AssetLiabilityAnalysisRequest(fixture.Context, profile, [new("USD", 0m, "synthetic statement"), new("EUR", 120m, "synthetic statement", 5m)],
            new AlmLiabilityDiscountDto(FlatAnnualEffectiveRate: 0.10m, Currency: "USD", AssumptionLabel: "Synthetic USD rate"),
            fixture.Date.AddYears(1), AlmBucketFrequency.Quarterly)
        {
            RunId = "alm-two-currencies",
            AdditionalLiabilityDiscounts = [new(FlatAnnualEffectiveRate: 0.03m, Currency: "EUR", AssumptionLabel: "Synthetic EUR rate")]
        };

        using var analyzed = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", request, BondWorkflowEndpointsTests.Transport);
        analyzed.StatusCode.Should().Be(HttpStatusCode.OK, await analyzed.Content.ReadAsStringAsync());
        using var reopened = JsonDocument.Parse(await client.GetStringAsync(fixture.Route + "/asset-liability/alm-two-currencies"));
        var result = reopened.RootElement.GetProperty("result");
        result.GetProperty("additionalLiabilityDiscounts")[0].GetProperty("currency").GetString().Should().Be("EUR");
        var eur = result.GetProperty("fundingResilience").EnumerateArray().Single(r => r.GetProperty("currency").GetString() == "EUR");
        eur.GetProperty("status").GetString().Should().Be("Funded");
        decimal.Parse(eur.GetProperty("headroom").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(12m, "120 - 103 leaves 17, which is 12 above the reserve of 5");
        eur.GetProperty("fundedWithoutReceipts").GetBoolean().Should().BeTrue();
        decimal.Parse(result.GetProperty("economicPositions").EnumerateArray().Single(p => p.GetProperty("currency").GetString() == "EUR")
            .GetProperty("liabilityValue").GetString()!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(100m);
    }

    [Fact]
    public async Task DedicatedFundingProposal_IsSolvedRetainedImmutableAndListedThroughTheAccountRoute()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        var client = app.GetTestClient();
        var profile = new AlmLiabilityProfileDto("synthetic-obligations", "Synthetic obligations", "v1", "synthetic fixture", [],
            [new("y2", fixture.Date.AddYears(2), "USD", 105m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var request = new AssetLiabilityDedicationRequest(fixture.Context, profile, "USD", [new("USD", 0m, "synthetic statement")],
            [new(fixture.Security, 100m)], fixture.Date.AddYears(2), IncludeExistingHoldings: false)
        { RunId = "dedication-endpoint-1" };

        using var proposed = await client.PostAsJsonAsync(fixture.Route + "/asset-liability-dedication", request, BondWorkflowEndpointsTests.Transport);
        proposed.StatusCode.Should().Be(HttpStatusCode.OK, await proposed.Content.ReadAsStringAsync());
        using (var json = JsonDocument.Parse(await proposed.Content.ReadAsStringAsync()))
        {
            json.RootElement.GetProperty("status").GetString().Should().Be("Proposed");
            // The 2-year 5% candidate pays 5 then 105 per 100; with no reinvestment 110 per 100 funds 105,
            // so 105 / 110 × 100 face at a stated price of 100 costs 95.4545… of new money.
            decimal.Parse(json.RootElement.GetProperty("newMoney").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                .Should().BeApproximately(105m / 110m * 100m, 0.001m);
        }

        var original = await client.GetStringAsync(fixture.Route + "/asset-liability-dedication/dedication-endpoint-1");
        using var retry = await client.PostAsJsonAsync(fixture.Route + "/asset-liability-dedication", request, BondWorkflowEndpointsTests.Transport);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        using var conflict = await client.PostAsJsonAsync(fixture.Route + "/asset-liability-dedication", request with
        { MaxPurchaseCost = 1m }, BondWorkflowEndpointsTests.Transport);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetStringAsync(fixture.Route + "/asset-liability-dedication/dedication-endpoint-1")).Should().Be(original);

        using var history = JsonDocument.Parse(await client.GetStringAsync(fixture.Route + "/asset-liability-dedication"));
        history.RootElement.EnumerateArray().Select(row => row.GetProperty("runId").GetString()).Should().Equal("dedication-endpoint-1");
        using var missing = await client.GetAsync(fixture.Route + "/asset-liability-dedication/unknown-run");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Scenario_BorrowerArrangement_ModelsFeesAndDebtServiceAndReopensExactInputs()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        using var client = app.GetTestClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var date = fixture.Date;
        var definition = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateBullet, "Synthetic borrower",
            "USD", date, date.AddYears(2), 100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
            new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
            Fees: [new("origination", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)],
            Perspective: ArrangementPerspective.Borrower);
        var request = new AssetLiabilityAnalysisRequest(fixture.Context, null, [new("USD", 10_000m, "synthetic settled statement")],
            new AlmLiabilityDiscountDto(FlatAnnualEffectiveRate: 0m, Currency: "USD", AssumptionLabel: "Synthetic zero-rate comparison"),
            definition.MaturityDate, AlmBucketFrequency.Annual)
        { RunId = "alm-borrower-v1", ArrangementDefinition = definition };
        var path = fixture.Route + "/asset-liability";

        var simultaneous = await Task.WhenAll(
            client.PostAsJsonAsync(path, request, BondWorkflowEndpointsTests.Transport, ct),
            client.PostAsJsonAsync(path, request, BondWorkflowEndpointsTests.Transport, ct));
        using var response = simultaneous[0];
        using var retry = simultaneous[1];
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        retry.StatusCode.Should().Be(HttpStatusCode.OK, await retry.Content.ReadAsStringAsync(ct));
        (await retry.Content.ReadAsStringAsync(ct)).Should().Be(await response.Content.ReadAsStringAsync(ct));
        var result = (await response.Content.ReadFromJsonAsync<AssetLiabilityAnalysisResult>(BondWorkflowEndpointsTests.Transport, ct))!;
        var evidence = result.ArrangementLiability!;
        evidence.Profile.Flows.Select(f => (f.PaymentDate, f.Category, f.Amount)).Should().Equal(
            (date, "Fee", (decimal?)1_000m),
            (date.AddYears(1), "Interest", (decimal?)6_000m),
            (date.AddYears(2), "Interest", (decimal?)6_000m),
            (date.AddYears(2), "Principal", (decimal?)100_000m));
        result.Liabilities.Should().OnlyContain(f => f.Currency == "USD" && f.Basis == AlmLiabilityBasis.Projected);
        result.Ladders.Single(l => l.Currency == "USD").Buckets.Select(b => b.KnownLiabilityPayments)
            .Should().Equal(1_000m, 6_000m, 106_000m);
        result.EconomicPositions.Single(p => p.Currency == "USD").LiabilityValue.Should().Be(113_000m);
        evidence.ProjectionEvidence.SourceTermsHash.Should().Be(evidence.DefinitionHash);

        var original = await client.GetStringAsync(path + "/" + request.RunId, ct);
        var retained = JsonSerializer.Deserialize<AssetLiabilityAnalysisSnapshotDto>(original, BondWorkflowEndpointsTests.Transport)!;
        retained.Request.ArrangementDefinition.Should().BeEquivalentTo(definition);
        retained.Request.Liabilities.Should().BeNull();
        retained.Result.ArrangementLiability.Should().BeEquivalentTo(evidence);

        var malformed = System.Text.Json.JsonSerializer.SerializeToNode(request, BondWorkflowEndpointsTests.Transport)!;
        malformed["arrangementDefinition"]!["rateRevisions"] = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["effectiveDate"] = date.AddYears(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), ["reason"] = "missing rate" });
        Action read = () => System.Text.Json.JsonSerializer.Deserialize<AssetLiabilityAnalysisRequest>(
            malformed.ToJsonString(), BondWorkflowEndpointsTests.Transport);
        read.Should().Throw<System.Text.Json.JsonException>();

        var changed = request with { ArrangementDefinition = definition with { FixedRate = 7m } };
        using var conflict = await client.PostAsJsonAsync(path, changed, BondWorkflowEndpointsTests.Transport, ct);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var changedResponse = await client.PostAsJsonAsync(path, changed with { RunId = "alm-borrower-v2" }, BondWorkflowEndpointsTests.Transport, ct);
        changedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var changedResult = (await changedResponse.Content.ReadFromJsonAsync<AssetLiabilityAnalysisResult>(BondWorkflowEndpointsTests.Transport, ct))!;
        changedResult.EconomicPositions.Single(p => p.Currency == "USD").LiabilityValue.Should().Be(115_000m);
        (await client.GetStringAsync(path + "/" + request.RunId, ct)).Should().Be(original);
    }

    [Theory]
    [InlineData("annual", HttpStatusCode.UnprocessableEntity, "Annual opening-balance fees")]
    [InlineData("call", HttpStatusCode.UnprocessableEntity, "without call provisions")]
    [InlineData("lender", HttpStatusCode.UnprocessableEntity, "fixed-rate borrower terms")]
    [InlineData("floating", HttpStatusCode.UnprocessableEntity, "fixed-rate borrower terms")]
    [InlineData("negative", HttpStatusCode.UnprocessableEntity, "Borrower receipts")]
    [InlineData("adjusted", HttpStatusCode.UnprocessableEntity, "unadjusted dates")]
    [InlineData("future", HttpStatusCode.UnprocessableEntity, "on or before the analysis date")]
    [InlineData("both", HttpStatusCode.BadRequest, "exactly one liability source")]
    public async Task Scenario_UnsupportedBorrowerArrangement_RefusesBeforeRetention(string variant, HttpStatusCode status, string reason)
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        using var client = app.GetTestClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var date = fixture.Date;
        var definition = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateBullet, "Synthetic borrower",
            "USD", date, date.AddYears(2), 100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
            new(ArrangementRepaymentKind.Bullet), FixedRate: 6m, Perspective: ArrangementPerspective.Borrower);
        definition = variant switch
        {
            "annual" => definition with
            {
                Fees = [new("annual", ArrangementFeeKind.AnnualOpeningBalance, ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods, 1m)]
            },
            "call" => definition with { Calls = [new(date.AddYears(1), 100m)] },
            "lender" => definition with { Perspective = ArrangementPerspective.Lender },
            "floating" => definition with { Floating = new("Synthetic index", 2m), FixedRate = null },
            "negative" => definition with { FixedRate = -6m },
            "adjusted" => definition with { Conventions = ScheduleConventionTerms.Empty with { BusinessDayConvention = "Preceding" } },
            "future" => definition with { StartDate = date.AddDays(1) },
            _ => definition
        };
        var manual = variant == "both" ? new AlmLiabilityProfileDto("manual", "Manual", "v1", "Synthetic", [], []) : null;
        var request = new AssetLiabilityAnalysisRequest(fixture.Context, manual, [], null, definition.MaturityDate)
        { RunId = "blocked-arrangement", ArrangementDefinition = definition };

        var path = fixture.Route + "/asset-liability";
        using var response = await client.PostAsJsonAsync(path, request, BondWorkflowEndpointsTests.Transport, ct);
        response.StatusCode.Should().Be(status);
        (await response.Content.ReadAsStringAsync(ct)).Should().Contain(reason);
        using var retained = await client.GetAsync(path + "/" + request.RunId, ct);
        retained.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task FundingStresses_AreReturnedRetainedWithTheirDefinitionAndInvalidStressesAreRefusedBeforeRetention()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        var client = app.GetTestClient();
        var profile = new AlmLiabilityProfileDto("synthetic-withdrawals", "Synthetic withdrawals", "v1", "synthetic projection file",
            ["Synthetic withdrawal assumption"],
            [new("w1", fixture.Date.AddMonths(6), "USD", 100m, AlmLiabilityBasis.Projected, "Expected withdrawal")]);
        var request = new AssetLiabilityAnalysisRequest(fixture.Context, profile, [new("USD", 120m, "synthetic statement")],
            null, fixture.Date.AddYears(1), AlmBucketFrequency.Quarterly)
        {
            RunId = "alm-stress-1",
            FundingStresses = [new("withdrawal surge", ProjectedLiabilityIncreasePercent: 50m)]
        };

        using var analyzed = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", request, BondWorkflowEndpointsTests.Transport);
        analyzed.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var json = JsonDocument.Parse(await analyzed.Content.ReadAsStringAsync()))
        {
            var stress = json.RootElement.GetProperty("fundingStresses")[0];
            stress.GetProperty("methodologyVersion").GetString().Should().Be("alm-funding-stress-v1");
            stress.GetProperty("definition").GetProperty("name").GetString().Should().Be("withdrawal surge");
            var usd = stress.GetProperty("currencies").EnumerateArray().Single(c => c.GetProperty("currency").GetString() == "USD");
            usd.GetProperty("liabilityFlowsStressed").GetInt32().Should().Be(1);
            // 120 settled cash against a projected 100 surged by 50% to 150 leaves a 30 gap the base does not have.
            decimal.Parse(usd.GetProperty("largestShortfall").GetString()!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(30m);
        }

        using var retained = JsonDocument.Parse(await client.GetStringAsync(fixture.Route + "/asset-liability/alm-stress-1"));
        retained.RootElement.GetProperty("request").GetProperty("fundingStresses")[0].GetProperty("projectedLiabilityIncreasePercent")
            .GetString().Should().Be("50", "the retained request keeps the exact stress definition");
        var savedUsd = retained.RootElement.GetProperty("result").GetProperty("fundingStresses")[0]
            .GetProperty("currencies").EnumerateArray().Single(c => c.GetProperty("currency").GetString() == "USD");
        var movement = savedUsd.GetProperty("movements").EnumerateArray().Single(m => m.GetProperty("flowId").GetString() == "w1");
        movement.GetProperty("scenario").GetString().Should().Be("withdrawal surge");
        decimal.Parse(movement.GetProperty("stressedAmount").GetString()!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(-150m);

        using var refused = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", request with
        { RunId = "alm-stress-2", FundingStresses = [new("noop")] }, BondWorkflowEndpointsTests.Transport);
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await client.GetAsync(fixture.Route + "/asset-liability/alm-stress-2")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AssetLiabilityAnalysisRequiresLedgerReadPermission()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewMarketData,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        using var response = await app.GetTestClient().GetAsync(fixture.Route + "/asset-liability");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
