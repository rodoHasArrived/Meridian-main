using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FixedIncome;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task AssetLiabilityAnalysisIsRetainedImmutableListedAndComparableThroughTheAccountRoute()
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

        using var analyzed = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", request, BondWorkflowEndpointsTests.Transport);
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
        using var missing = await client.GetAsync(fixture.Route + "/asset-liability/unknown-run");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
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
