using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Scheduling;
using Meridian.Contracts.Backfill;
using Meridian.Core.Config;
using Xunit;
using BackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// Synthetic quota fixtures. Every expected value is worked out by hand in the comments, not
/// computed by the method under test. No provider is contacted.
/// </summary>
public sealed class BackfillQuotaCommitmentsTests
{
    private const string Provider = "synthetic";
    private const string Tenant = "research";
    private static readonly DateTimeOffset Now = new(2026, 3, 10, 14, 0, 0, TimeSpan.Zero);
    private static readonly BackfillOperationalBudgetConfig Advisory = new();
    private static readonly BackfillOperationalBudgetConfig Enforced = new(EnforceDailyAllowance: true);

    [Fact]
    public void ConcurrentReservationsCannotBothConsumeTheSameDailyAllowance()
    {
        // Fixture C: 1,000 units remain today. Job A already holds 700; job B asks for 500.
        // 1,000 - 700 = 300 remain, and 500 > 300.
        var jobA = Job(700);

        var advisory = Apply(Plan(500, dailyAllowance: 1_000), Advisory, jobA);
        advisory.QueuedCommitment!.CommittedUnits.Should().Be(700);
        advisory.QueuedCommitment.DailyRemainingAfterCommitments.Should().Be(300);
        advisory.ExceedsBudget.Should().BeTrue();
        advisory.QueuedCommitment.WouldBeRefused.Should().BeFalse("advisory budgets pace jobs instead of refusing them");

        var enforced = Apply(Plan(500, dailyAllowance: 1_000), Enforced, jobA);
        enforced.QueuedCommitment!.Enforced.Should().BeTrue();
        enforced.QueuedCommitment.WouldBeRefused.Should().BeTrue();
        var admit = () => BackfillQuotaCommitments.EnsureAdmissible(enforced, Provider);
        admit.Should().Throw<BackfillSubmissionConflictException>()
            .WithMessage("*needs 500 requests; 300 remain for 2026-03-10 UTC after 1 outstanding job(s) committing 700*");

        // 300 still fit exactly.
        var fits = Apply(Plan(300, dailyAllowance: 1_000), Enforced, jobA);
        fits.ExceedsBudget.Should().BeFalse();
        fits.QueuedCommitment!.WouldBeRefused.Should().BeFalse();
        BackfillQuotaCommitments.EnsureAdmissible(fits, Provider);
    }

    [Theory]
    [InlineData(ExecutionStatus.Completed)]
    [InlineData(ExecutionStatus.Failed)]
    [InlineData(ExecutionStatus.Cancelled)]
    public void FinishedJobsReleaseTheirCommitment(ExecutionStatus finished)
    {
        var result = Apply(Plan(500, dailyAllowance: 1_000), Enforced, Job(700, status: finished));

        result.QueuedCommitment!.OutstandingJobCount.Should().Be(0);
        result.QueuedCommitment.DailyRemainingAfterCommitments.Should().Be(1_000);
        result.QueuedCommitment.WouldBeRefused.Should().BeFalse();
    }

    [Fact]
    public void RunningJobsCountAtTheirFullEstimateAndAreDisclosed()
    {
        var result = Apply(Plan(100, dailyAllowance: 1_000), Advisory, Job(400, status: ExecutionStatus.Running));

        result.QueuedCommitment!.RunningJobCount.Should().Be(1);
        result.QueuedCommitment.CommittedUnits.Should().Be(400);
        result.QueuedCommitment.Basis.Should().Contain("may be understated");
    }

    [Fact]
    public void ObservedUsageTodayAndCommitmentsBothReduceTheAllowance()
    {
        // Provider limit 1,000/day, 10% headroom -> 900 backfill allowance. 400 already used today
        // (observed remaining 600), so 900 - 400 = 500. A queued job commits 200 -> 300 left.
        var plan = Plan(350, dailyAllowance: 900, dailyLimit: 1_000, observedDailyRemaining: 600);

        var result = Apply(plan, Enforced, Job(200));

        result.QueuedCommitment!.DailyRemainingAfterCommitments.Should().Be(300);
        result.QueuedCommitment.WouldBeRefused.Should().BeTrue();
    }

