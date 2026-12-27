using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Ui;

public sealed class SecurityRateRepairEndpointsTests
{
    [Fact]
    public async Task PickerUsesOnlyAuthenticatedScopeAndDoesNotReadDetail()
    {
        var store = Substitute.For<ISecurityRateRepairStore>();
        var row = new SecurityRateRepairSummaryDto(Guid.NewGuid(), DateTimeOffset.UtcNow, "vendor", 500);
        store.ListSummariesAsync("tenant-test", "company-test", Arg.Any<CancellationToken>())
            .Returns(new[] { row });
        await using var app = await AppAsync(Service(store), UserPermission.ViewSecurityMaster);
        var client = app.GetTestClient();
        var rows = await client.GetFromJsonAsync<SecurityRateRepairSummaryDto[]>(
            "/api/security-master/rate-repairs?summary=true&tenantId=foreign&companyId=foreign");
        rows.Should().Equal(row);
        _ = store.DidNotReceiveWithAnyArgs().ListAsync(default!);
        _ = store.DidNotReceiveWithAnyArgs().GetAsync(default, default!);
    }

    [Theory]
    [InlineData(null, UserPermission.ViewSecurityMaster)]
    [InlineData("tenant-test", UserPermission.None)]
    public async Task PickerRejectsMissingScopeOrPermission(string? tenant, UserPermission permissions)
    {
        var store = Substitute.For<ISecurityRateRepairStore>();
        await using var app = await AppAsync(Service(store), permissions, tenant);
        using var response = await app.GetTestClient().GetAsync("/api/security-master/rate-repairs?summary=true");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        _ = store.DidNotReceiveWithAnyArgs().ListSummariesAsync(default!, default);
    }

    [Fact]
    public async Task DiscoveryWithoutTenant_RefusesBeforeReadingSourceRecords()
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        await using var app = await AppAsync(Service(query: query), UserPermission.ViewSecurityMaster, tenant: null);
        using var response = await app.GetTestClient().GetAsync("/api/security-master/rate-repairs/candidates");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        _ = query.DidNotReceive().SearchAsync(Arg.Any<SecuritySearchRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateWithoutModifyPermission_RefusesWithoutPersistingAnything()
    {
        var store = Substitute.For<ISecurityRateRepairStore>();
        await using var app = await AppAsync(Service(store), UserPermission.ViewSecurityMaster);
        using var response = await app.GetTestClient().PostAsJsonAsync("/api/security-master/rate-repairs", Request());
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _ = store.DidNotReceive().CreateAsync(Arg.Any<SecurityRateRepairManifest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ForeignBatchIdentity_IsNotFoundInTheServerResolvedTenant()
    {
        var store = Substitute.For<ISecurityRateRepairStore>();
        var id = Guid.NewGuid();
        await using var app = await AppAsync(Service(store), UserPermission.ViewSecurityMaster);
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/rate-repairs/{id:D}?tenantId=another-tenant");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _ = store.Received(1).GetAsync(id, "tenant-test", Arg.Any<CancellationToken>());
        _ = store.DidNotReceive().GetAsync(id, "another-tenant", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnavailableFundOwnership_FailsClosedBeforeBulkStaging()
    {
        var store = Substitute.For<ISecurityRateRepairStore>();
        var guard = Substitute.For<IFundProfileTenantGuard>();
        guard.EvaluateAsync(Arg.Any<WorkstationTenantContext>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(FundProfileTenantDecision.Allow("Known own fund"));
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.BindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("synthetic authority outage"));
        await using var app = await AppAsync(Service(store), UserPermission.ModifySecurityMaster,
            guard: guard, registry: registry);
        using var response = await app.GetTestClient().PostAsJsonAsync("/api/security-master/rate-repairs", Request());
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        _ = store.DidNotReceive().CreateAsync(Arg.Any<SecurityRateRepairManifest>(), Arg.Any<CancellationToken>());
    }

    private static CreateSecurityRateRepairBatchRequest Request()
        => new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), "fund", Guid.NewGuid().ToString("D")),
            new("vendor", "assetSpecificTerms.couponRate", "v1", "AnnualRate"), [new(Guid.NewGuid(), 7)],
            "Percent", DateTimeOffset.UtcNow, "ev-0123456789abcdef0123456789abcdef", "Retained unit definition", true);

    internal static SecurityRateRepairService Service(ISecurityRateRepairStore? store = null, ISecurityMasterQueryService? query = null)
        => new(store ?? Substitute.For<ISecurityRateRepairStore>(), query ?? Substitute.For<ISecurityMasterQueryService>(), Substitute.For<ISecurityMasterStore>(),
            Substitute.For<ISecurityMasterRevisionStore>(), Substitute.For<ISecurityMasterWorkbenchCommandService>(), Substitute.For<IOperationsContinuityWorkflowService>(),
            Substitute.For<ISecurityRateRepairEvidenceResolver>(), Substitute.For<ISecurityMasterImpactPreviewService>(), Substitute.For<ILedgerJournalStore>());

    internal static async Task<WebApplication> AppAsync(SecurityRateRepairService service, UserPermission permissions,
        string? tenant = "tenant-test", IFundProfileTenantGuard? guard = null, IFundProfileTenancyRegistry? registry = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(service);
        if (guard is not null)
            builder.Services.AddSingleton(guard);
        if (registry is not null)
            builder.Services.AddSingleton(registry);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            if (tenant is not null)
            {
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-test";
            }
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "session-operator";
            await next();
        });
        app.MapSecurityRateRepairEndpoints(new(System.Text.Json.JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
