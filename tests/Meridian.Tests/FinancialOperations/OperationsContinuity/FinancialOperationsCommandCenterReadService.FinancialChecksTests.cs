using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;

namespace Meridian.Tests.FinancialOperations.OperationsContinuity;

public sealed partial class FinancialOperationsCommandCenterReadServiceTests
{
    [Theory]
    [InlineData("blocked", "Blocked")]
    [InlineData("failed", "Unavailable")]
    [InlineData("missing-proof", "Unavailable")]
    [InlineData("old", "Stale")]
    [InlineData("new-revision", "Stale")]
    [InlineData("new-requirement", "Stale")]
    [InlineData("removed", "Stale")]
    public async Task FinancialChecks_RequireStableEvidenceAndRedactProviderFailures(string scenario, string status)
    {
        var workflow = CreateWorkflow();
        var control = new FinancialControl(attempt => scenario switch
        {
            "blocked" => new("Blocked", DateTimeOffset.UtcNow, ["journal-1"], "Approve the adjustment."),
            "failed" => throw new IOException("private details"),
            "missing-proof" => new("Ready", DateTimeOffset.UtcNow, []),
            "old" => new("Ready", DateTimeOffset.UtcNow.AddMinutes(-7), ["old"]),
            "new-requirement" when attempt == 1 => null,
            "removed" when attempt == 2 => null,
            _ => new("Ready", DateTimeOffset.UtcNow, [$"v{attempt}"])
        });
        var result = (await ReadScoped(FinancialReader(workflow, control), workflow)).CloseReadiness!;
        result.IsReadyToClose.Should().BeFalse();
        var blocker = result.Blockers.Should().ContainSingle(b => b.ContributorId == "classification").Which;
        blocker.Type.Should().Be(status);
        blocker.Message.Should().NotContain("private details");
        if (scenario == "blocked")
            blocker.RecordIds.Should().Equal("journal-1");
    }

    [Fact]
    public async Task FinancialChecks_DistinguishAbsentStableAndRevisedEvidence()
    {
        var workflow = CreateWorkflow();
        var control = new FinancialControl(attempt => attempt <= 2 ? null : new("Ready", DateTimeOffset.UtcNow,
            attempt > 6 ? ["A", "C"] : attempt % 2 == 0 ? ["A", "B"] : ["B", "A"]));
        var service = FinancialReader(workflow, control);
        var legacy = (await ReadScoped(service, workflow)).CloseReadiness!;
        legacy.IsReadyToClose.Should().BeTrue();
        legacy.FinancialEvidenceVersion.Should().BeNull();
        var accepted = (await ReadScoped(service, workflow)).CloseReadiness!;
        accepted.IsReadyToClose.Should().BeTrue();
        accepted.FinancialEvidenceVersion.Should().NotBeNullOrEmpty();
        (await ReadScoped(service, workflow)).CloseReadiness!.FinancialEvidenceVersion.Should().Be(accepted.FinancialEvidenceVersion);
        (await ReadScoped(service, workflow)).CloseReadiness!.FinancialEvidenceVersion.Should().NotBe(accepted.FinancialEvidenceVersion);
    }

    private static FinancialOperationsCommandCenterReadService FinancialReader(OperationsContinuityWorkflowDto workflow,
        IFinancialCloseContributor control)
        => new(new StubOperationsContinuityWorkflowService(workflow), new StubCloseCalendarService(ReadyCalendar(workflow)),
            new StubPrivateCapitalCloseCockpitService(FreshCockpit(workflow)), CreateBookService(), CreateClosePlanService(workflow),
            CreateSubjectSource(), coverage: ReadyCoverage(), financialChecks: [control]);

    private sealed class FinancialControl(Func<int, FinancialCloseCheckDto?> read) : IFinancialCloseContributor
    {
        private int _attempt;
        public string ContributorId => "classification";
        public string Owner => "Accounting";

        public Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope, string? tenantId, string? companyId, CancellationToken ct)
            => Task.FromResult(read(++_attempt));
    }

    [Fact]
    public async Task FinancialChecks_RejectChangesAndLostRequirementsAtLockWithoutReenteringTheWorkflow()
    {
        var workflow = CreateWorkflow();
        var control = new FinancialControl(i => i switch
        {
            4 => new("Ready", DateTimeOffset.UtcNow, ["other"]),
            5 => null,
            6 => new("Blocked", DateTimeOffset.UtcNow, ["current"]),
            7 => throw new IOException("unavailable"),
            _ => new("Ready", DateTimeOffset.UtcNow, ["current"])
        });
        var service = FinancialReader(workflow, control);
        var accepted = (await ReadScoped(service, workflow)).CloseReadiness!;
        Task<bool> Verify(CloseReadinessScopeDto scope) => service.MatchesFinancialEvidenceAsync(
            scope, accepted.FinancialEvidenceVersion!, "tenant", "company", CancellationToken.None);
        (await Verify(accepted.Scope)).Should().BeTrue();
        for (var i = 0; i < 4; i++)
            (await Verify(accepted.Scope)).Should().BeFalse();
        (await Verify(accepted.Scope with { PeriodId = "next-period" })).Should().BeFalse();
    }
}
