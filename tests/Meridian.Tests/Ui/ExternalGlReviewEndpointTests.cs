using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewEndpointTests
{
    private static async Task<WebApplication> HostAsync(ExternalGlReviewFixture f, UserPermission permission,
        string? owner = "company", string actor = "signed-in")
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        if (owner is not null)
            registry.ResolveAsync(f.Scope.FundProfileId, Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(f.Scope.FundProfileId, f.Scope.TenantId, owner));
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(f.Review);
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Items[LoginSessionMiddleware.CurrentUserKey] = actor;
            http.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            http.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = f.Scope.CompanyId;
            http.Items[LoginSessionMiddleware.CurrentTenantIdKey] = f.Scope.TenantId;
            await next();
        });
        AccountingSystemEndpoints.MapExternalGlReviewEndpoints(app.MapGroup(""), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }

    private static string Parameters(ExternalGlReviewFixture f)
        => $"?providerId={f.Scope.ProviderId}&fundProfileId={f.Scope.FundProfileId}&ledgerBookId={f.Scope.LedgerBookId:D}";

    [Theory]
    [InlineData(UserPermission.None, "company")]
    [InlineData(UserPermission.AdminMaintenance, "other")]
    [InlineData(UserPermission.AdminMaintenance, null)]
    public async Task CannotInspectOrPullWithoutRoleAndExactOwnership(UserPermission permissions, string? owner)
    {
        using var f = new ExternalGlReviewFixture();
        var p = f.Period(1);
        await using var app = await HostAsync(f, permissions, owner);
        using var client = app.GetTestClient();
        var query = Parameters(f) + "&tenantId=tenant&companyId=company";
        (await client.GetAsync(UiApiRoutes.ExternalGlReviewWorkspace + query)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsync(UiApiRoutes.ExternalGlReviewCapture + query + $"&periodId={p.PeriodId:D}", null))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        f.Provider.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AuthorizedReadAndCaptureUseSessionScopeAndDoNotAllowSelfCertificationOrActorSpoofing()
    {
        using var f = new ExternalGlReviewFixture();
        var period = f.Period(1);
        await using var app = await HostAsync(f, UserPermission.ManageFundStructure);
        using var client = app.GetTestClient();
        var query = Parameters(f) + "&tenantId=foreign&companyId=foreign&actor=spoofed";
        var captured = await client.PostAsync(UiApiRoutes.ExternalGlReviewCapture + query + $"&periodId={period.PeriodId:D}", null);
        captured.EnsureSuccessStatusCode();
        var revision = (await captured.Content.ReadFromJsonAsync<ExternalGlReviewRevisionDto>())!;
        var snapshot = await client.GetAsync(UiApiRoutes.ExternalGlReviewWorkspace + query);
        snapshot.Headers.CacheControl!.NoStore.Should().BeTrue();
        var view = (await snapshot.Content.ReadFromJsonAsync<ExternalGlReviewWorkspaceDto>())!;
        view.CanCertify.Should().BeFalse();
        view.History.Revisions.Single().RevisionId.Should().Be(revision.RevisionId);
        var body = new ExternalGlPolicyDraftDto("Review", revision.RevisionId, period.StartDate, period.EndDate,
            true, [new("Cash", "100"), new("Capital", "200")], []);
        (await client.PostAsJsonAsync(UiApiRoutes.ExternalGlReviewDraftPolicy + query, body))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using var admin = await HostAsync(f, UserPermission.AdminMaintenance);
        using var writer = admin.GetTestClient();
        var saved = await writer.PostAsJsonAsync(UiApiRoutes.ExternalGlReviewDraftPolicy + query, body);
        saved.EnsureSuccessStatusCode();
        var policy = (await saved.Content.ReadFromJsonAsync<ExternalGlPolicyDto>())!;
        policy.PreparedBy.Should().Be("signed-in");
        policy.Scope.Should().Be(f.Scope);
        var certify = await writer.PostAsJsonAsync(UiApiRoutes.ExternalGlReviewCertifyPolicy + query,
            new { policy.PolicyId, approvalEvidence = "approve", actor = "another" });
        certify.StatusCode.Should().Be(HttpStatusCode.Conflict);
        f.Provider.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ReadOnlyProviderFailureDoesNotReturnExceptionDetailsOrInventARevision()
    {
        using var f = new ExternalGlReviewFixture();
        var p = f.Period(1);
        f.Provider.FailOn = p.StartDate;
        await using var app = await HostAsync(f, UserPermission.AdminMaintenance);
        using var client = app.GetTestClient();
        var response = await client.PostAsync(UiApiRoutes.ExternalGlReviewCapture + Parameters(f) + $"&periodId={p.PeriodId:D}", null);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("sensitive-provider-status");
        f.Integration.ReviewHistory(f.Scope).Total.Should().Be(0);
    }
}
