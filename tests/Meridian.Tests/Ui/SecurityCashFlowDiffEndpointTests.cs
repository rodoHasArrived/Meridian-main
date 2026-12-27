using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Tests.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The read-only cash-flow comparison route (Security Master review Priority 4, C3) reads the retained
/// impact receipt through the same tenant-scoped lookup as the receipt route and never changes it.
/// </summary>
public sealed class SecurityCashFlowDiffEndpointTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly SecurityMasterImpactScope Scope = new("tenant-test");
    private static readonly string ReceiptId = new('a', 64);

    [Fact]
    public async Task RetainedReceipt_ReturnsThePerPeriodComparison()
    {
        var before = SecurityCashFlowReceiptDiffTests.Synthetic(("2027-01-01", 12_500m, 0m));
        var after = SecurityCashFlowReceiptDiffTests.Synthetic(("2027-01-01", 13_125m, 0m));
        var previews = Substitute.For<ISecurityMasterImpactPreviewService>();
        previews.GetAsync(Scope, ReceiptId, Arg.Any<CancellationToken>())
            .Returns(SecurityCashFlowReceiptDiffTests.Receipt(before, after));
        await using var app = await CreateAppAsync(previews, UserPermission.ViewSecurityMaster);

        var response = await app.GetTestClient().GetAsync($"/api/security-master/impact-previews/{ReceiptId}/cash-flow-diff");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("status").GetString().Should().Be("Available");
        var timing = body.RootElement.GetProperty("timing");
        timing.GetProperty("currency").GetString().Should().Be("USD");
        timing.GetProperty("later").GetProperty("interestDelta").GetDecimal().Should().Be(625m);
        timing.GetProperty("economicDate").GetString().Should().Be("2026-08-01");
        var period = body.RootElement.GetProperty("periods").EnumerateArray().Should().ContainSingle().Subject;
        period.GetProperty("paymentDate").GetString().Should().Be("2027-01-01");
        period.GetProperty("interestDelta").GetDecimal().Should().Be(625m);
        period.GetProperty("change").GetString().Should().Be("Changed");
        var allocation = period.GetProperty("interestChanges")[0];
        allocation.GetProperty("before").GetProperty("interest").GetString().Should().Be("12500");
        allocation.GetProperty("after").GetProperty("interest").GetString().Should().Be("13125");
        await previews.DidNotReceiveWithAnyArgs().CreateAsync(default, default, default!, default);
    }

    [Fact]
    public async Task UnknownReceipt_Returns404()
    {
        var previews = Substitute.For<ISecurityMasterImpactPreviewService>();
        previews.GetAsync(Scope, ReceiptId, Arg.Any<CancellationToken>()).Returns((SecurityMasterImpactPreviewReceipt?)null);
        await using var app = await CreateAppAsync(previews, UserPermission.ViewSecurityMaster);

        var response = await app.GetTestClient().GetAsync($"/api/security-master/impact-previews/{ReceiptId}/cash-flow-diff");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task WithoutSecurityMasterPermission_Returns403()
    {
        var previews = Substitute.For<ISecurityMasterImpactPreviewService>();
        await using var app = await CreateAppAsync(previews, UserPermission.None);

        var response = await app.GetTestClient().GetAsync($"/api/security-master/impact-previews/{ReceiptId}/cash-flow-diff");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await previews.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    private static async Task<WebApplication> CreateAppAsync(ISecurityMasterImpactPreviewService previews, UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterWorkbenchCommandService>());
        builder.Services.AddSingleton(previews);
        var scope = Substitute.For<ISecurityMasterImpactScopeAccessor>();
        scope.GetRequired().Returns(Scope);
        builder.Services.AddSingleton(scope);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-test";
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "session.actor";
            await next();
        });
        app.MapSecurityMasterWorkbenchEndpoints(Json);

        await app.StartAsync();
        return app;
    }
}
