using System.Security.Cryptography;
using Meridian.Contracts.Workstation;
using Meridian.Core.Scheduling;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>Where a period-close schedule goes next: the report date and when it is due.</summary>
internal readonly record struct PeriodCloseAdvance(
        DateOnly AsOfDate,
        DateTimeOffset DueAtUtc,
        DateOnly? UnresolvedAfter = null);

/// <summary>Calendar and ordering rules for an already authorized set of schedules. No leases or persistence.</summary>
internal static class ReportingScheduleEvaluation
{
    internal static KeyValuePair<ReportingScheduleIdentity, ReportingScheduleRecordDto>[] Due(
        IEnumerable<KeyValuePair<ReportingScheduleIdentity, ReportingScheduleRecordDto>> visible,
        DateTimeOffset nowUtc) =>
        visible.Where(pair => pair.Value.State == ReportingScheduleStateDto.Active && pair.Value.DueAtUtc <= nowUtc)
            .OrderBy(static pair => pair.Value.DueAtUtc)
            .ThenBy(static pair => pair.Value.ScheduleId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static pair => pair.Key.TenantId, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Key.CompanyId, StringComparer.Ordinal)
            .ToArray();

    internal static TimeOnly? ResolveConfiguredLocalTime(string cronExpression) =>
        CronExpressionParser.TryParse(cronExpression, out var cron)
        && cron.Hours.Count == 1
        && cron.Minutes.Count == 1
            ? new TimeOnly(cron.Hours.Single(), cron.Minutes.Single())
            : null;

    internal static ReportingScheduleRecordDto Advance(
        ReportingScheduleRecordDto schedule,
        ReportingOutputManifest manifest,
        ReportingRunParametersDto resolvedParameters,
        PeriodCloseAdvance? periodClose,
        DateTimeOffset runAtUtc)
    {
        if (!ReportingScheduleTimeZones.TryResolve(schedule.TimeZoneId, out var timeZone))
        {
            throw new InvalidDataException(
                $"Reporting schedule time zone '{schedule.TimeZoneId}' is not recognized.");
        }

        DateTimeOffset nextDue;
        DateOnly nextAsOfDate;
        if (periodClose is { } resolved)
        {
            // Period-close schedules advance by accounting period rather than by cron; the caller
            // resolved the period (ResolvePeriodCloseAdvanceAsync). The cron expression is
            // retained for its time of day and for display.
            nextDue = resolved.DueAtUtc;
            nextAsOfDate = resolved.AsOfDate;
        }
        else if (schedule.PeriodCadence is { } periodCadence)
        {
            var occurrence = ReportingSchedulePeriodPlanner.Next(
                periodCadence,
                schedule.NextAsOfDate,
                schedule.DueAtUtc,
                timeZone,
                ResolveConfiguredLocalTime(schedule.CronExpression));
            nextDue = occurrence.DueAtUtc;
            nextAsOfDate = occurrence.PeriodEnd;
        }
        else
        {
            nextDue = ResolveNextDue(schedule.CronExpression, schedule.DueAtUtc, schedule.TimeZoneId);
            // Count days on the schedule's local calendar. Two consecutive local days can share
            // one UTC date (or sit two apart) across a daylight-saving change, so UTC dates
            // would repeat or skip a report date.
            var localDue = TimeZoneInfo.ConvertTime(schedule.DueAtUtc, timeZone).Date;
            var localNextDue = TimeZoneInfo.ConvertTime(nextDue, timeZone).Date;
            nextAsOfDate = schedule.NextAsOfDate.AddDays((localNextDue - localDue).Days);
        }

        return schedule with
        {
            DueAtUtc = nextDue,
            NextAsOfDate = nextAsOfDate,
            // The caller has already pointed a period-close schedule's parameters at the ledger
            // period for the next as-of date; only the date moves here.
            RunParameters = resolvedParameters with { AsOfDate = nextAsOfDate },
            UnresolvedPeriodCloseAfter = periodClose?.UnresolvedAfter,
            UpdatedAtUtc = NextRevisionTimestamp(schedule.UpdatedAtUtc, runAtUtc),
            LastRunAtUtc = runAtUtc,
            LastRunId = manifest.RunId,
            RunCount = schedule.RunCount + 1
        };
    }

    private static DateTimeOffset ResolveNextDue(
        string cronExpression,
        DateTimeOffset dueAtUtc,
        string? timeZoneId)
    {
        if (!CronExpressionParser.TryParse(cronExpression, out var schedule))
        {
            throw new InvalidDataException(
                $"Reporting schedule cron expression '{cronExpression}' is invalid.");
        }

        if (!ReportingScheduleTimeZones.TryResolve(timeZoneId, out var timeZone))
        {
            throw new InvalidDataException(
                $"Reporting schedule time zone '{timeZoneId}' is not recognized.");
        }

        // The cron expression is evaluated in the schedule's time zone; the due instant is
        // always retained in UTC.
        return (schedule.GetNextOccurrenceOrNull(dueAtUtc.ToUniversalTime(), timeZone)
            ?? throw new InvalidDataException(
                $"Reporting schedule cron expression '{cronExpression}' has no future occurrence."))
            .ToUniversalTime();
    }

    internal static DateTimeOffset NextRevisionTimestamp(
        DateTimeOffset retainedRevision,
        DateTimeOffset candidateRevision)
    {
        var retainedUtc = retainedRevision.ToUniversalTime();
        var candidateUtc = candidateRevision.ToUniversalTime();
        if (candidateUtc > retainedUtc)
        {
            if (candidateUtc == DateTimeOffset.MaxValue)
            {
                throw new InvalidDataException(
                    "The reporting schedule revision timestamp cannot advance to DateTimeOffset.MaxValue.");
            }

            return candidateUtc;
        }
        if (retainedUtc == DateTimeOffset.MaxValue)
        {
            throw new InvalidDataException(
                "The reporting schedule revision timestamp cannot advance beyond DateTimeOffset.MaxValue.");
        }

        var nextRevision = retainedUtc.AddTicks(1);
        if (nextRevision == DateTimeOffset.MaxValue)
        {
            throw new InvalidDataException(
                "The reporting schedule revision timestamp cannot advance to DateTimeOffset.MaxValue.");
        }

        return nextRevision;
    }
}
