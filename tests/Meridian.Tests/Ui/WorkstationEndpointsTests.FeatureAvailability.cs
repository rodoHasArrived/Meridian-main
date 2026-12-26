using System.Net.Http.Json;
using System.Net;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Theory]
    [InlineData("security-master/securities/31030cd0-b60a-4bc8-a386-9143e2a8728d/trust-snapshot", HttpStatusCode.NotImplemented)]
    [InlineData("reconciliation/statement-runs/fixture-run/manual-match", HttpStatusCode.ServiceUnavailable)]
    public async Task FeatureAvailability_DisabledServiceRetainsItsStatusForAuthorizedReaders(
        string route, HttpStatusCode status)
    {
        await using var app = await CreateAppAsync(currentUserPermissions: UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/api/workstation/" + route);
        response.StatusCode.Should().Be(status);
    }

    [Theory]
    [InlineData("security-master/securities/31030cd0-b60a-4bc8-a386-9143e2a8728d/trust-snapshot")]
    [InlineData("reconciliation/statement-runs/fixture-run/manual-match")]
    public async Task FeatureAvailability_ForbiddenReadersCannotProbeDisabledServices(string route)
    {
        await using var app = await CreateAppAsync(currentUserPermissions: UserPermission.ViewStrategies);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/api/workstation/" + route);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task FeatureAvailability_ManualMatchReadDoesNotConstructWriteAuthorities()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IStatementReconciliationCaseworkHandoffService>(_ => throw new InvalidOperationException());
            services.AddSingleton<IStatementReconciliationIntakeAuthority>(_ => throw new InvalidOperationException());
        });
        using var response = await app.GetTestClient().GetAsync("/api/workstation/reconciliation/statement-runs/fixture-run/manual-match");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task FeatureAvailability_BulkCommandDoesNotConstructTheLegacyQueryFacade()
    {
        var command = Substitute.For<ISecurityMasterBulkConflictCommand>();
        command.ExecuteAsync(Arg.Any<BulkResolveSecurityMasterConflictsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new BulkResolveSecurityMasterConflictsResult(0, 0, 0, 0, [], new Dictionary<Guid, string>()));
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(command);
            services.AddSingleton<ISecurityMasterWorkbenchQueryService>(_ => throw new InvalidOperationException());
        });
        using var response = await app.GetTestClient().PostAsJsonAsync("/api/workstation/security-master/conflicts/bulk-resolve",
            new BulkResolveSecurityMasterConflictsRequest([], "spoofed", "review", "fund-alpha"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await command.Received(1).ExecuteAsync(Arg.Is<BulkResolveSecurityMasterConflictsRequest>(r => r.ResolvedBy == "ops-user"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FeatureAvailability_TenantWithoutCompanyCannotReadManualMatch()
    {
        await using var app = await CreateAppAsync(
            currentUserPermissions: UserPermission.AdminMaintenance,
            currentUserTenantId: "tenant-only",
            currentUserCompanyId: null);
        using var response = await app.GetTestClient().GetAsync("/api/workstation/reconciliation/statement-runs/fixture-run/manual-match");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("backfill")]
    public async Task FeatureAvailability_SourceCoverageWriterSeesUnavailableWhenTheStoreIsDisabled(string action)
    {
        await using var app = await CreateAppAsync(currentUserPermissions: UserPermission.ManageLedgerReports);
        using var response = await app.GetTestClient().PostAsJsonAsync(
            "/api/workstation/reconciliation/source-coverage/" + action,
            new { snapshotId = "snapshot", exceptionId = "issue", rationale = "reviewed" });
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
