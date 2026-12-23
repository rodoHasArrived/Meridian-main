using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Reporting;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

/// <summary>
/// Delivery history for a tenant sharing the host with busier tenants: limits must count what the
/// caller may see, never what other tenants did more recently.
/// </summary>
public sealed class ReportingDeliveryVisibilityTests
{
    private const string TenantId = "tenant-a";
    private const string CompanyId = "company-a";
    private const string Actor = "operator";
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ListVisibleAttempts_KeepsTenantAttempts_WhenOtherTenantsHoldNewerPacksAndAttempts(bool throughService)
    {
        var workflow = new ReportPackWorkflowService();
        var owned = CreatePack(workflow, "fund-owned", TenantId, CompanyId);
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > owned.UpdatedAt, TimeSpan.FromSeconds(1)).Should().BeTrue();
        var foreign = Enumerable.Range(0, 200)
            .Select(i => CreatePack(workflow, $"fund-foreign-{i}", "tenant-foreign", "company-foreign"))
            .ToArray();
        workflow.ListRecords(200).Should().NotContain(
            record => record.ReportId == owned.ReportId,
            "the fixture must reproduce the crowding-out that a pre-filter cap causes");

        var older = Attempt(owned.ReportId, Now.AddDays(-2));
        var newer = Attempt(owned.ReportId, Now.AddDays(-1));
        var attempts = Enumerable.Range(0, 501)
            .Select(i => Attempt(foreign[i % foreign.Length].ReportId, Now.AddSeconds(i)))
            .Append(older)
            .Append(newer)
            .ToArray();
        using var services = Services(workflow, attempts, throughService: throughService);

        var (visible, sourceAvailable) = ReportingDeliveryReadModelSecurity.ListVisibleAttempts(services, 500);
        sourceAvailable.Should().BeTrue();
        visible.Select(attempt => attempt.AttemptId).Should().Equal(newer.AttemptId, older.AttemptId);

