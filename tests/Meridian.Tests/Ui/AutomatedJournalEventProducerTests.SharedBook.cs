using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Reporting;
using Meridian.Tests.Application;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class AutomatedJournalEventProducerTests
{
    private static async Task AssertSharedBookHandoffAsync(
        AccountSummaryDto account, IAccountQueryService accounts, AccountingClosePostingContext context,
        AccountingClosePostingCommand command, LedgerPeriodDto period, ReportingReconciliationEvidenceReceipt key,
        Func<IOperationsContinuityWorkflowService, IReportingReconciliationEvidenceRetentionStore,
            AccountingClosePostingWorkbenchBridge> createBridge)
    {
        var reader = Substitute.For<IOperationsContinuityWorkflowService>();
        var first = await ClosedMemberAsync("2026-06");
        var second = await ClosedMemberAsync(period.PeriodId.ToString("D"));
        accounts.ListAccountsAsync(null, null, null, Arg.Any<CancellationToken>()).Returns(
            new[] { account with { AccountId = first.FundAccountId },
                account with { AccountId = second.FundAccountId, AccountCode = "fees" } });

        foreach (var (owner, follower) in new[] { (first, second), (second, first) })
        {
            var store = new InMemoryReportingReconciliationEvidenceStore();
            var bridge = createBridge(reader, store);
            Task<LedgerPeriodDto> Finish(OperationsContinuityWorkflowDto member) =>
                bridge.FinalizeHardCloseAsync(context with
                {
                    WorkflowId = member.WorkflowId,
                    FundAccountId = member.FundAccountId,
                    PeriodId = member.PeriodId
                }, command);
            (await Finish(owner)).Should().Be(period);
            (await Finish(follower)).Should().Be(period);

            foreach (var changed in new[] { owner with { Status = OperationsWorkflowStatusDto.ReadyForClose },
                owner with { Approvals = owner.Approvals.Select(a => a with { ApprovalId = "changed" }).ToArray() } })
            {
                reader.GetAsync(owner.WorkflowId, Arg.Any<CancellationToken>()).Returns(changed);
                var retry = () => Finish(follower);
                await retry.Should().ThrowAsync<ReportingCloseEvidenceHandoffException>();
            }
            reader.GetAsync(owner.WorkflowId, Arg.Any<CancellationToken>()).Returns(owner);
            (await Finish(follower)).Should().Be(period);
            var retained = await store.GetExactAsync(key.TenantId, key.OrganizationId, key.CompanyId, key.FundId,
                key.LedgerBookId, key.AccountingPeriodId, key.AccountingBasis, key.AsOfDate, key.SourceCheckpointId,
                key.SourceCheckpointHash);
            ReportingReconciliationEvidenceValidation.RequireCommittedCloseWorkflow(retained!)
                .WorkflowId.Should().Be(owner.WorkflowId.ToString("D"));
        }

        async Task<OperationsContinuityWorkflowDto> ClosedMemberAsync(string periodKey)
        {
            var guard = Substitute.For<IClosePublicationReadinessGuard>();
            guard.ValidateWithEvidenceAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CloseReadinessScopeDto?>(),
                    Arg.Any<Action<IReadOnlyList<string>>>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<OperationsWorkflowBlockerDto>());
            var service = OperationsContinuityWorkflowServiceTests.CreateGuardedService(guard, out _, out _);
            var workflow = await OperationsContinuityWorkflowServiceTests.CreateApprovalSubmittedWorkflowAsync(
                service, BookId, periodKey);
            var id = workflow.WorkflowId;
            var approved = await service.ApproveWorkflowAsync(id, new OperationsApprovalDecisionRequestDto(
                workflow.Version, "reviewer", "reviewer", "Approved close", "report-pack-1",
                EvidenceLinks: [new("approval-1", "Close approval", null, "reviewer", AsOf)],
                ChecklistControlApprovals: await OperationsContinuityWorkflowServiceTests.ReadChecklistControlApprovalsAsync(service, id)));
            approved.Success.Should().BeTrue();
            var closed = await service.CloseWorkflowAsync(id, new OperationsCloseWorkflowRequestDto(
                approved.Workflow!.Version, "ops-user", "Close workflow", "report-pack-1",
                ChecklistControlApprovals: await OperationsContinuityWorkflowServiceTests.ReadChecklistControlApprovalsAsync(service, id),
                CloseScope: new("fund-alpha", BookId, workflow.FundAccountId, account.EntityId.ToString(), periodKey)));
            closed.Success.Should().BeTrue();
            var timeline = await service.GetTimelineAsync(id);
            reader.GetAsync(id, Arg.Any<CancellationToken>()).Returns(closed.Workflow!);
            reader.GetTimelineAsync(id, Arg.Any<CancellationToken>()).Returns(timeline);
            return closed.Workflow!;
        }
    }
}
