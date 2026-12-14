using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.Ui.Services.Services.Accounting;
using Meridian.Wpf.ViewModels.Accounting;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed partial class AccountingCloseViewModelTests
{
    [Fact]
    public async Task Reopen_RequiresALockedPeriodAndEveryGovernanceField_ThenSendsTheScopedRequest()
    {
        using var authentication = CreateControllerAuthentication();
        var workflowId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var openPlan = BuildClosePlan(Guid.Parse("11111111-2222-3333-4444-555555555555")) with { WorkflowVersion = 9 };
        var lockedPlan = openPlan with { IsPeriodLocked = true };
        var service = Substitute.For<IAccountingCloseManagementService>();
        service.ReopenClosePeriodScopedAsync(Arg.Any<ReopenClosePeriodRequestDto>(), Arg.Any<string>(),
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new ClosePeriodReopenResultDto(true, openPlan with { WorkflowVersion = 10 }, null, null));
        var viewModel = new AccountingCloseViewModel(
            Substitute.For<IAccountingProjectionQueryService>(), service, authentication.Session);

        viewModel.ApplyClosePlan(workflowId, 9, openPlan);
        viewModel.ReopenClosePeriodCommand.CanExecute(null).Should().BeFalse("an open period cannot be reopened");

        viewModel.ApplyClosePlan(workflowId, 9, lockedPlan);
        viewModel.ReopenRationale = "Custodian restated the month-end cash balance.";
        viewModel.ReopenIncidentId = "INC-2041";
        viewModel.ReopenJustification = "Cash break exceeds materiality.";
        viewModel.ReopenApprovalReference = "APR-77";
        viewModel.ReopenImpactSummary = "Cash and NAV for 2026-05.";
        viewModel.ReopenClosePeriodCommand.CanExecute(null).Should().BeFalse("an evidence link is required");
        viewModel.ClosePeriodReopenStatusText.Should().Contain("evidence link");

        viewModel.ReopenEvidenceLinksText = "https://evidence.example/custodian-restatement\n\n  https://evidence.example/approval  ";
        viewModel.ReopenClosePeriodCommand.CanExecute(null).Should().BeTrue();

        await viewModel.ReopenClosePeriodCommand.ExecuteAsync(null);

        await service.Received(1).ReopenClosePeriodScopedAsync(
            Arg.Is<ReopenClosePeriodRequestDto>(request =>
                request.WorkflowId == workflowId
                && request.ExpectedWorkflowVersion == 9
                && request.Role == "Controller"
                && request.IncidentId == "INC-2041"
                && request.EvidenceLinks.SequenceEqual(new[]
                {
                    "https://evidence.example/custodian-restatement",
                    "https://evidence.example/approval",
                })),
            "desktop-controller", "company-alpha", "company-alpha", Arg.Any<CancellationToken>());
        viewModel.ClosePeriodReopenStatusText.Should().StartWith("Reopened close period");
        viewModel.ReopenClosePeriodCommand.CanExecute(null).Should().BeFalse("the returned plan is open again");
    }
}