        ReportingDeliveryReadModelSecurity.ListVisibleAttempts(services, 1).Attempts
            .Should().ContainSingle("the limit counts visible attempts, newest first")
            .Which.AttemptId.Should().Be(newer.AttemptId);
    }

    [Fact]
    public async Task ListVisibleAttempts_KeepsRunBackedAttempts_WhenOtherTenantsHoldNewerRuns()
    {
        var owned = await CertifiedManifestAsync();
        var foreignScope = owned.OperationalScope! with { TenantId = "tenant-foreign" };
        var runs = Enumerable.Range(0, 501)
            .Select(i => owned with { RunId = $"run-foreign-{i}", OperationalScope = foreignScope })
            .Append(owned)
            .ToArray();
        var store = new RunStore(runs);
        store.ListRuns(500).Should().NotContain(snapshot => snapshot.Manifest.RunId == owned.RunId);

        var ownedAttempt = Attempt(Guid.NewGuid(), Now.AddDays(-1), owned.RunId);
        using var services = Services(
            new ReportPackWorkflowService(),
            [
                Attempt(Guid.NewGuid(), Now, "run-foreign-0"),
                Attempt(Guid.NewGuid(), Now, "malformed legacy run"),
                Attempt(Guid.NewGuid(), Now, "run-missing"),
                ownedAttempt
            ],
            store);

        ReportingDeliveryReadModelSecurity.ListVisibleAttempts(services, 500).Attempts
            .Should().ContainSingle().Which.AttemptId.Should().Be(ownedAttempt.AttemptId);
    }

    [Fact]
    public void ListVisibleAttempts_WithoutBoundCaller_ReturnsNothingButReportsTheSource()
    {
        var workflow = new ReportPackWorkflowService();
        var pack = CreatePack(workflow, "fund-owned", TenantId, CompanyId);
        using var services = Services(workflow, [Attempt(pack.ReportId, Now)], bindCaller: false);

        var (visible, sourceAvailable) = ReportingDeliveryReadModelSecurity.ListVisibleAttempts(services, 500);

        visible.Should().BeEmpty();
        sourceAvailable.Should().BeTrue();
    }

    private static ServiceProvider Services(
        ReportPackWorkflowService workflow,
        IReadOnlyList<ReportPackDeliveryAttemptDto> attempts,
        IReportingRunStore? runStore = null,
        bool throughService = true,
        bool bindCaller = true)
    {
        var httpContext = new DefaultHttpContext();
        if (bindCaller)
        {
            httpContext.Items[LoginSessionMiddleware.CurrentUserKey] = Actor;
            httpContext.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.Controller;
            httpContext.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = CompanyId;
            httpContext.Items[LoginSessionMiddleware.CurrentTenantIdKey] = TenantId;
        }

        var deliveryStore = new DeliveryStore(attempts);
        var services = new ServiceCollection()
            .AddSingleton(workflow)
            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = httpContext });
        if (throughService)
        {
            services.AddSingleton(new ReportPackDeliveryService(workflow, deliveryStore));
        }
        else
        {
            services.AddSingleton<IReportPackDeliveryRecordStore>(deliveryStore);
        }

        if (runStore is not null)
        {
            services.AddSingleton(runStore);
        }

        return services.BuildServiceProvider();
    }

    private static ReportPackWorkflowRecordDto CreatePack(
        ReportPackWorkflowService workflow,
        string fundId,
        string tenantId,
        string companyId) =>
        workflow.Create(fundId, $"acct-{fundId}", "2026-06", new VersionedReportTemplateIdDto("board-pack", 1), Actor,
            accessContext: new ReportAccessQueryContext(
                Actor, CompanyId: companyId, TenantId: tenantId, RequireBoundScope: true));

    private static ReportPackDeliveryAttemptDto Attempt(
        Guid reportId,
        DateTimeOffset attemptedAtUtc,
        string? runId = null) =>
        new(Guid.NewGuid(), reportId, "board", "Board", "Board", "Portal", ReportPackDeliveryStateDto.Delivered,
            attemptedAtUtc, Actor, 1, "delivery-ref",
            Package: runId is null
                ? null
                : new ReportPackDeliveryPackageDto("package-1", reportId, "board", ReportPackDeliveryModeDto.EvidenceVault,
                    string.Empty, string.Empty, [], [], attemptedAtUtc, "manifest.json", ReportingRunId: runId));

    private static async Task<ReportingOutputManifest> CertifiedManifestAsync()
    {
        var fixture = CapitalCallNoticeReportingTests.MultipleCommitments();
        var operation = CapitalCallNoticeReportingService.BuildOperation(
            fixture.Scope, fixture.Call.CallId, "investor-a", Guid.NewGuid(), Actor);
        var certified = await CapitalCallNoticeReportingTests.CertifiedSelectionAsync(
            fixture, fixture.Call.Lines[0], operation);
        var manifest = await new ReportingOrchestrationService(
                new DefaultReportingTemplateCatalog(),
                new DeterministicReportingSectionRenderer(),
                () => DateTimeOffset.UtcNow)
            .ExecuteAsync(
                certified.Contract with { DurableOperationId = null, OperationRequestHash = null },
                CancellationToken.None);
        ReportPackRunReadService.HasCertifiedImmutableGovernanceBinding(manifest).Should().BeTrue();
        return manifest;
    }

    private sealed class DeliveryStore(IReadOnlyList<ReportPackDeliveryAttemptDto> attempts)
        : IReportPackDeliveryRecordStore
    {
        public IReadOnlyList<ReportPackDeliveryAttemptDto> Load() => attempts;

        public void Save(IReadOnlyList<ReportPackDeliveryAttemptDto> attempts)
        {
        }
    }

    /// <summary>Rejects run ids containing whitespace, as the PostgreSQL store does.</summary>
    private sealed class RunStore(IReadOnlyList<ReportingOutputManifest> newestFirst) : IReportingRunStore
    {
        public IReadOnlyList<ReportingRunSnapshot> ListRuns(int limit = 25) =>
            newestFirst.Take(limit).Select(static manifest => new ReportingRunSnapshot(manifest, [], Now)).ToArray();

        public ReportingOutputManifest? GetManifest(string runId) =>
            newestFirst.SingleOrDefault(manifest => manifest.RunId == runId);

        public ReportingOutputManifest? GetManifest(string tenantId, string runId) =>
            runId.Any(char.IsWhiteSpace)
                ? throw new ArgumentException("Run id must not contain whitespace.", nameof(runId))
                : newestFirst.SingleOrDefault(manifest =>
                    manifest.RunId == runId && manifest.OperationalScope?.TenantId == tenantId);

        public IReadOnlyList<ReportingRunAuditEntry> GetAudit(string runId) => [];

        public Task SaveAsync(
            ReportingOutputManifest manifest,
            IReadOnlyList<ReportingRunAuditEntry> auditTrail,
            CancellationToken ct = default) => Task.CompletedTask;
    }
}
