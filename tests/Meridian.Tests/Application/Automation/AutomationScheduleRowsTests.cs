using FluentAssertions;
using Meridian.Application.Automation;
using Meridian.Application.Scheduling;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Maintenance;
using Meridian.Tests.FinancialOperations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using State = Meridian.Contracts.Workstation.AutomationStateDto;

namespace Meridian.Tests.Application.Automation;

/// <summary>Every expected state is worked out from the due time and the stated missed rule.</summary>
public sealed class AutomationScheduleRowsTests : IDisposable
{
    // A Thursday.
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-automation-rows", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    [Theory]
    [InlineData(1, State.OnSchedule)]
    [InlineData(-15, State.Due)]
    [InlineData(-16, State.Missed)]
    public void DueTime_IsMissedOnlyAfterTheGracePeriod(int minutesFromNow, State expected) =>
        AutomationBoard.FromDueTime(Now.AddMinutes(minutesFromNow), Now, TimeSpan.FromMinutes(15)).State.Should().Be(expected);

    [Fact]
    public void DueTime_WhenNotRecorded_IsUnknownRatherThanOnSchedule() =>
        AutomationBoard.FromDueTime(null, Now, TimeSpan.FromMinutes(15)).State.Should().Be(State.Unknown);

    [Theory]
    // Daily at 02:00. Finished today: the next occurrence is tomorrow.
    [InlineData("2026-12-24T02:20:00Z", State.OnSchedule)]
    // Finished yesterday: today's 02:00 is ten hours old and unrecorded, although the scheduler has moved on.
    [InlineData("2026-12-23T02:20:00Z", State.Missed)]
    public void Backfill_FindsAnOccurrenceLostAfterTheSchedulerMovedOn(string lastRun, State expected)
    {
        var schedule = new BackfillSchedule
        {
            Name = "Nightly bars",
            CronExpression = "0 2 * * *",
            CreatedAt = Now.AddDays(-30),
            ModifiedAt = Now.AddDays(-30),
            LastExecutedAt = DateTimeOffset.Parse(lastRun, null),
            NextExecutionAt = new(2026, 12, 25, 2, 0, 0, TimeSpan.Zero)
        };
        var row = AutomationScheduleRows.From(schedule,
            [new BackfillExecutionLog { Status = ExecutionStatus.Completed, CompletedAt = schedule.LastExecutedAt }], Now);
        row.State.Should().Be(expected);
        row.LastSuccessUtc.Should().Be(schedule.LastExecutedAt);
        row.LastResult.Should().Be("Completed");
        row.NextRunUtc.Should().Be(schedule.NextExecutionAt);
    }

    [Fact]
    public void Backfill_NewScheduleIsNotMissedForTimesBeforeItExisted_AndAPausedOneHasNoNextRun()
    {
        var schedule = new BackfillSchedule
        {
            CronExpression = "0 2 * * *",
            CreatedAt = Now.AddHours(-1),
            ModifiedAt = Now.AddHours(-1),
            NextExecutionAt = Now.AddHours(14)
        };
        var row = AutomationScheduleRows.From(schedule, [], Now);
        row.State.Should().Be(State.OnSchedule);
        row.LastSuccessUtc.Should().BeNull();
        row.LastResult.Should().Be("No run recorded");

        schedule.Enabled = false;
        var paused = AutomationScheduleRows.From(schedule, [], Now);
        paused.State.Should().Be(State.Paused);
        paused.NextRunUtc.Should().BeNull();
    }

    [Fact]
    public void Backfill_LastFailureIsShownAndKeepsTheEarlierSuccess()
    {
        var schedule = new BackfillSchedule
        {
            CronExpression = "0 2 * * *",
            CreatedAt = Now.AddDays(-30),
            ModifiedAt = Now.AddDays(-30),
            LastExecutedAt = Now.AddHours(-9)
        };
        var row = AutomationScheduleRows.From(schedule,
        [
            new BackfillExecutionLog { Status = ExecutionStatus.Failed, CompletedAt = Now.AddHours(-9), ErrorMessage = "Provider refused." },
            new BackfillExecutionLog { Status = ExecutionStatus.Completed, CompletedAt = Now.AddDays(-1) }
        ], Now);
        row.State.Should().Be(State.Failed);
        row.Detail.Should().Be("Provider refused.");
        row.LastSuccessUtc.Should().Be(Now.AddDays(-1));
    }

