using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Xunit;
using State = Meridian.Contracts.Workstation.AutomationStateDto;

namespace Meridian.Tests.Ui;

/// <summary>Board rows for reports, monthly journals, valuations, discovery screens and the daily broker comparison.</summary>
public sealed class AutomationEndpointRowsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(ReportingScheduleStateDto.Active, 60, State.OnSchedule)]
    [InlineData(ReportingScheduleStateDto.Active, -60, State.Missed)]
    [InlineData(ReportingScheduleStateDto.Paused, -60, State.Paused)]
    public void Report_FollowsItsDueTimeOnlyWhileActive(ReportingScheduleStateDto scheduleState, int minutes, State expected)
    {
        var row = AutomationEndpoints.From(new ReportingScheduleRecordDto("r1", "nav-pack", "0 8 * * *", new DateOnly(2026, 12, 23),
            Now.AddMinutes(minutes), 1, "operator", scheduleState, Now.AddDays(-9), Now.AddDays(-1)), Now);
        row.State.Should().Be(expected);
        row.LastSuccessUtc.Should().BeNull();
        row.NextRunUtc.Should().Be(expected == State.OnSchedule ? Now.AddMinutes(minutes) : null);
    }

    [Fact]
    public void MonthlyJournal_KeepsTheLastSuccessWhenALaterRunIsBlocked()
    {
        var item = new AutomatedJournalScheduleWorkItem("m1", AutomatedJournalScheduleKind.FeeAccrual, "fund", Guid.NewGuid(), "2026-11", "entity", "USD",
            new(2026, 11, 1), new(2026, 11, 30), new(2026, 12, 1), new(0, 0), "UTC", "operator", ScheduledForUtc: Now.AddDays(-23),
            State: AutomatedJournalScheduleStateDto.Blocked, Blockers: ["NAV is missing."],
            RunHistory:
            [
                new("k1", Now.AddDays(-54), Now.AddDays(-54), Now.AddDays(-54), AutomatedJournalScheduleStateDto.DraftReady, "Draft ready."),
                new("k2", Now.AddDays(-23), Now.AddDays(-23), Now.AddDays(-23), AutomatedJournalScheduleStateDto.Blocked, "Blocked.")
            ]);
        var row = AutomationEndpoints.From(item, Now);
        row.State.Should().Be(State.Blocked);
        row.Detail.Should().Be("NAV is missing.");
        row.LastSuccessUtc.Should().Be(Now.AddDays(-54));
        row.LastResult.Should().Be("Blocked.");
    }

    [Theory]
    [InlineData(DailyValuationScheduleStateDto.DraftReady, State.OnSchedule, true)]
    [InlineData(DailyValuationScheduleStateDto.Failed, State.Failed, false)]
    public void Valuation_DatesASuccessOnlyWhenTheLastRunSucceeded(DailyValuationScheduleStateDto last, State expected, bool dated)
    {
        var item = new DailyValuationScheduleWorkItem("v1", "fund", "USD", "operator", Guid.NewGuid(), Guid.NewGuid(), Now.AddHours(9), [],
            "policy", "Closing prices", "Level 1", "approver", Now.AddDays(-30), "Daily", State: last, LastRunAtUtc: Now.AddHours(-15), LastSummary: "Summary.");
        var row = AutomationEndpoints.From(item, Now);
        row.State.Should().Be(expected);
        row.LastSuccessUtc.Should().Be(dated ? Now.AddHours(-15) : null);
        row.NextRunUtc.Should().Be(Now.AddHours(9));
    }

    [Fact]
    public void DiscoveryScreen_IsMissedThreeHoursIntoTheDay_ButNotBeforeItWasSwitchedOn()
    {
        var saved = new StrategyBuilderDiscoverySavedScreen("d1", "Trend", Now.AddDays(-9), "operator", new(),
            Monitor: new("t", "c", "operator", Now.AddDays(-9)));
        AutomationEndpoints.From(saved, Now).State.Should().Be(State.Missed);
        AutomationEndpoints.From(saved with { Monitor = saved.Monitor! with { EnabledAt = Now.AddMinutes(-30) } }, Now).State.Should().Be(State.Due);
    }

    [Fact]
    public void BrokerComparison_SeparatesTheDailyRunFromAnotherPersonsRunAndFromNoEvidence()
    {
        // The daily time is 10:00 UTC, two hours ago.
        var options = new ProviderLedgerDailyReconciliationOptions { UtcHour = 10 };
        var target = new ProviderLedgerDailyReconciliationTarget("t", "c", "fund", Guid.NewGuid());
        var today = ProviderLedgerDailyReconciliationWorker.OperationId(target, new DateOnly(2026, 12, 24));
        var yesterday = ProviderLedgerDailyReconciliationWorker.OperationId(target, new DateOnly(2026, 12, 23));

        var ran = AutomationEndpoints.From(target, options, Latest(today, OperationTerminalState.Succeeded, Now.AddHours(-2)), Now);
        ran.State.Should().Be(State.OnSchedule);
        ran.LastSuccessUtc.Should().Be(Now.AddHours(-2));
        ran.LastResult.Should().Be("Compared, 2 differences");
        ran.NextRunUtc.Should().Be(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));

        AutomationEndpoints.From(target, options, Latest(yesterday, OperationTerminalState.Succeeded, Now.AddHours(-26)), Now).State.Should().Be(State.Missed);
        AutomationEndpoints.From(target, options, Latest("manual", OperationTerminalState.Succeeded, Now.AddHours(-1)), Now).State.Should().Be(State.Unknown);
        AutomationEndpoints.From(target, options, null, Now).State.Should().Be(State.Unknown);

        var failed = AutomationEndpoints.From(target, options, Latest(today, OperationTerminalState.Failed, Now.AddHours(-2)), Now);
        failed.State.Should().Be(State.Failed);
        failed.LastResult.Should().Be("Failed", "a comparison that failed found no differences to count");
        failed.LastSuccessUtc.Should().BeNull();
    }

    private static ProviderLedgerReconciliationDetailDto Latest(string operationId, OperationTerminalState state, DateTimeOffset at) => new(
        new(Guid.NewGuid(), Guid.NewGuid(), at, ProviderLedgerReconciliationStatusDto.Matched, 3, 1, 2, 0, 0.01m, 30, "provider", "external", at, null),
        [], [], [], [], Outcome: new(operationId, "provider-ledger.reconciliation", state, at, at, 1, null, null, [], [], [], [], []));
}
