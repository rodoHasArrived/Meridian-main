using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

[Trait("Category", "Unit")]
public sealed class SecurityMasterContractNoticeEndpointsTests
{
    private const string Route = "/api/security-master/contract-notices";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task List_DefaultsToThirtyDays_ForAViewer()
    {
        var service = Substitute.For<ISecurityContractNoticeService>();
        service.ListAsync(Arg.Any<DateOnly>(), 30, null, Arg.Any<CancellationToken>()).Returns(call => new SecurityContractNoticeListDto(
            call.ArgAt<DateOnly>(0), call.ArgAt<DateOnly>(0).AddDays(30), 30, null, null, 0, 12, [], [], ["Futures first notice"], ["Maturities"]));
        await using var app = await CreateAppAsync(service, UserPermission.ViewSecurityMaster);

        var list = await app.GetTestClient().GetFromJsonAsync<JsonElement>(Route);

        list.GetProperty("days").GetInt32().Should().Be(30);
        list.GetProperty("notCovered")[0].GetString().Should().Be("Maturities");
    }

    [Theory]
    [InlineData("?days=0", UserPermission.ViewSecurityMaster, HttpStatusCode.BadRequest)]
    [InlineData("?days=181", UserPermission.ViewSecurityMaster, HttpStatusCode.BadRequest)]
    [InlineData("", UserPermission.ViewTrades, HttpStatusCode.Forbidden)]
    // Reading an account's positions needs trade visibility and a grant on that account.
    [InlineData("?accountId=11111111-1111-1111-1111-111111111111", UserPermission.ViewSecurityMaster, HttpStatusCode.Forbidden)]
    [InlineData("?accountId=11111111-1111-1111-1111-111111111111", UserPermission.ViewSecurityMaster | UserPermission.ViewTrades, HttpStatusCode.Forbidden)]
    public async Task List_RefusesABadWindow_AndAnAccountTheCallerCannotRead(string query, UserPermission permissions, HttpStatusCode expected)
    {
        var service = Substitute.For<ISecurityContractNoticeService>();
        await using var app = await CreateAppAsync(service, permissions);

        using var response = await app.GetTestClient().GetAsync(Route + query);

        response.StatusCode.Should().Be(expected);
        await service.DidNotReceiveWithAnyArgs().ListAsync(default, default, default, default);
    }

    private static async Task<WebApplication> CreateAppAsync(ISecurityContractNoticeService service, UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterQueryService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterService>());
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-test";
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "session.actor";
            await next();
        });
        app.MapSecurityMasterEndpoints(Json);
        await app.StartAsync();
        return app;
    }
}
