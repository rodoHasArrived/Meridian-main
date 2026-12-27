using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task LedgerAuditIntegrityEndpoint_VerifiesTheComposedAccountingChain()
    {
        var root = Directory.CreateTempSubdirectory("meridian-audit-integrity-endpoint-").FullName;
        try
        {
            var store = new FileAccountingConfigurationStore(Path.Combine(root, "accounting-configuration.json"));
            await store.AppendAsync(new AccountingActionAuditEventDto(
                Guid.NewGuid(), DateTimeOffset.UtcNow, "operator@example.test", "post-journal",
                "fund-alpha", null, null, new string('0', 64), new string('1', 64), [], [],
                CompanyId: "company-alpha", ReportGroupPrincipalIds: null, TenantId: "tenant-alpha"));

            await using var app = await CreateAppAsync(
                services => services.AddSingleton<IAccountingActionAuditStore>(store),
                mapLedgerApi: true,
                currentUserPermissions: UserPermission.AdminMaintenance);

            using var response = await app.GetTestClient().GetAsync(UiApiRoutes.LedgerAuditIntegrity);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue("a stored report must never stand in for a fresh verification");
            var report = await response.Content.ReadFromJsonAsync<AccountingAuditIntegrityReportDto>(ServerJsonOptions);
            report!.AllVerified.Should().BeTrue();
            report.Chains.Single(chain => chain.Chain == AuditChainIdentifiers.AccountingActions)
                .Should().Match<AuditChainIntegrityResultDto>(chain =>
                    chain.Status == AuditChainIntegrityStatus.Verified && chain.LinksChecked == 1);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A leaked temp directory must never fail a test run.
            }
        }
    }

    [Fact]
    public async Task LedgerAuditIntegrityEndpoint_RequiresAdminMaintenance()
    {
        await using var app = await CreateAppAsync(mapLedgerApi: true, currentUserPermissions: UserPermission.ViewLedgerReports);

        using var response = await app.GetTestClient().GetAsync(UiApiRoutes.LedgerAuditIntegrity);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LedgerAuditChecksEndpoint_RunsACheckForTheUser_AndReportsAFailureAsBlockedPosting()
    {
        var store = new FailingAuditCheckStore();
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<ILedgerAuditCheckStore>(store).AddSingleton(LedgerAuditCheckSchedule.Create(24, 1000)),
            mapLedgerApi: true,
            currentUserPermissions: UserPermission.AdminMaintenance);

        var before = await app.GetTestClient().GetFromJsonAsync<LedgerAuditCheckStatusDto>(UiApiRoutes.LedgerAuditChecks, ServerJsonOptions);
        before!.Should().Match<LedgerAuditCheckStatusDto>(status => status.Latest == null && status.IsOverdue && !status.PostingBlocked);
        store.RequestedBy.Should().BeNull("reading the status runs nothing");

        using var response = await app.GetTestClient().PostAsync(UiApiRoutes.LedgerAuditChecks, content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await response.Content.ReadFromJsonAsync<LedgerAuditCheckStatusDto>(ServerJsonOptions);
        after!.PostingBlocked.Should().BeTrue();
        after.IsOverdue.Should().BeFalse();
        after.Latest!.Trigger.Should().Be("OnDemand");
        store.RequestedBy.Should().NotBeNullOrWhiteSpace();
        after.Latest.RequestedBy.Should().Be(store.RequestedBy);
    }

    [Fact]
    public async Task LedgerAuditChecksEndpoint_RequiresAdminMaintenance()
    {
        var store = new FailingAuditCheckStore();
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<ILedgerAuditCheckStore>(store).AddSingleton(LedgerAuditCheckSchedule.Create(24, 1000)),
            mapLedgerApi: true,
            currentUserPermissions: UserPermission.ManageLedgerReports);

        using var read = await app.GetTestClient().GetAsync(UiApiRoutes.LedgerAuditChecks);
        using var run = await app.GetTestClient().PostAsync(UiApiRoutes.LedgerAuditChecks, content: null);

        read.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        run.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        store.RequestedBy.Should().BeNull();
    }

    [Fact]
    public async Task LedgerAuditChecksEndpoint_WithoutAPostgresLedger_SaysSo()
    {
        await using var app = await CreateAppAsync(mapLedgerApi: true, currentUserPermissions: UserPermission.AdminMaintenance);

        using var response = await app.GetTestClient().GetAsync(UiApiRoutes.LedgerAuditChecks);

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    private sealed class FailingAuditCheckStore : ILedgerAuditCheckStore
    {
        private LedgerAuditCheckResult? _latest;

        public string? RequestedBy { get; private set; }

        public Task<LedgerAuditCheckResult> RunLedgerAuditCheckAsync(LedgerAuditCheckTrigger trigger, string? requestedBy, CancellationToken ct = default)
        {
            RequestedBy = requestedBy;
            return Task.FromResult(_latest = new LedgerAuditCheckResult(1, trigger, requestedBy, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                Succeeded: false, ChainedEvents: 3, LedgerEventAuditFailureKinds.EventMutated, FailedSequence: 4, Detail: "Event 4 changed."));
        }

        public Task<LedgerAuditCheckProgress> GetLedgerAuditCheckProgressAsync(CancellationToken ct = default) => Task.FromResult(new LedgerAuditCheckProgress(_latest, 0));
        public Task<LedgerAuditCheckResult?> GetLatestLedgerAuditCheckAsync(CancellationToken ct = default) => Task.FromResult(_latest);
    }
}
