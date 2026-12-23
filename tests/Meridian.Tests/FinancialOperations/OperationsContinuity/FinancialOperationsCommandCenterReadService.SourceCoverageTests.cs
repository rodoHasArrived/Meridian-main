using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.OperationsContinuity;

public sealed partial class FinancialOperationsCommandCenterReadServiceTests
{
    private static ISourceCoverageReader ReadyCoverage()
    {
        var now = DateTimeOffset.UtcNow;
        var periodId = Guid.NewGuid();
        var reader = Substitute.For<ISourceCoverageReader>();
        reader.ReadAsync(Arg.Any<CloseReadinessScopeDto>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                var scope = info.ArgAt<CloseReadinessScopeDto>(0);
                var tenant = info.ArgAt<string?>(1);
                var company = info.ArgAt<string?>(2);
                var date = new DateOnly(2026, 6, 30);
                var period = new CoveragePeriod(tenant ?? "tenant", company ?? "company",
                    new(scope.FundProfileId!, scope.LedgerBookId!.Value, periodId, date));
                var account = scope.FundAccountId!.Value;
                var expected = new CoverageExpectation(period,
                    new(account, "bank", "external", "Cash", date, date, now.AddDays(1)), "controller", now);
                var missing = SourceCoverage.Evaluate(expected, [], true, now, []);
                var accepted = missing.Exceptions.Select(e => new CoverageDisposition(e.Id, "controller", "Verified manually", now));
                return SourceCoverage.Snapshot(period, account, [SourceCoverage.Evaluate(expected, [], true, now, accepted.ToArray())]);
            });
        return reader;
    }

    [Fact]
    public async Task AbsentSourceCoverageBlocksOtherwiseReadyClose()
    {
        var workflow = CreateWorkflow();
        var service = new FinancialOperationsCommandCenterReadService(new StubOperationsContinuityWorkflowService(workflow),
            new StubCloseCalendarService(ReadyCalendar(workflow)), new StubPrivateCapitalCloseCockpitService(FreshCockpit(workflow)),
            CreateBookService(), CreateClosePlanService(workflow), CreateSubjectSource());
        var result = await ReadScoped(service, workflow);
        result.CloseReadiness!.IsComplete.Should().BeFalse();
        result.CloseReadiness.Blockers.Should().Contain(b => b.ContributorId == "source-coverage");
        result.IsReadyToComplete.Should().BeFalse();
    }
}
