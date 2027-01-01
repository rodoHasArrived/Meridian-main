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
    public async Task AssetLiabilityAlternatives_ReopenInitialAndFullStressFunding()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        var client = app.GetTestClient();
        var transport = BondWorkflowEndpointsTests.Transport;
        var first = fixture.Date.AddYears(1);
        var last = fixture.Date.AddYears(2);
        var analysis = new AssetLiabilityAnalysisRequest(fixture.Context, new AlmLiabilityProfileDto("synthetic", "Synthetic", "v1",
            "synthetic fixture", [], [
                new("near", first, "USD", 600.001m, AlmLiabilityBasis.Contractual, "Near"),
                new("extra", first.AddDays(2), "USD", 0.001m, AlmLiabilityBasis.Contractual, "Extra"),
                new("later", last, "USD", 50m, AlmLiabilityBasis.Contractual, "Later")]),
            [new("USD", 460m, "synthetic statement")], null, last, AlmBucketFrequency.Annual)
        { RunId = "funding-base", FundingStresses = [new("Delayed receipts", AssetReceiptDelayDays: 10)] };
        using var analyzed = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", analysis, transport);
        analyzed.EnsureSuccessStatusCode();
        var path = fixture.Route + "/asset-liability-alternatives";
        var request = new AssetLiabilityAlternativesRequest("funding-base", [new("Sell", [new(fixture.Security, -100m, 100m)])]) { RunId = "funding-sale" };
        var invalid = JsonSerializer.SerializeToNode(request, transport)!;
        invalid["alternatives"]![0]!["trades"]![0]!["transactionCost"] = "0.00000000000000000000000000001";
        using var rejected = await client.PostAsJsonAsync(path, invalid, transport);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var absent = await client.GetAsync(path + "/funding-sale");
        absent.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var response = await client.PostAsJsonAsync(path, request, transport);
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<AssetLiabilityAlternativesResult>(transport))!;
        var snapshot = (await client.GetFromJsonAsync<AssetLiabilityAlternativesSnapshotDto>(path + "/funding-sale", transport))!;
        foreach (var run in new[] { result, snapshot.Result })
        {
            var pair = run.Alternatives.Single().FundingStressComparisons!.Single();
            pair.BaseInitialFunding.Should().Be(140.01m);
            pair.AlternativeInitialFunding.Should().Be(40.01m);
            pair.BaseFirstShortfall.Should().Be(first);
            pair.AlternativeFirstShortfall.Should().Be(first);
            pair.BaseRequiredFunding.Should().Be(140.01m);
            pair.AlternativeRequiredFunding.Should().Be(45.01m);
            pair.BaseFullFundingDate.Should().Be(first);
            pair.AlternativeFullFundingDate.Should().Be(last);
        }
    }

    [Fact]
    public async Task AssetLiabilityAlternatives_AreEvaluatedRetainedImmutableAndLeaveTheBaseRunUnchanged()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        var client = app.GetTestClient();
        var transport = BondWorkflowEndpointsTests.Transport;
        var analysis = new AssetLiabilityAnalysisRequest(fixture.Context, new AlmLiabilityProfileDto("synthetic-obligations", "Synthetic obligations", "v1",
                "synthetic fixture", [], [new("y1", fixture.Date.AddYears(1), "USD", 540m, AlmLiabilityBasis.Contractual, "Scheduled payment")]),
            [new("USD", 0m, "synthetic statement")], null, fixture.Date.AddYears(2), AlmBucketFrequency.Annual)
        { RunId = "alternatives-base", FundingStresses = [new("Issuer default", DefaultedSecurityIds: [fixture.Security])] };
        using var analyzed = await client.PostAsJsonAsync(fixture.Route + "/asset-liability", analysis, transport);
        analyzed.StatusCode.Should().Be(HttpStatusCode.OK);
        var baseBefore = await client.GetStringAsync(fixture.Route + "/asset-liability/alternatives-base");

        var path = fixture.Route + "/asset-liability-alternatives";
        var request = new AssetLiabilityAlternativesRequest("alternatives-base", [new("Sell half", [new(fixture.Security, -500m, 102m)])]) { RunId = "alternatives-1" };
        using var evaluated = await client.PostAsJsonAsync(path, request, transport);
        evaluated.StatusCode.Should().Be(HttpStatusCode.OK, await evaluated.Content.ReadAsStringAsync());
        var result = (await evaluated.Content.ReadFromJsonAsync<AssetLiabilityAlternativesResult>(transport))!;
        var usd = result.Alternatives.Single().Currencies.Single();
        // The 1,000 face 5% two-year holding pays 50 in year one: 540 is 490 short. Selling half raises 510 and halves the coupon: 510 + 25 - 540.
        usd.Base.LargestShortfall.Should().Be(490m);
        usd.Alternative.LargestShortfall.Should().Be(5m);
        usd.Effects.Single(e => e.Measure == AlmAlternativeMeasure.FundingShortfall).Direction.Should().Be(AlmEffectDirection.Improved);
        usd.Effects.Single(e => e.Measure == AlmAlternativeMeasure.SurplusIncludingCash).Direction.Should().Be(AlmEffectDirection.Unavailable, "no discount basis was selected");

        var stressed = result.Alternatives.Single().FundingStressComparisons!.Single();
        stressed.BaseClosing.Should().Be(-540m);
        stressed.AlternativeClosing.Should().Be(-30m);
        stressed.IsComplete.Should().BeTrue();
        stressed.BaseFullFundingDate.Should().Be(fixture.Date.AddYears(1));
        stressed.AlternativeFullFundingDate.Should().Be(fixture.Date.AddYears(1));
        var original = await client.GetStringAsync(path + "/alternatives-1");
        using var retry = await client.PostAsJsonAsync(path, request, transport);
        (await retry.Content.ReadAsStringAsync()).Should().Be(await evaluated.Content.ReadAsStringAsync());
        using var conflict = await client.PostAsJsonAsync(path, request with { Alternatives = [new("Sell less", [new(fixture.Security, -400m, 102m)])] }, transport);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetStringAsync(path + "/alternatives-1")).Should().Be(original);
        (await client.GetStringAsync(fixture.Route + "/asset-liability/alternatives-base")).Should().Be(baseBefore);

        using var history = JsonDocument.Parse(await client.GetStringAsync(path));
        history.RootElement.EnumerateArray().Single().GetProperty("alternatives")[0].GetString().Should().Be("Sell half");
        using var oversold = await client.PostAsJsonAsync(path, request with { RunId = "oversold", Alternatives = [new("Oversell", [new(fixture.Security, -1_001m, 100m)])] }, transport);
        oversold.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var noBase = await client.PostAsJsonAsync(path, request with { RunId = "no-base", BaseRunId = "unknown" }, transport);
        noBase.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync(path + "/oversold")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
