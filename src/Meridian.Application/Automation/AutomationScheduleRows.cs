using Meridian.Application.Scheduling;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Instruments.FixedIncome;
using Meridian.Storage.Maintenance;
using State = Meridian.Contracts.Workstation.AutomationStateDto;

namespace Meridian.Application.Automation;

/// <summary>Turns each owner's own schedule records into board rows. Every date comes from those records.</summary>
public static class AutomationScheduleRows
{
    /// <summary>For owners that look for due work every minute.</summary>
    public static readonly TimeSpan MinuteGrace = TimeSpan.FromMinutes(15);

    /// <summary>For owners that look for due work every hour.</summary>
    public static readonly TimeSpan HourlyGrace = TimeSpan.FromHours(3);

    /// <summary>A backfill records its run only when it finishes, so a long one is not called missed early.</summary>
    public static readonly TimeSpan BackfillGrace = TimeSpan.FromHours(6);

    public static AutomationScheduleDto From(BackfillSchedule schedule, IReadOnlyList<BackfillExecutionLog> executions, DateTimeOffset now)
    {
        var last = executions.MaxBy(execution => execution.CompletedAt ?? execution.ScheduledAt);
        var success = executions.Where(execution => execution.Status == ExecutionStatus.Completed).Max(execution => execution.CompletedAt);
        // The scheduler moves the next time on before the run finishes, so a run lost to a restart shows only
        // as an occurrence after the last finished run that has none of its own.
        DateTimeOffset[] marks = [schedule.LastExecutedAt ?? default, schedule.ModifiedAt, schedule.CreatedAt];
        var (state, detail) = !schedule.Enabled
            ? (State.Paused, schedule.LastRepairReason)
            : AutomationBoard.FromDueTime(schedule.CalculateNextExecution(marks.Max()), now, BackfillGrace);
        if (state is State.OnSchedule or State.Due && last?.Status is ExecutionStatus.Failed or ExecutionStatus.PartialSuccess)
            (state, detail) = (State.Failed, last.ErrorMessage ?? "The last run did not finish for every symbol.");
        return new(schedule.ScheduleId, schedule.Name, AutomationKindDto.Backfill, state, success,
            last is null ? NoRun(schedule.LastExecutedAt) : last.Status switch
            {
                ExecutionStatus.Completed => "Completed",
                ExecutionStatus.PartialSuccess => "Completed for some symbols",
                ExecutionStatus.Skipped => "Skipped",
                ExecutionStatus.Cancelled => "Cancelled",
                ExecutionStatus.Failed => "Failed",
                _ => "In progress"
            }, schedule.Enabled ? AutomationBoard.Upcoming(schedule.NextExecutionAt, now) : null, detail);
    }

    public static AutomationScheduleDto From(ArchiveMaintenanceSchedule schedule, IReadOnlyList<MaintenanceExecution> executions, DateTimeOffset now)
    {
        static bool Succeeded(MaintenanceExecutionStatus? status) =>
            status is MaintenanceExecutionStatus.Completed or MaintenanceExecutionStatus.CompletedWithWarnings;

        var success = Succeeded(schedule.LastExecutionStatus)
            ? schedule.LastExecutedAt
            : executions.Where(execution => Succeeded(execution.Status)).Max(execution => execution.CompletedAt);
        var (state, detail) = !schedule.Enabled ? (State.Paused, schedule.LastRepairReason)
            : schedule.PendingExecution is { State: ArchiveMaintenanceClaimState.Running } ? (State.Running, null)
            : AutomationBoard.FromDueTime(schedule.PendingExecution?.OccurrenceAt ?? schedule.NextExecutionAt, now, MinuteGrace);
        if (state is State.OnSchedule or State.Due &&
            schedule.LastExecutionStatus is MaintenanceExecutionStatus.Failed or MaintenanceExecutionStatus.TimedOut)
            (state, detail) = (State.Failed, "The last run did not finish.");
        return new(schedule.ScheduleId, schedule.Name, AutomationKindDto.ArchiveMaintenance, state, success,
            schedule.LastExecutionStatus switch
            {
                null => NoRun(schedule.LastExecutedAt),
                MaintenanceExecutionStatus.Completed => "Completed",
                MaintenanceExecutionStatus.CompletedWithWarnings => "Completed with warnings",
                MaintenanceExecutionStatus.Failed => "Failed",
                MaintenanceExecutionStatus.TimedOut => "Stopped at its time limit",
                MaintenanceExecutionStatus.Cancelled => "Cancelled",
                _ => "In progress"
            }, schedule.Enabled ? AutomationBoard.Upcoming(schedule.NextExecutionAt, now) : null, detail);
    }

