using System.Net;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Integration.EndpointTests;

[Trait("Category", "Integration")]
public sealed class FinancialSyncEndpointTests(EndpointTestFixture fixture) : IClassFixture<EndpointTestFixture>
{
    [Fact]
    public async Task HostComposition_NoBindings_ReturnsNoConnectionsWithoutReadingAProvider()
    {
        var monitor = fixture.Services.GetRequiredService<FinancialSyncMonitorService>();
        (await monitor.ConnectionsAsync(default)).Should().BeEmpty();
    }

    [Fact]
    public async Task AccountViewer_CannotManageOrReadAnotherAccountAndRevocationIsImmediate()
    {
        var account = Guid.NewGuid();
        var assignments = Substitute.For<IScopedAuthorizationService>();
        var granted = true;
        assignments.AuthorizeAsync("observer", Arg.Any<UserPermission>(), AccessScopeKindDto.Account, Arg.Any<Guid?>(),
            UserPermission.ViewTrades, Arg.Any<CancellationToken>()).Returns(call =>
            {
                var permission = call.ArgAt<UserPermission>(1);
                var requested = call.ArgAt<Guid?>(3);
                return new ScopedAuthorizationDecisionDto(granted && requested == account && permission == UserPermission.ViewTrades,
                    "observer", permission, AccessScopeKindDto.Account, requested, "synthetic assignment");
            });
        using var services = new ServiceCollection().AddSingleton(assignments).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Items[LoginSessionMiddleware.CurrentUserKey] = "observer";
        context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewTrades;
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        var caller = new HttpFinancialSyncCaller(accessor);
        (await caller.CanAccessAsync(account, default)).Should().BeTrue();
        (await caller.CanAccessAsync(account, default, mutation: true)).Should().BeFalse();
        (await caller.CanAccessAsync(Guid.NewGuid(), default)).Should().BeFalse();
        context.Request.Method = HttpMethods.Post;
        (await caller.CanAccessAsync(account, default)).Should().BeFalse();
        context.Request.Method = HttpMethods.Get;
        granted = false;
        (await caller.CanAccessAsync(account, default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(UiApiRoutes.FinancialSyncConnections)]
    [InlineData(UiApiRoutes.FinancialSyncRuns)]
    [InlineData(UiApiRoutes.FinancialSyncRun)]
    [InlineData(UiApiRoutes.FinancialSyncExceptions)]
    public async Task Reads_IgnoreCallerSuppliedScopeAndRequireAuthenticatedAccess(string route)
    {
        using var client = fixture.CreateNoRedirectClient();
        var url = route.Replace("{runId:guid}", Guid.NewGuid().ToString("D"), StringComparison.Ordinal);
        using var response = await client.GetAsync(url + "?itemId=item&tenantId=other&companyId=other&actor=admin");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Fact]
    public void AllMonitorRoutes_RequireTenantAndCompanyAndReserveRecoveryForManagers()
    {
        var endpoints = fixture.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.TrimStart('/').StartsWith("api/financial-sync/", StringComparison.Ordinal) == true)
            .ToArray();
        endpoints.Should().HaveCount(7);
        foreach (var route in endpoints)
        {
            route.Metadata.GetMetadata<WorkstationTenantScopeMetadata>().Should().NotBeNull();
            var permissions = route.Metadata.GetMetadata<EndpointAuthorizationMetadata>()!.Permissions;
            permissions.Should().Contain(UserPermission.ManageCredentials);
            if (route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("POST"))
                permissions.Should().OnlyContain(p => p == UserPermission.ManageCredentials ||
                    p == UserPermission.ManageDirectLending || p == UserPermission.AdminMaintenance);
            else
                permissions.Should().Contain(UserPermission.ViewTrades);
        }
    }
}
