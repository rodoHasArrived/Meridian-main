using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meridian.Tests.Application;

public sealed class IntercompanyCloseAdvisoryTests
{
    [Fact]
    public async Task ObligationWarningsDoNotChangeAuthoritativeCloseDecision()
    {
        var workflows = Substitute.For<IOperationsContinuityWorkflowService>();
        var baseline = await new FinancialOperationsCommandCenterReadService(workflows).GetCommandCenterAsync();
        var observation = new IntercompanyObligationMonitorDto(new(2026, 11, 13), 30, DateTimeOffset.UtcNow,
            "Current", true, "synthetic-source-version", [],
            [new("intercompany.agreement.expiring", "Warning", "Agreement expiry is approaching.")], null, []);
        var source = Substitute.For<IIntercompanyCloseAdvisorySource>();
        source.GetAsync(Arg.Any<CloseReadinessScopeDto>(), "tenant-a", "company-a", Arg.Any<CancellationToken>())
            .Returns(observation);
        var actual = await new FinancialOperationsCommandCenterReadService(workflows,
            intercompanyAdvisories: source).GetCommandCenterAsync(tenantId: "tenant-a", companyId: "company-a");

        AssertSameDecision(baseline, actual);
        Assert.Same(observation, actual.CloseReadiness!.IntercompanyAdvisories);
        workflows.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task AdvisoryFailureRemainsUnavailableWithoutChangingCloseEligibility()
    {
        var workflows = Substitute.For<IOperationsContinuityWorkflowService>();
        var baseline = await new FinancialOperationsCommandCenterReadService(workflows).GetCommandCenterAsync();
        var source = Substitute.For<IIntercompanyCloseAdvisorySource>();
        source.GetAsync(Arg.Any<CloseReadinessScopeDto>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("Private provider failure details"));
        var actual = await new FinancialOperationsCommandCenterReadService(workflows,
            intercompanyAdvisories: source).GetCommandCenterAsync();

        AssertSameDecision(baseline, actual);
        Assert.Equal("Unavailable", actual.CloseReadiness!.IntercompanyAdvisories!.Status);
        Assert.False(actual.CloseReadiness.IntercompanyAdvisories.IsComplete);
        Assert.DoesNotContain("Private provider", actual.CloseReadiness.IntercompanyAdvisories.Findings.Single().Message);
        workflows.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task AdvisoryCancellationPropagatesRatherThanReturningSuccessfulCloseResponse()
    {
        using var cancellation = new CancellationTokenSource();
        var source = Substitute.For<IIntercompanyCloseAdvisorySource>();
        source.GetAsync(Arg.Any<CloseReadinessScopeDto>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>()).Returns(callInfo =>
            {
                var ct = callInfo.ArgAt<CancellationToken>(3);
                cancellation.Cancel();
                return Task.FromCanceled<IntercompanyObligationMonitorDto>(ct);
            });
        var service = new FinancialOperationsCommandCenterReadService(Substitute.For<IOperationsContinuityWorkflowService>(),
            intercompanyAdvisories: source);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetCommandCenterAsync(ct: cancellation.Token));
    }

    private static void AssertSameDecision(FinancialOperationsCommandCenterDto baseline, FinancialOperationsCommandCenterDto actual)
    {
        Assert.Equal(baseline.IsReadyToComplete, actual.IsReadyToComplete);
        Assert.Equal(baseline.CloseReadiness!.Status, actual.CloseReadiness!.Status);
        Assert.Equal(baseline.CloseReadiness.IsComplete, actual.CloseReadiness.IsComplete);
        Assert.Equal(baseline.CloseReadiness.IsReadyToClose, actual.CloseReadiness.IsReadyToClose);
        Assert.Equal(baseline.CloseReadiness.Blockers.Select(x => (x.Code, x.ContributorId, x.Message)),
            actual.CloseReadiness.Blockers.Select(x => (x.Code, x.ContributorId, x.Message)));
        Assert.Equal(baseline.QueueRows, actual.QueueRows);
        Assert.False(actual.CloseReadiness.IsReadyToClose);
    }
}