    /// <summary>The account number is left out of the name: it can be a bank account.</summary>
    public static AutomationScheduleDto From(StatementFetchSchedule schedule, DateTimeOffset now)
    {
        var failed = schedule.LastAttemptAtUtc is { } attempt && (schedule.LastRunAtUtc is null || attempt > schedule.LastRunAtUtc);
        var (state, detail) = !schedule.Enabled ? (State.Paused, (string?)null)
            : schedule.NextDueAtUtc is null ? (State.Due, "It has not run yet and is due now.")
            : AutomationBoard.FromDueTime(schedule.NextDueAtUtc, now, MinuteGrace);
        if (failed && state is State.OnSchedule or State.Due)
            (state, detail) = (State.Failed, $"The last attempt, at {AutomationBoard.Text(schedule.LastAttemptAtUtc!.Value)}, failed.");
        return new(schedule.ScheduleId, $"{schedule.SourceInstitution} statements ({schedule.ConnectorId})", AutomationKindDto.StatementFetch,
            state, schedule.LastRunAtUtc, schedule.LastRunStatus ?? NoRun(schedule.LastRunAtUtc),
            AutomationBoard.Upcoming(schedule.NextDueAtUtc, now), detail);
    }

    /// <summary>Accruals, fund fees, depreciation and other recurring journals of one tenant and company.</summary>
    public static IReadOnlyList<AutomationScheduleDto> From(IRecurringJournalSession session, string tenantId, string companyId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(session);
        return [.. session.CurrentSchedules
            .Where(definition => Same(definition.Scope.TenantId, tenantId) && Same(definition.Scope.CompanyId, companyId))
            .Select(definition => From(session, definition, now))];
    }

    private static AutomationScheduleDto From(IRecurringJournalSession session, RecurringScheduleDefinition definition, DateTimeOffset now)
    {
        var template = session.GetCurrentTemplate(definition.Schedule.TemplateId).Template;
        var occurrences = session.Occurrences.Where(item => Same(item.ScheduleDefinition.ScheduleId, definition.ScheduleId)).ToArray();
        var recorded = occurrences.Where(item => item.State != RecurringOccurrenceState.Claimed).Select(item => item.EffectiveDate).ToHashSet();
        var last = occurrences.MaxBy(item => item.EffectiveDate);
        var schedule = definition.Schedule.ToSchedule();
        var end = session.LastRunLimit(definition);
        DateTimeOffset? waiting = null, next = null;
        for (var index = 0; next is null; index++)
        {
            var date = schedule.EffectiveDateFor(index);
            if (date > end)
                break;
            var at = schedule.EffectiveAtUtcFor(index);
            if (at > now)
                next = at;
            else if (!recorded.Contains(date))
                waiting ??= at;
        }

        // A changed definition stays an open problem even after a draft: the runner refuses the run until it is corrected.
        var blocked = occurrences.Where(item => item.State == RecurringOccurrenceState.DefinitionChanged ||
                item.State == RecurringOccurrenceState.Blocked && !ClosedAfterDraft(item))
            .OrderByDescending(item => item.EffectiveDate).ToArray();
        var (state, detail) = blocked is [var newest, ..] ? (State.Blocked, newest.Reason ?? $"The run for {newest.EffectiveDate:yyyy-MM-dd} is blocked.")
            : waiting is null && next is null ? (State.Ended, null)
            // The schedule may have been set up with its first dates already past; it could not have run before then.
            : AutomationBoard.FromDueTime(waiting is { } due && due < definition.RegisteredAtUtc ? definition.RegisteredAtUtc : waiting ?? next, now, MinuteGrace);
        return new(definition.ScheduleId, string.IsNullOrWhiteSpace(definition.Schedule.Description) ? definition.ScheduleId : definition.Schedule.Description,
            KindOf(definition.ScheduleId, template.Calculation?.Kind), state,
            occurrences.Max(SucceededAt),
            last?.State switch
            {
                null => NoRun(null),
                RecurringOccurrenceState.Drafted => $"Draft ready for review, {last.EffectiveDate:yyyy-MM-dd}",
                RecurringOccurrenceState.NoDraftRequired => $"Nothing to post, {last.EffectiveDate:yyyy-MM-dd}",
                RecurringOccurrenceState.Blocked when ClosedAfterDraft(last) => $"Draft made, {last.EffectiveDate:yyyy-MM-dd}; that period is now closed",
                RecurringOccurrenceState.Blocked => $"Blocked, {last.EffectiveDate:yyyy-MM-dd}",
                RecurringOccurrenceState.DefinitionChanged => $"Stopped because the schedule changed, {last.EffectiveDate:yyyy-MM-dd}",
                _ => $"Started, {last.EffectiveDate:yyyy-MM-dd}"
            }, next, detail);
    }