    [Fact]
    public void APlanForAnotherDayIgnoresTodaysUsageAndTodaysJobs()
    {
        // Running tomorrow: today's observed usage (400) and today's queued job do not apply.
        // Tomorrow's job (250) does: 900 - 250 = 650.
        var plan = Plan(600, dailyAllowance: 900, dailyLimit: 1_000, observedDailyRemaining: 600);
        var tomorrow = Now.AddDays(1).Date.AddHours(9);

        var result = BackfillQuotaCommitments.Apply(plan, Provider, Tenant,
            [Job(300), Job(250, scheduledAt: tomorrow)], tomorrow, Now, Enforced);

        result.QueuedCommitment!.Period.Should().Be(new DateOnly(2026, 3, 11));
        result.QueuedCommitment.OutstandingJobCount.Should().Be(1);
        result.QueuedCommitment.DailyRemainingAfterCommitments.Should().Be(650);
        result.QueuedCommitment.WouldBeRefused.Should().BeFalse();
    }

    [Fact]
    public void OnlyTheSameProviderWorkspaceAndUnitAreCommitted()
    {
        var result = Apply(Plan(100, dailyAllowance: 1_000), Advisory,
            Job(300),
            Job(500, provider: "other-provider"),
            Job(500, tenant: "other-workspace"),
            Job(500, unit: "credits"));

        result.QueuedCommitment!.OutstandingJobCount.Should().Be(2);
        result.QueuedCommitment.CommittedUnits.Should().Be(300);
        result.QueuedCommitment.UnestimatedJobCount.Should().Be(1, "a credit estimate cannot be added to a request allowance");
        result.QueuedCommitment.Basis.Should().Contain("lower bound").And.Contain("other workspaces");
    }

    [Fact]
    public void AnUnestimatedOutstandingJobBlocksAnEnforcedAllowanceRatherThanCountingAsZero()
    {
        var result = Apply(Plan(10, dailyAllowance: 1_000), Enforced, Job(null));

        result.QueuedCommitment!.UnestimatedJobCount.Should().Be(1);
        result.QueuedCommitment.DailyRemainingAfterCommitments.Should().Be(1_000);
        result.QueuedCommitment.WouldBeRefused.Should().BeTrue();
        var admit = () => BackfillQuotaCommitments.EnsureAdmissible(result, Provider);
        admit.Should().Throw<BackfillSubmissionConflictException>().WithMessage("*no comparable estimate*");
    }

    [Fact]
    public void WithoutADailyLimitCommitmentsAreReportedButNothingIsEnforced()
    {
        var result = Apply(Plan(10, dailyAllowance: null), Enforced, Job(5_000));

        result.QueuedCommitment!.CommittedUnits.Should().Be(5_000);
        result.QueuedCommitment.DailyRemainingAfterCommitments.Should().BeNull();
        result.QueuedCommitment.Enforced.Should().BeFalse();
        result.QueuedCommitment.WouldBeRefused.Should().BeFalse();
        result.ExceedsBudget.Should().BeFalse();
        result.QueuedCommitment.Basis.Should().Contain("cannot be enforced");
    }

    [Fact]
    public void AnUnknownProviderQuotaIsLeftUnchanged()
    {
        var unknown = Plan(10, dailyAllowance: 1_000) with { RequestsPerWindow = null };

        Apply(unknown, Enforced, Job(5_000)).Should().BeSameAs(unknown);
    }

    private static BackfillQuotaEstimate Apply(BackfillQuotaEstimate plan, BackfillOperationalBudgetConfig policy,
        params BackfillExecutionLog[] outstanding) =>
        BackfillQuotaCommitments.Apply(plan, Provider, Tenant, outstanding, null, Now, policy);

    private static BackfillQuotaEstimate Plan(long? expected, int? dailyAllowance, int? dailyLimit = null,
        int? observedDailyRemaining = null, string unit = "requests") =>
        new(expected, 100, 60, null, null, null, 100, null, 0, null, null, false, "synthetic")
        {
            QuotaUnit = unit,
            DailyLimit = dailyLimit ?? dailyAllowance,
            DailyBackfillAllowance = dailyAllowance,
            ObservedDailyRemaining = observedDailyRemaining
        };

    private static BackfillExecutionLog Job(long? expected, ExecutionStatus status = ExecutionStatus.Pending,
        string provider = Provider, string tenant = Tenant, string unit = "requests", DateTimeOffset? scheduledAt = null)
    {
        var request = new BackfillRequest(provider, ["SPY"], new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 9));
        return new BackfillExecutionLog
        {
            ExecutionId = Guid.NewGuid().ToString("N"),
            ScheduleName = "Workstation backfill",
            Trigger = ExecutionTrigger.Api,
            Status = status,
            ScheduledAt = scheduledAt ?? Now.AddMinutes(-5),
            FromDate = request.From!.Value,
            ToDate = request.To!.Value,
            Symbols = ["SPY"],
            WorkstationSubmission = new WorkstationBackfillSubmission(tenant, request, Now.AddMinutes(-5), scheduledAt, null,
                Plan(expected, 1_000, unit: unit))
        };
    }
}
