using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Tests.SecurityMaster.Workbench;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Harness = Meridian.Tests.SecurityMaster.Workbench.SecurityCreationGovernanceTests.Harness;

namespace Meridian.Tests.Ui;

/// <summary>POST import/plan?stageDrafts=true stages through the creation gate, so a repeated plan finds its own drafts.</summary>
public sealed class SecurityMasterImportPlanEndpointTests
{
    private const string Route = "/api/security-master/import/plan?stageDrafts=true";

    [Fact]
    public async Task StagingTheSameFileTwice_BehindALargeLoad_LeavesOneDraft()
    {
        var harness = new Harness();
        await SecurityMasterCreationGateTests.SeedOlderDraftsAsync(harness);
        await using var app = await CreateAppAsync(harness);
        var request = new SecurityMasterImportRequest("Ticker,Name,AssetClass,Currency\nLATE,Late listing,Equity,USD\n", "csv");

        var first = await PlanAsync(app, request);
        var second = await PlanAsync(app, request);

        first.GetProperty("pendingRevisionId").GetGuid().Should().NotBeEmpty();
        second.GetProperty("pendingRevisionId").GetGuid().Should().Be(first.GetProperty("pendingRevisionId").GetGuid());
        (await SecurityMasterCreationGateTests.OpenDraftsAsync(harness)).Should().HaveCount(1006, "the second plan found the first plan's draft");
    }

    private static async Task<JsonElement> PlanAsync(WebApplication app, SecurityMasterImportRequest request)
    {
        using var response = await app.GetTestClient().PostAsJsonAsync(Route, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("rows").EnumerateArray().Single().Clone();
    }

    private static async Task<WebApplication> CreateAppAsync(Harness harness)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterQueryService>());
        builder.Services.AddSingleton<ISecurityMasterService>(harness.Canonical.Service);
        builder.Services.AddSingleton<ISecurityMasterWorkbenchCommandService>(harness.Workbench);
        builder.Services.AddSingleton<ISecurityMasterCreationGate>(SecurityMasterCreationGateTests.Gate(harness));
        builder.Services.AddSingleton(new SecurityMasterImportPlanner(
            new SecurityMasterCsvParser(), harness.Store, new SecurityMasterCreateValidator(harness.Canonical.Service)));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewSecurityMaster | UserPermission.ModifySecurityMaster;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic.steward";
            await next();
        });
        app.MapSecurityMasterEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