    /// <summary>
    /// The runner marks every drafted run Blocked, with a lock owner, once its period closes. That is the normal end
    /// of a month. A drafted run blocked without a lock owner has a real fault, such as a draft that went missing.
    /// </summary>
    private static bool ClosedAfterDraft(RecurringOccurrenceRecord item) =>
        item.State == RecurringOccurrenceState.Blocked && item.LockOwner is not null && RecurringJournalSettlement.WasDrafted(item);

    /// <summary>When the run made its draft or found nothing to post; a later block does not undo that.</summary>
    private static DateTimeOffset? SucceededAt(RecurringOccurrenceRecord item) => item.State == RecurringOccurrenceState.NoDraftRequired
        ? item.UpdatedAtUtc
        : item.History.Where(step => step.State == RecurringOccurrenceState.Drafted).Min(step => (DateTimeOffset?)step.RecordedAtUtc);

    private static AutomationKindDto KindOf(string scheduleId, string? calculation) => calculation?.ToLowerInvariant() switch
    {
        FixedAssetDepreciationPlanner.CalculationKind => AutomationKindDto.DepreciationJournal,
        "management-fee-accrual" or "performance-fee-accrual" or "fund-expense-accrual" => AutomationKindDto.FundFeeJournal,
        "fixed-income-accrual" => AutomationKindDto.AccrualJournal,
        _ => scheduleId.StartsWith("accrual:", StringComparison.Ordinal) ? AutomationKindDto.AccrualJournal : AutomationKindDto.RecurringJournal
    };

    /// <summary>Bond studies are due once per weekday close, from midnight UTC.</summary>
    public static AutomationScheduleDto From(BondOpportunityMonitorState monitor, BondOpportunityStudy? study, DateTimeOffset now)
    {
        var runs = monitor.Monitor.Runs;
        var last = runs.MaxBy(run => run.RanAtUtc);
        var success = runs.Where(run => run.Error is null).Select(run => (DateTimeOffset?)run.RanAtUtc).Max();
        var midnight = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        State state;
        string? detail = null;
        DateTimeOffset? next = null;
        if (!monitor.Monitor.Enabled)
            state = State.Paused;
        else if (study is null)
            (state, detail) = (State.Blocked, "The saved study could not be found.");
        else
        {
            var day = midnight;
            while (!BondOpportunityMonitorService.IsDue(monitor, study, day, BondOpportunityMonitorService.MonitorDate(day)) && day < midnight.AddDays(400))
                day = day.AddDays(1);
            next = AutomationBoard.Upcoming(day, now);
            // Walk back to the first day this study was due but not tried, never before it was switched on.
            var due = day;
            while (due <= now && due.AddDays(-1) >= monitor.Monitor.EnabledAtUtc && due.AddDays(-1) > (monitor.LastAttemptUtc ?? default) &&
                BondOpportunityMonitorService.IsDue(monitor, study, due.AddDays(-1), BondOpportunityMonitorService.MonitorDate(due.AddDays(-1))))
                due = due.AddDays(-1);
            if (due <= now && due < monitor.Monitor.EnabledAtUtc)
                due = monitor.Monitor.EnabledAtUtc;
            (state, detail) = AutomationBoard.FromDueTime(due, now, HourlyGrace);
        }
        if (state is State.OnSchedule or State.Due && last?.Error is { } error)
            (state, detail) = (State.Failed, error);
        return new(monitor.Monitor.StudyId.ToString("D"), monitor.Monitor.StudyName, AutomationKindDto.BondRecheck, state, success,
            last is null ? NoRun(null) : last.Error is not null ? "Failed" : last.NeedsReview ? "Completed, changes to review" : "Completed, no changes",
            next, detail);
    }

    public static string NoRun(DateTimeOffset? lastRun) => lastRun is null ? "No run recorded" : "Its result is no longer kept";

    private static bool Same(string? left, string? right) => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
