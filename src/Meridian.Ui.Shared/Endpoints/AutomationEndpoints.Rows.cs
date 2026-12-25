using System.Globalization;
using Meridian.Application.Automation;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using State = Meridian.Contracts.Workstation.AutomationStateDto;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class AutomationEndpoints
{
    private const string ProviderLedgerRule =
        "Missed when the daily time passed more than 1 hour ago and the latest comparison is older. Shown as unknown when no comparison can be read, or a person has run one since.";

    internal static AutomationScheduleDto From(ReportingScheduleRecordDto schedule, DateTimeOffset now)
    {
        var readiness = schedule.LastReadiness;
        var blocked = readiness is { Status: ReportingRunReadinessStatusDto.Blocked or ReportingRunReadinessStatusDto.Unavailable } &&
            (schedule.LastRunAtUtc is null || readiness.EvaluatedAtUtc > schedule.LastRunAtUtc);
        var (state, detail) = schedule.State != ReportingScheduleStateDto.Active
            ? (State.Paused, schedule.State == ReportingScheduleStateDto.Draft ? "This schedule is a draft and has not been switched on." : null)
            : blocked ? (State.Blocked, string.Join(" ", readiness!.BlockingReasons))
            : AutomationBoard.FromDueTime(schedule.DueAtUtc, now, AutomationScheduleRows.MinuteGrace);
        return new(schedule.ScheduleId, string.IsNullOrWhiteSpace(schedule.Description) ? schedule.TemplateId : schedule.Description,
            AutomationKindDto.Report, state, schedule.LastRunAtUtc,
            blocked ? "Blocked" : schedule.LastRunAtUtc is null ? AutomationScheduleRows.NoRun(null) : "Report produced",
            schedule.State == ReportingScheduleStateDto.Active ? AutomationBoard.Upcoming(schedule.DueAtUtc, now) : null, detail);
    }

    internal static AutomationScheduleDto From(AutomatedJournalScheduleWorkItem item, DateTimeOffset now)
    {
        var runs = item.RunHistory.Where(run => run.HistoryKind == AutomatedJournalScheduleHistoryKind.Execution).ToArray();
        var last = runs.MaxBy(run => run.StartedAtUtc);
        var (state, detail) = !item.IsEnabled ? (State.Paused, (string?)null) : item.State switch
        {
            AutomatedJournalScheduleStateDto.Running => (State.Running, null),
            AutomatedJournalScheduleStateDto.Blocked or AutomatedJournalScheduleStateDto.NeedsInvestigation =>
                (State.Blocked, item.Blockers.Count > 0 ? string.Join(" ", item.Blockers) : item.LastSummary),
            AutomatedJournalScheduleStateDto.Failed => (State.Failed, item.LastSummary),
            AutomatedJournalScheduleStateDto.Scheduled => AutomationBoard.FromDueTime(item.ScheduledForUtc, now, AutomationScheduleRows.MinuteGrace),
            // The month is done and no later one is planned.
            AutomatedJournalScheduleStateDto.DraftReady or AutomatedJournalScheduleStateDto.NoDraftRequired => (State.Ended, null),
            _ => (State.Unknown, "Its state is not recorded.")
        };
        return new(item.ScheduleId, $"{item.Kind switch
        {
            AutomatedJournalScheduleKind.FeeAccrual => "Monthly fees",
            AutomatedJournalScheduleKind.DividendCapture => "Monthly dividends",
            _ => "Period-end mark reversal"
        }}, {item.Currency}, {item.PeriodId}", AutomationKindDto.MonthlyJournal, state,
            runs.Where(run => run.State is AutomatedJournalScheduleStateDto.DraftReady or AutomatedJournalScheduleStateDto.NoDraftRequired).Max(run => run.CompletedAtUtc),
            last?.Summary ?? AutomationScheduleRows.NoRun(null), item.IsEnabled ? AutomationBoard.Upcoming(item.ScheduledForUtc, now) : null, detail);
    }

    internal static AutomationScheduleDto From(DailyValuationScheduleWorkItem item, DateTimeOffset now)
    {
        var (state, detail) = !item.IsEnabled ? (State.Paused, (string?)null)
            : item.State == DailyValuationScheduleStateDto.Running ? (State.Running, null)
            : AutomationBoard.FromDueTime(item.NextRunAtUtc, now, AutomationScheduleRows.MinuteGrace);
        if (state is State.OnSchedule or State.Due)
            (state, detail) = item.State switch
            {
                DailyValuationScheduleStateDto.Blocked => (State.Blocked, item.Blockers.Count > 0 ? string.Join(" ", item.Blockers) : item.LastSummary),
                DailyValuationScheduleStateDto.Failed => (State.Failed, item.LastSummary),
                _ => (state, detail)
            };
        // Only the latest run is kept, so an earlier success cannot be dated once a later run fails.
        var succeeded = item.State is DailyValuationScheduleStateDto.DraftReady or DailyValuationScheduleStateDto.NoAdjustment or DailyValuationScheduleStateDto.Posted;
        return new(item.ScheduleId, $"{item.PolicyName}, {item.Currency}", AutomationKindDto.DailyValuation, state,
            succeeded ? item.LastRunAtUtc : null, item.LastSummary ?? AutomationScheduleRows.NoRun(item.LastRunAtUtc),
            item.IsEnabled ? AutomationBoard.Upcoming(item.NextRunAtUtc, now) : null, detail);
    }

    internal static AutomationScheduleDto From(StrategyBuilderDiscoverySavedScreen saved, DateTimeOffset now)
    {
        var history = saved.History ?? [];
        var last = history.MaxBy(run => run.RanAt);
        var midnight = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var due = StrategyBuilderDiscoveryMonitorService.IsDue(saved, now, StrategyBuilderDiscoveryMonitorService.MonitorDate(now))
            ? Later(FirstOpenDay(history), saved.Monitor!.EnabledAt)
            : midnight.AddDays(1);
        var (state, detail) = AutomationBoard.FromDueTime(due, now, AutomationScheduleRows.HourlyGrace);
        if (state is State.OnSchedule or State.Due && last?.Error is { } error)
            (state, detail) = (State.Failed, error);
        return new(saved.ScreenId, saved.Name, AutomationKindDto.DiscoveryScreen, state,
            history.Where(run => run.Error is null).Select(run => (DateTimeOffset?)run.RanAt).Max(),
            last is null ? AutomationScheduleRows.NoRun(null) : last.Error is not null ? "Failed"
                : $"{last.Shortlisted.ToString(CultureInfo.InvariantCulture)} shortlisted{(last.Complete ? "" : ", some candidates could not be read")}",
            AutomationBoard.Upcoming(due, now), detail);
    }

    /// <summary>
    /// The day after the last one the monitor tried or a complete run covered, by the same test as
    /// <see cref="StrategyBuilderDiscoveryMonitorService.IsDue"/>. A run as of one day covers the day after it.
    /// </summary>
    private static DateTimeOffset FirstOpenDay(IReadOnlyList<StrategyBuilderDiscoveryRunHistoryEntry> history)
    {
        var settled = history.Where(run => run.Trigger == StrategyBuilderDiscoveryRunTrigger.Scheduled).Select(run => DateOnly.FromDateTime(run.RanAt.UtcDateTime))
            .Concat(history.Where(run => run.Error is null && run.Complete).Select(run => run.AsOf.AddDays(1)))
            .DefaultIfEmpty().Max();
        return new(settled.AddDays(1), TimeOnly.MinValue, TimeSpan.Zero);
    }

    internal static AutomationScheduleDto From(ProviderLedgerDailyReconciliationTarget target, ProviderLedgerDailyReconciliationOptions options,
        ProviderLedgerReconciliationDetailDto? latest, DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.UtcDateTime.Date.AddHours(options.UtcHour), TimeSpan.Zero);
        var due = today <= now ? today : today.AddDays(-1);
        var outcome = latest?.Outcome;
        var ranForDue = outcome?.OperationId == ProviderLedgerDailyReconciliationWorker.OperationId(target, DateOnly.FromDateTime(due.UtcDateTime));
        var (state, detail) = outcome is null ? (State.Unknown, "No comparison can be read for this account.")
            : ranForDue ? outcome.State switch
            {
                OperationTerminalState.Succeeded or OperationTerminalState.CompletedWithWarnings => (State.OnSchedule, null),
                OperationTerminalState.Blocked => (State.Blocked, string.Join(" ", outcome.Issues.Select(issue => issue.Message))),
                OperationTerminalState.Failed => (State.Failed, "It is tried again until the end of the UTC day."),
                _ => (State.Unknown, "The comparison did not record how it ended.")
            }
            : outcome.CompletedAtUtc >= due ? (State.Unknown, "A person has run a comparison since the daily one was due. Only the latest is kept.")
            // Nothing since the day before either: yesterday's run is the one that was missed.
            : AutomationBoard.FromDueTime(outcome.CompletedAtUtc < due.AddDays(-1) ? due.AddDays(-1) : due, now, TimeSpan.FromHours(1));
        return new(target.AccountId.ToString("D"), $"Account {target.AccountId:D}", AutomationKindDto.ProviderLedgerReconciliation, state,
            outcome?.State is OperationTerminalState.Succeeded or OperationTerminalState.CompletedWithWarnings ? outcome.CompletedAtUtc : null,
            outcome?.State switch
            {
                OperationTerminalState.Succeeded => $"Compared, {Differences(latest!.Summary.BreakCount)}",
                OperationTerminalState.CompletedWithWarnings => $"Compared with warnings, {Differences(latest!.Summary.BreakCount)}",
                OperationTerminalState.Blocked => "Blocked",
                OperationTerminalState.Failed => "Failed",
                _ => "Not known"
            },
            due.AddDays(1), detail);
    }

    private static string Differences(int count) => $"{count.ToString(CultureInfo.InvariantCulture)} difference{(count == 1 ? "" : "s")}";

    private static DateTimeOffset Later(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;
}
