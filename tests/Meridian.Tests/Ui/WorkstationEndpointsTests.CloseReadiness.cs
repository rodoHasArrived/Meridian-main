using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    // This transport scenario supplies an explicit reviewed decision and uses the real
    // publication guard. Real contributor freshness and repair are covered by publication tests.
    private sealed class HttpTransitionCloseAuthority(CloseReadinessScopeDto retainedScope) : IFinancialOperationsCommandCenterReadService
    {
        public OperationsContinuityWorkflowDto? Workflow { get; set; }
        public List<(CloseReadinessScopeDto Scope, string? TenantId, string? CompanyId)> Requests { get; } = [];

        public Task<FinancialOperationsCommandCenterDto> GetCommandCenterAsync(string? fundProfileId = null,
            Guid? ledgerBookId = null, Guid? fundAccountId = null, string? periodId = null, string? entityId = null,
            CancellationToken ct = default, string? tenantId = null, string? companyId = null)
        {
            ct.ThrowIfCancellationRequested();
            var scope = new CloseReadinessScopeDto(fundProfileId, ledgerBookId, fundAccountId, entityId, periodId);
            Requests.Add((scope, tenantId, companyId));
            var ready = scope == retainedScope && tenantId == "tenant-test" && companyId == "tenant-test"
                && Workflow is { CloseReadiness.IsReadyToClose: true } workflow && workflow.LedgerBookId == ledgerBookId
                && workflow.FundAccountId == fundAccountId && workflow.PeriodId == periodId;
            var now = DateTimeOffset.UtcNow;
            var projection = new CloseReadinessProjectionDto(scope, now, ready ? "Ready" : "Blocked", ready, ready,
                [new("reviewed-http-fixture", "Controller", ready ? "Ready" : "ScopeMismatch", now, ["retained-http-close-review"]),
                    new("source-coverage", "Reconciliation", ready ? "Ready" : "Incomplete", now, ["coverage:http-fixture"])],
                ready ? [] : [new("close.fixture.scope", "reviewed-http-fixture", "ScopeMismatch", 1, "Critical", "Controller",
                    "The retained close review does not cover the requested subject.", ["retained-http-close-review"])]);
            return Task.FromResult(new FinancialOperationsCommandCenterDto(now, fundProfileId, ledgerBookId, fundAccountId,
                periodId, projection.Status, ready, "Explicit close review for the HTTP transition scenario.", 0, 0, 0, [], [],
                ActiveWorkflow: Workflow, CloseReadiness: projection));
        }
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("backfill")]
    public async Task SourceCoverage_ReadPermissionCannotAuthorizeExceptionActions(string action)
    {
        await using var app = await CreateAppAsync(currentUserPermissions: UserPermission.ViewLedgerReports);
        var response = await app.GetTestClient().PostAsJsonAsync($"{UiApiRoutes.ReconciliationSourceCoverage}/{action}",
            new { snapshotId = "snapshot", exceptionId = "issue", rationale = "reviewed" });
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SourceCoverageBackfill_OfAClosedPeriod_AnswersWithThePlainReason()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var start = new DateOnly(2026, 6, 1);
            var june = new StatementAccountingScope("fund-alpha", Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 6, 30));
            var account = Guid.NewGuid();
            CoverageSourceScopeAuthorization authorized = (period, _, _, _) => Task.FromResult<StatementAccountingScope?>(period.Scope);
            var ingestion = Substitute.For<IStatementFetchIngestionAuthority>();
            ingestion.IsPeriodClosedAsync(Arg.Any<StatementFetchAuthorizationCommand>(), Arg.Any<CancellationToken>()).Returns(true);
            ingestion.AuthorizeAsync(Arg.Any<StatementFetchAuthorizationCommand>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromException<StatementAccountingScope>(new InvalidOperationException("internal-detail")));
            await using var app = await CreateAppAsync(services =>
            {
                services.AddStatementReconciliationServices(root.FullName);
                services.AddSingleton(authorized);
                services.AddSingleton<StatementCoverageService>();
                services.AddSingleton(ingestion);
            }, currentUserPermissions: UserPermission.ManageLedgerReports | UserPermission.AdminMaintenance);
            var schedules = app.Services.GetRequiredService<IStatementFetchScheduleStore>();
            await schedules.UpsertAsync(new StatementFetchSchedule("daily", "fetching", "external", account.ToString("D"), "bank",
                null, "statement-default", 24, true, TenantId: "tenant-test", CompanyId: "tenant-test", PeriodStart: start,
                PeriodEnd: june.AsOfDate, AccountingScope: june, RollForward: true));
            var coverage = app.Services.GetRequiredService<StatementCoverageService>();
            await coverage.DeclareAsync(new CoveragePeriod("tenant-test", "tenant-test", june, start),
                new ExpectedSource(account, "bank", "external", "Activity", start, june.AsOfDate, DateTimeOffset.UtcNow.AddDays(1), ScheduleId: "daily"),
                "controller", default);
            await schedules.AdvancePeriodAsync("daily", june, new(new DateOnly(2026, 7, 1),
                june with { AccountingPeriodId = Guid.NewGuid(), AsOfDate = new DateOnly(2026, 7, 31) }));
            var snapshot = (await coverage.ReadAsync(new CloseReadinessScopeDto("fund-alpha", june.LedgerBookId, account, null,
                june.AccountingPeriodId.ToString("D")), "tenant-test", "tenant-test", default))!;

            var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.ReconciliationSourceCoverageBackfill,
                new { snapshotId = snapshot.Id, exceptionId = snapshot.Rows.Single().Exceptions.Single(e => e.Kind == "Gap").Id });

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync()).Should().Contain("The period ending 2026-06-30 is closed")
                .And.NotContain("internal-detail").And.NotContain("Exception");
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task CloseReadinessRoute_MissingScopeReturnsBlockingProjection()
    {
        var workflows = Substitute.For<IOperationsContinuityWorkflowService>();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IFinancialOperationsCommandCenterReadService>(
            new FinancialOperationsCommandCenterReadService(workflows)), currentUserPermissions: UserPermission.AdminMaintenance);
        var response = await app.GetTestClient().GetAsync(UiApiRoutes.FinancialOperationsCommandCenter + "?fundProfileId=fund-alpha");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<FinancialOperationsCommandCenterDto>(ServerJsonOptions);
        payload!.IsReadyToComplete.Should().BeFalse();
        payload.CloseReadiness!.Blockers.Should().Contain(b => b.Code == "close.scope.required");
        workflows.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task CloseReadinessRoute_UnregisteredAuthorityReturnsUnavailable()
    {
        await using var app = await CreateAppAsync(currentUserPermissions: UserPermission.AdminMaintenance);
        var response = await app.GetTestClient().GetAsync(UiApiRoutes.FinancialOperationsCommandCenter + "?fundProfileId=fund-alpha");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task CloseReadinessRoute_UnauthorizedCallerCannotReadCloseEvidence()
    {
        await using var app = await CreateAppAsync(currentUserPermissions: UserPermission.ViewReporting);
        var response = await app.GetTestClient().GetAsync(UiApiRoutes.FinancialOperationsCommandCenter + "?fundProfileId=fund-alpha");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
