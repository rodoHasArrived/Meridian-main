using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Identity.Auth;
using Meridian.Tests.Application;
using Meridian.Tests.FinancialOperations.Intercompany;
using Meridian.Tests.FinancialOperations.PrivateCapital;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.OperationsContinuity;

public sealed partial class FinancialOperationsCommandCenterReadServiceTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("account")]
    [InlineData("book")]
    [InlineData("version")]
    [InlineData("nav")]
    [InlineData("cockpit-stale")]
    [InlineData("report-stale")]
    [InlineData("report-revision")]
    [InlineData("report-authority")]
    [InlineData("financial-control")]
    [InlineData("stale-control-pin")]
    public async Task DirectClose_RechecksRealSharedEvidenceAndPublishesOnlyAfterRepair(string defect)
    {
        IFinancialOperationsCommandCenterReadService? authority = null;
        var reportSupport = Substitute.For<IOperationsReportPackAuthority>();
        var supportReady = true;
        var reportAuthorityAvailable = true;
        var reportChanged = false;
        var reportRevision = new OperationsEvidenceLinkDto("accounting-report-package-revision:fixture",
            "Retained report revision fixture", null, "accounting-report-package-revision", DateTimeOffset.UtcNow);
        reportSupport.ResolveAsync(Arg.Any<OperationsContinuityWorkflowDto>(),
                "report-pack-1", "tenant-alpha", "company-alpha", Arg.Any<CancellationToken>())
            .Returns(_ => new OperationsReportPackReadinessDto(supportReady,
                supportReady ? "report-pack-1" : null, supportReady ? null : "Retained report support is stale.", [reportChanged ? reportRevision with { EvidenceId = "accounting-report-package-revision:replacement" } : reportRevision]));
        var guard = new ClosePublicationReadinessGuard(() => authority, new PublicationTenantContext(),
            () => reportAuthorityAvailable ? reportSupport : null);
        var workflowService = OperationsContinuityWorkflowServiceTests.CreateGuardedService(guard, out var repository, out var audit);
        var activity = PrivateCapitalCloseCockpitServiceTests.BuildActivity() with { ProjectedAtUtc = DateTimeOffset.UtcNow };
        var submitted = await OperationsContinuityWorkflowServiceTests.CreateApprovalSubmittedWorkflowAsync(
            workflowService, activity.LedgerBookId, "2026-06");
        var retainedWorkflow = (await repository.GetAsync(submitted.WorkflowId))!;
        retainedWorkflow.ReportPackReadiness = retainedWorkflow.ReportPackReadiness with
        {
            EvidenceLinks = retainedWorkflow.ReportPackReadiness.EvidenceLinks.Append(reportRevision).ToArray()
        };
        await repository.SaveAsync(retainedWorkflow);
        submitted.LedgerBookId.Should().Be(activity.LedgerBookId);
        submitted.PeriodId.Should().Be("2026-06");
        var approvals = await OperationsContinuityWorkflowServiceTests.ReadChecklistControlApprovalsAsync(workflowService, submitted.WorkflowId);
        var approved = await workflowService.ApproveWorkflowAsync(submitted.WorkflowId, new(
            submitted.Version, "reviewer", "reviewer", "Review retained close evidence", "report-pack-1",
            ChecklistControlApprovals: approvals));
        approved.Success.Should().BeTrue();
        var acknowledged = await workflowService.AcknowledgeChecklistTaskAsync(submitted.WorkflowId,
            "close-gate-approval", new(approved.Workflow!.Version, "reviewer", "Acknowledge completed approval evidence"));
        acknowledged.Success.Should().BeTrue();
        approvals = await OperationsContinuityWorkflowServiceTests.ReadChecklistControlApprovalsAsync(workflowService, submitted.WorkflowId);
        var workflow = acknowledged.Workflow!;
        var scope = new CloseReadinessScopeDto("fund-alpha", workflow.LedgerBookId,
            workflow.FundAccountId, "entity-master", workflow.PeriodId);
        var plans = new AccountingCloseManagementService(workflowService, ReadyPostingWorkbench());
        await RetainPublicationPlanSignOffsAsync(plans, workflow);
        var retained = (await plans.GetPeriodPlanAsync(workflow.WorkflowId))!;
        retained.ValidationIssues.Should().BeEmpty();
        retained.Tasks.Should().OnlyContain(task => task.Status == CloseTaskStatusDto.SignedOff);

        // These are retained financial-source fixtures. Both the cockpit and command center
        // project the actual, still-open workflow, and the real publication guard authorizes it.
        var currentActivity = activity;
        var journalWorkbench = Substitute.For<IManualJournalEntryWorkbenchService>();
        journalWorkbench.GetPrivateCapitalActivityAsync("fund-alpha", activity.LedgerBookId,
                Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(_ => currentActivity);
        var intercompanySchedule = IntercompanyBalanceScheduleTests.ReadySchedule("fund-alpha",
            workflow.LedgerBookId!.Value, "tenant-alpha", "company-alpha");
        var cockpitService = new PrivateCapitalCloseCockpitService(journalWorkbench, workflowService,
            intercompanyBalances: intercompanySchedule);
        var planSource = Substitute.For<IAccountingCloseManagementService>();
        ClosePeriodPlanDto? currentPlan = retained;
        planSource.GetPeriodPlanScopedAsync(workflow.WorkflowId,
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ => currentPlan);
        var bookSource = Substitute.For<ILedgerBookService>();
        bookSource.GetBookAsync(workflow.LedgerBookId!.Value, Arg.Any<CancellationToken>())
            .Returns(new LedgerBookDto(workflow.LedgerBookId!.Value, "fund-alpha", IntercompanyProposalTestData.EntityA,
                default, "Close book", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        bookSource.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>()).Returns(
            new LedgerPeriodDto[] { new(Guid.NewGuid(), workflow.LedgerBookId.Value, 2026, 6, workflow.PeriodId!,
                new(2026, 6, 1), new(2026, 6, 30), LedgerPeriodStatusDto.SoftClosed, DateTimeOffset.UtcNow, null, 1) });
        var controlReady = true;
        var control = new FinancialControl(_ => controlReady
            ? new("Ready", DateTimeOffset.UtcNow, ["reviewed-revision"])
            : new("Blocked", DateTimeOffset.UtcNow, ["unreviewed-revision"], "Review the pending financial adjustment."));
        authority = new FinancialOperationsCommandCenterReadService(workflowService,
            new OperationsCloseCalendarService(workflowService), cockpitService, bookSource,
            planSource, CreateSubjectSource(), coverage: ReadyCoverage(), financialChecks: [control]);

        var before = await authority.GetCommandCenterAsync(scope.FundProfileId, scope.LedgerBookId,
            scope.FundAccountId, scope.PeriodId, scope.EntityId, tenantId: "tenant-alpha", companyId: "company-alpha");
        before.CloseReadiness!.Blockers.Should().BeEmpty("all retained prerequisites are present before the defect");
        before.IsReadyToComplete.Should().BeTrue();
        before.ActiveWorkflow!.ClosePackage.Should().BeNull();
        before.PrivateCapitalCloseCockpit!.Lanes.Should().Contain(lane =>
            lane.LaneId == "close-package" && !lane.IsReady && !lane.RequiredForClose);
        before.PrivateCapitalCloseCockpit.Lanes.Should().Contain(lane =>
            lane.LaneId == "period-lock" && !lane.IsReady && !lane.RequiredForClose);
        before.ActiveWorkflow.EvidencePackages.Should().Contain(package =>
            package.PackageId.StartsWith("approval-history:") && package.IsReady && package.RequiredForClose);
        currentPlan = defect switch
        {
            "missing" => null,
            "stale" => retained with { EvaluatedAtUtc = DateTimeOffset.UtcNow.AddHours(-1) },
            "account" => retained with { FundAccountId = Guid.NewGuid() },
            "book" => retained with { LedgerBookId = Guid.NewGuid() },
            "version" => retained with { WorkflowVersion = retained.WorkflowVersion + 1 },
            _ => retained
        };
        if (defect == "nav")
            currentActivity = PrivateCapitalCloseCockpitServiceTests.BuildActivity(includeAdministratorNavEvidence: false)
                with
            { ProjectedAtUtc = DateTimeOffset.UtcNow };
        if (defect == "cockpit-stale")
            currentActivity = activity with { ProjectedAtUtc = DateTimeOffset.UtcNow.AddHours(-1) };
        supportReady = defect != "report-stale";
        reportChanged = defect == "report-revision";
        reportAuthorityAvailable = defect != "report-authority";
        var request = new OperationsCloseWorkflowRequestDto(workflow.Version, "ops-user", "Publish close", "report-pack-1",
            ChecklistControlApprovals: approvals, CloseScope: scope);

        controlReady = defect != "financial-control";
        var attempted = defect == "stale-control-pin"
            ? request with { EvidenceLinks = [reportRevision with { EvidenceId = "close-controls:older" }] }
            : request;
        var blocked = await workflowService.CloseWorkflowAsync(workflow.WorkflowId, attempted);
        if (defect == "stale-control-pin")
            blocked.Blockers.Should().Contain(reason => reason.Code == "FINANCIAL_CONTROLS_CHANGED");
        blocked.Success.Should().BeFalse();
        blocked.Blockers.Should().NotBeEmpty();
        (await repository.GetAsync(workflow.WorkflowId))!.IsClosed.Should().BeFalse();
        (await audit.GetTimelineAsync(workflow.WorkflowId)).Should().NotContain(entry => entry.EventType == "workflow-closed");

        currentPlan = await plans.GetPeriodPlanAsync(workflow.WorkflowId);
        currentActivity = activity with { ProjectedAtUtc = DateTimeOffset.UtcNow };
        supportReady = true;
        reportChanged = false;
        reportAuthorityAvailable = true;
        controlReady = true;
        var repaired = await workflowService.CloseWorkflowAsync(workflow.WorkflowId, request);
        repaired.Success.Should().BeTrue("repair must restore publication through the actual backend boundary");
        repaired.Workflow!.ClosePackage.Should().NotBeNull();
        repaired.Workflow.ClosePackage!.ChecklistControlApprovals.Should().BeEquivalentTo(approvals);
        repaired.Workflow.ClosePackage.EvidenceLinks.Should().Contain(link => link.EvidenceId.StartsWith("coverage:"));
        repaired.Workflow.ClosePackage.EvidenceLinks.Should().Contain(link => link.EvidenceId.StartsWith("coverage-disposition:"));
        repaired.Workflow.ClosePackage.EvidenceLinks.Should().ContainSingle(link =>
            link.EvidenceId == $"close-controls:{before.CloseReadiness.FinancialEvidenceVersion}");
        (await repository.GetAsync(workflow.WorkflowId))!.IsClosed.Should().BeTrue();
        (await audit.GetTimelineAsync(workflow.WorkflowId)).Should().ContainSingle(entry => entry.EventType == "workflow-closed");
    }

    private static async Task RetainPublicationPlanSignOffsAsync(AccountingCloseManagementService plans,
        OperationsContinuityWorkflowDto workflow)
    {
        var plan = (await plans.GetPeriodPlanAsync(workflow.WorkflowId))!;
        foreach (var task in plan.Tasks)
        {
            foreach (var requirement in task.SignOffRequirements)
            {
                for (var count = requirement.ApprovedCount; count < requirement.RequiredApprovalCount; count++)
                {
                    var actor = $"independent-{task.TaskId}-{count}";
                    var evidence = $"/evidence/signoff/{workflow.WorkflowId:D}/ledger-book/{workflow.LedgerBookId:D}/{task.TaskId}/{requirement.Role}";
                    await plans.SignOffCloseTaskAsync(new(workflow.WorkflowId, task.TaskId, requirement.Role,
                        ManualJournalEntryStatusDto.Approved, actor, "Retained independent close-control review", [evidence]), actor);
                }
            }
        }
    }

    private sealed class PublicationTenantContext : IWorkstationTenantContextAccessor
    {
        public bool TryGetCurrent(out WorkstationTenantContext context)
        {
            context = GetRequired();
            return true;
        }

        public WorkstationTenantContext GetRequired()
            => new("tenant-alpha", "company-alpha", "controller", "Controller", UserPermission.None);
    }
}