    [Fact]
    public void Maintenance_ReportsAMissedDueTimeAndARunningClaim()
    {
        var schedule = new ArchiveMaintenanceSchedule { Name = "Health check", NextExecutionAt = Now.AddHours(-1) };
        AutomationScheduleRows.From(schedule, [], Now).State.Should().Be(State.Missed);

        schedule.PendingExecution = new ArchiveMaintenanceExecutionClaim { OccurrenceAt = Now.AddHours(-1), State = ArchiveMaintenanceClaimState.Running };
        AutomationScheduleRows.From(schedule, [], Now).State.Should().Be(State.Running);
    }

    [Fact]
    public void Statement_FailedAttemptIsNotASuccess_AndTheAccountNumberIsNotShown()
    {
        var schedule = new StatementFetchSchedule("s1", "ibflex", "DE89370400440532013000", "fund-account", "Example Bank", null, "default",
            CadenceHours: 24, Enabled: true, LastRunAtUtc: Now.AddDays(-2), LastRunStatus: "Failed: TimeoutException", LastAttemptAtUtc: Now.AddHours(-1));
        var row = AutomationScheduleRows.From(schedule, Now);
        row.State.Should().Be(State.Failed);
        row.LastSuccessUtc.Should().Be(Now.AddDays(-2));
        row.NextRunUtc.Should().Be(Now.AddHours(23));
        row.ToString().Should().NotContain("DE89370400440532013000");
    }

    [Fact]
    public async Task RecurringJournals_AreScopedToOneTenantAndNameBlockedAndMissedRuns()
    {
        var store = new FileRecurringJournalStore(_directory);
        await store.InitializeAsync();
        await using var session = await store.OpenSessionAsync();
        var scope = RecurringJournalStoreTests.Scope;
        var schedule = RecurringJournalStoreTests.Schedule();
        await session.RegisterTemplateAsync(RecurringJournalStoreTests.Template(), "controller", 0, schedule.CreatedAtUtc);
        var definition = await session.RegisterScheduleAsync(schedule, scope, [RecurringJournalStoreTests.Evidence()], "controller", 0, schedule.CreatedAtUtc);
        var first = schedule.EffectiveAtUtcFor(0);
        var registered = definition.RegisteredAtUtc > first ? definition.RegisteredAtUtc : first;

        AutomationScheduleRows.From(session, "another-tenant", scope.CompanyId, registered).Should().BeEmpty();

        var missed = AutomationScheduleRows.From(session, scope.TenantId, scope.CompanyId, registered.AddHours(1)).Should().ContainSingle().Which;
        missed.State.Should().Be(State.Missed);
        missed.LastSuccessUtc.Should().BeNull();
        missed.NextRunUtc.Should().Be(schedule.EffectiveAtUtcFor(1));

        var claim = await session.ClaimAsync(schedule.ScheduleId, schedule.EffectiveDateFor(0), 1, 1, registered);
        await session.SetOutcomeAsync(claim.OccurrenceKey, RecurringOccurrenceState.Blocked, "The period is locked.", "p1", null, null, registered);
        var blocked = AutomationScheduleRows.From(session, scope.TenantId, scope.CompanyId, registered.AddHours(1)).Single();
        blocked.State.Should().Be(State.Blocked);
        blocked.Detail.Should().Be("The period is locked.");
    }

    [Fact]
    public async Task RecurringJournal_DraftedBeforeItsPeriodClosedStaysASuccess_ButALostDraftIsBlocked()
    {
        var store = new FileRecurringJournalStore(_directory);
        await store.InitializeAsync();
        await using var session = await store.OpenSessionAsync();
        var scope = RecurringJournalStoreTests.Scope;
        var schedule = RecurringJournalStoreTests.Schedule();
        await session.RegisterTemplateAsync(RecurringJournalStoreTests.Template(), "controller", 0, schedule.CreatedAtUtc);
        await session.RegisterScheduleAsync(schedule, scope, [RecurringJournalStoreTests.Evidence()], "controller", 0, schedule.CreatedAtUtc);
        var drafted = schedule.EffectiveAtUtcFor(0).AddMinutes(1);
        var claim = await session.ClaimAsync(schedule.ScheduleId, schedule.EffectiveDateFor(0), 1, 1, drafted);
        await session.SetOutcomeAsync(claim.OccurrenceKey, RecurringOccurrenceState.Drafted, null, "p1", null, null, drafted);
        AutomationScheduleDto Row(DateTimeOffset now) => AutomationScheduleRows.From(session, scope.TenantId, scope.CompanyId, now).Single();

        // A fault with no closed period is a live problem, though the draft itself still counts.
        await session.SetOutcomeAsync(claim.OccurrenceKey, RecurringOccurrenceState.Blocked, "The retained draft is missing.", "p1", null, null, drafted.AddDays(1));
        var lost = Row(drafted.AddDays(1));
        lost.State.Should().Be(State.Blocked);
        lost.Detail.Should().Be("The retained draft is missing.");
        lost.LastSuccessUtc.Should().Be(drafted);

        var closed = drafted.AddDays(10);
        await session.SetOutcomeAsync(claim.OccurrenceKey, RecurringOccurrenceState.Blocked, "Period is Closed; lock owner: controller.", "p1", "controller", "/reopen", closed);
        var row = Row(closed);
        row.State.Should().Be(State.OnSchedule);
        row.Detail.Should().BeNull();
        row.LastSuccessUtc.Should().Be(drafted);
        row.LastResult.Should().Be($"Draft made, {claim.EffectiveDate:yyyy-MM-dd}; that period is now closed");

        // The closed month must not hide that the next one never ran.
        Row(schedule.EffectiveAtUtcFor(1).AddHours(1)).State.Should().Be(State.Missed);

        // A changed definition needs correcting, but does not erase the draft that was made.
        await session.RegisterScheduleAsync(RecurringJournalStoreTests.Schedule(50m), scope, [RecurringJournalStoreTests.Evidence()], "controller", 1, closed);
        var changed = Row(closed);
        changed.State.Should().Be(State.Blocked);
        changed.LastSuccessUtc.Should().Be(drafted);
    }

