using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using static Meridian.Tests.FinancialOperations.AccountingClassification.TransactionClassifierTests;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

public sealed class StatementAccountingEndpointsTests
{
    [Fact]
    public async Task ReadSimulationAndMutationsEnforceSessionPermissionsAndExactOwnerOverHttp()
    {
        var fixture = new StatementAccountingWorkflowTests.Fixture();
        fixture.Accept(Credit);
        var permissions = UserPermission.ViewLedgerReports;
        var actor = "reviewer";
        var tenant = "tenant";
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(fixture.Service);
        builder.Services.AddRateLimiter(options => options.AddPolicy(
            UiEndpoints.MutationRateLimitPolicy, _ => RateLimitPartition.GetNoLimiter("test")));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = actor;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
            await next();
        });
        app.UseRateLimiter();
        app.MapLedgerEndpoints(new(JsonSerializerDefaults.Web));
        await app.StartAsync();
        using var client = app.GetTestClient();
        var url = $"{UiApiRoutes.LedgerStatementAccounting}?fundProfileId=fund&ledgerBookId={Subject.LedgerBookId:D}" +
            $"&fundAccountId={Subject.FundAccountId:D}&entityId={Subject.EntityId:D}&periodId={Period:D}";
        var workspace = await client.GetFromJsonAsync<StatementAccountingWorkspace>(url);
        workspace!.Rows.Should().HaveCount(1);
        workspace.Actor.Should().Be("reviewer");
        workspace.CanManage.Should().BeFalse();
        workspace.CanApprove.Should().BeFalse();
        using var simulation = await client.PostAsJsonAsync(UiApiRoutes.LedgerStatementAccountingSimulation,
            new StatementAccountingSimulationRequest(Subject.ForPeriod(Period)));
        simulation.StatusCode.Should().Be(HttpStatusCode.OK);
        (await fixture.Store.ReadAsync(Subject, default)).Version.Should().Be(0);

        var route = UiApiRoutes.LedgerStatementAccountingCommands;
        var request = fixture.Command(StatementAccountingAction.RequestExclusion, 0, Credit);
        (await client.PostAsJsonAsync(route, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        permissions = UserPermission.ManageLedgerReports;
        tenant = "wrong-tenant";
        (await client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync(route, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        tenant = "tenant";
        (await client.PostAsJsonAsync(route, request)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(route, request with { CommandId = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var approval = fixture.Command(StatementAccountingAction.ApproveExclusion, 1, Credit);
        (await client.PostAsJsonAsync(route, approval)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        permissions = UserPermission.AdminMaintenance;
        (await client.PostAsJsonAsync(route, approval)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        actor = "controller";
        (await client.PostAsJsonAsync(route, approval)).StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await client.GetFromJsonAsync<StatementAccountingWorkspace>(url);
        result!.Audit.Select(change => change.Actor).Should().Equal("controller", "reviewer");
        result.CanApprove.Should().BeTrue();
        (await fixture.CloseAsync()).Status.Should().Be("Ready");
    }
}
