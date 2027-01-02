using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class SecurityBondReadinessEndpointTests
{
    private static readonly Guid Bond = Guid.Parse("ab224398-b45f-43c4-9787-16106befe2f7");
    private static readonly DateTimeOffset AsOf = new(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset KnownAt = AsOf.AddDays(2);
    private const string Times = "asOf=2026-02-01T12:00:00Z&knownAt=2026-02-03T12:00:00.000Z";
    private static readonly string Route = $"/api/workstation/security-master/securities/{Bond}/passport/bond-readiness?";
    private readonly ISecurityMasterOperationalReadinessService _service = Substitute.For<ISecurityMasterOperationalReadinessService>();
    private readonly IFundProfileTenancyRegistry _owners = Substitute.For<IFundProfileTenancyRegistry>();

    [Theory]
    [InlineData(UserPermission.ViewSecurityMaster, "fund")]
    [InlineData(UserPermission.ModifySecurityMaster, null)]
    public async Task QualifiedRead_PassesOnlyTheAuthorizedScopeAndBothCutoffs(UserPermission permission, string? fund)
    {
        await using var host = await HostAsync(permission);
        var request = Route + Times + (fund is null ? "" : "&fundProfileId=" + fund);
        _service.GetBondReadinessAsync(Bond, AsOf, KnownAt, fund, Arg.Any<CancellationToken>()).Returns(
            new SecurityBondReadinessDto(Bond, 3, AsOf, KnownAt, fund, "Fixed", AsOf, AsOf,
            [
                new(SecurityBondWorkflow.ContractualIncomeProjection, SecurityBondReadinessStatus.Ready, "ScheduleCalculated", "Calculated.", AsOf),
                new(SecurityBondWorkflow.QuotedValuation, SecurityBondReadinessStatus.Blocked, "NoPriceSelection", "No price.")
            ]));

        using var response = await host.GetTestClient().GetAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        var body = (await response.Content.ReadFromJsonAsync<SecurityBondReadinessDto>())!;
        body.SecurityVersion.Should().Be(3);
        body.Workflows.Select(w => w.Code).Should().Equal("ScheduleCalculated", "NoPriceSelection");
        body.FundProfileId.Should().Be(fund);
        body.KnownAt.Should().Be(KnownAt);
        await _service.Received(1).GetBondReadinessAsync(Bond, AsOf, KnownAt, fund, Arg.Any<CancellationToken>());
        await _owners.DidNotReceiveWithAnyArgs().BindAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData(LoginSessionMiddleware.AnonymousPrincipalKey)]
    [InlineData(ApiKeyMiddleware.ApiKeyPrincipalKey)]
    public async Task NonInteractivePrincipal_CannotReadFundOrBondEvidence(string principalMarker)
    {
        await using var host = await HostAsync(UserPermission.ViewSecurityMaster, principalMarker: principalMarker);
        using var response = await host.GetTestClient().GetAsync(Route + Times + "&fundProfileId=fund");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _owners.ReceivedCalls().Should().BeEmpty();
        _service.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(UserPermission.ViewStrategies, "tenant", "company", "fund")]
    [InlineData(UserPermission.ViewSecurityMaster, "all", "company", "fund")]
    [InlineData(UserPermission.ViewSecurityMaster, "tenant", "", "fund")]
    [InlineData(UserPermission.ViewSecurityMaster, "tenant", "all", "fund")]
    [InlineData(UserPermission.ViewSecurityMaster, "tenant-b", "company", "fund")]
    [InlineData(UserPermission.ModifySecurityMaster, "tenant", "company-b", "fund")]
    [InlineData(UserPermission.ViewSecurityMaster, "tenant", "company", "unknown")]
    [InlineData(UserPermission.ViewSecurityMaster, "tenant", "company", "denied")]
    [InlineData(UserPermission.ViewSecurityMaster, "tenant", "company", "all")]
    [InlineData(UserPermission.ViewSecurityMaster, "tenant", "company", "")]
    public async Task UnresolvedOrForeignScope_DoesNotReadAnyEvidence(UserPermission permission, string tenant, string company, string fund)
    {
        await using var host = await HostAsync(permission, tenant, company);
        using var response = await host.GetTestClient().GetAsync(Route + Times + "&fundProfileId=" + fund);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _service.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("asOf=2026-02-01T12:00:00Z")]
    [InlineData("asOf=2026-02-01&knownAt=2026-02-03T12:00:00Z")]
    [InlineData("asOf=2026-02-01T12:00:00&knownAt=2026-02-03T12:00:00Z")]
    [InlineData("asOf=2026-02-01T12:00:00Z&knownAt=2026-02-03T12:00:00-05:00")]
    [InlineData("asOf=2026-02-01T12:00:00Z&knownAt=2999-02-03T12:00:00Z")]
    public async Task MissingAmbiguousOrFutureKnowledge_IsRejected(string query)
    {
        await using var host = await HostAsync(UserPermission.ViewSecurityMaster);
        using var response = await host.GetTestClient().GetAsync(Route + query);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _service.ReceivedCalls().Should().BeEmpty();
    }

    private async Task<WebApplication> HostAsync(UserPermission permissions, string tenant = "tenant", string company = "company",
        string? principalMarker = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        foreach (var fund in new[] { "fund", "denied" })
            _owners.ResolveAsync(fund, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(fund, "tenant", "company"));
        _owners.IsAccessibleAsync("fund", "tenant", "company", Arg.Any<CancellationToken>()).Returns(true);
        _owners.IsAccessibleAsync("unknown", "tenant", "company", Arg.Any<CancellationToken>()).Returns(true);
        builder.Services.AddSingleton(_service).AddSingleton(_owners);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "steward";
            if (principalMarker is not null)
                context.Items[principalMarker] = true;
            await next();
        });
        SecurityMasterWorkstationEndpoints.MapBondReadiness(app.MapGroup("/api/workstation"), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