    [Theory]
    // Judged as of Wednesday, tried this morning: next due Friday 00:00.
    [InlineData("2026-12-23", "2026-12-24T01:00:00Z", State.OnSchedule, "2026-12-25T00:00:00Z")]
    // Last judged as of Monday and tried on Tuesday: Wednesday's recheck was never tried.
    [InlineData("2026-12-21", "2026-12-22T01:00:00Z", State.Missed, null)]
    public void BondStudy_IsMissedWhenAWeekdayPassedWithoutAnAttempt(string judged, string attempted, State expected, string? next)
    {
        var id = Guid.NewGuid();
        var request = new BondOpportunityRequest(new BondScreeningQuery(new DateOnly(2026, 11, 2), Now.AddDays(-50), new DateOnly(2027, 1, 1), new DateOnly(2030, 1, 1)), new DateOnly(2026, 11, 4), null!);
        var study = new BondOpportunityStudy(id, "Short bonds", Now.AddDays(-50), "analyst", new("m1", request, Now.AddDays(-50), [], [], [], [], ""));
        var monitor = new BondOpportunityMonitorState("t", "c", new(id, "Short bonds", true, "analyst", Now.AddDays(-40), []),
            DateOnly.Parse(judged, null), DateTimeOffset.Parse(attempted, null), null);
        var row = AutomationScheduleRows.From(monitor, study, Now);
        row.State.Should().Be(expected);
        row.NextRunUtc.Should().Be(next is null ? null : DateTimeOffset.Parse(next, null));
        AutomationScheduleRows.From(monitor, null, Now).State.Should().Be(State.Blocked);
    }

    [Fact]
    public async Task Board_NamesSourcesItCouldNotReadAndKeepsTheRest()
    {
        var row = new AutomationScheduleDto("a", "A", AutomationKindDto.Report, State.OnSchedule, null, "No run recorded", null);
        var refusedRead = false;
        var board = await AutomationBoard.BuildAsync(
        [
            new("good", "Good", "rule", true, _ => Task.FromResult<IReadOnlyList<AutomationScheduleDto>>([row])),
            new("empty", "Empty", "rule", true, _ => Task.FromResult<IReadOnlyList<AutomationScheduleDto>>([])),
            new("absent", "Absent", "rule", true, null),
            new("broken", "Broken", "rule", true, _ => throw new IOException("/secret/path")),
            new("slow", "Slow", "rule", true, async ct => { await Task.Delay(Timeout.Infinite, ct); return []; }),
            new("refused", "Refused", "rule", false, _ => { refusedRead = true; return Task.FromResult<IReadOnlyList<AutomationScheduleDto>>([row]); })
        ], Now, NullLogger.Instance, CancellationToken.None, TimeSpan.FromMilliseconds(200));

        board.Schedules.Should().ContainSingle();
        board.Sources.Select(source => (source.Id, source.State, source.ScheduleCount)).Should().Equal(
            ("good", AutomationSourceStateDto.Read, 1), ("empty", AutomationSourceStateDto.Read, 0),
            ("absent", AutomationSourceStateDto.Unavailable, null), ("broken", AutomationSourceStateDto.Unavailable, null),
            ("slow", AutomationSourceStateDto.Unavailable, null), ("refused", AutomationSourceStateDto.NotPermitted, null));
        board.Sources.Should().NotContain(source => source.Detail != null && source.Detail.Contains("/secret/path"));
        refusedRead.Should().BeFalse();
    }
}
