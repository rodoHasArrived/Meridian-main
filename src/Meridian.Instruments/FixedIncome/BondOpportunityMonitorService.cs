using System.Data.Common;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Tenancy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Repeats the criteria of monitored bond studies once per weekday, as of the last completed UTC
/// day, and records what changed. It screens and records only: it never changes a study, stages an
/// order or touches a portfolio. A cancelled pass records nothing for the study it was running.
/// </summary>
public sealed class BondOpportunityMonitorService(IBondOpportunityService screens, IBondOpportunityStudyStore studies,
    IBondOpportunityMonitorStore monitors, TimeProvider? clock = null, ILogger<BondOpportunityMonitorService>? logger = null)
{
    /// <summary>Most runs a monitor keeps; older ones drop off.</summary>
    public const int MaximumRuns = 30;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<BondOpportunityMonitorService>.Instance;

    /// <summary>
    /// The latest weekday before <paramref name="now"/>. Bonds are not normally quoted at weekends, so
    /// a weekend run would only report every quote as a day staler.
    /// </summary>
    public static DateOnly MonitorDate(DateTimeOffset now)
    {
        var date = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);
        while (IsWeekend(date))
            date = date.AddDays(-1);
        return date;
    }

    /// <summary>
    /// Keeps the study's settlement lag in weekdays, so a T+2 study is still settled two weekdays out
    /// over a weekend. Market holidays are not known here.
    /// </summary>
    public static DateOnly SettlementFor(BondOpportunityRequest request, DateOnly asOf)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lag = 0;
        for (var day = request.Terms.AsOf; day < request.SettlementDate; day = day.AddDays(1))
            if (!IsWeekend(day.AddDays(1)))
                lag++;
        var settlement = asOf;
        while (lag > 0)
        {
            settlement = settlement.AddDays(1);
            if (!IsWeekend(settlement))
                lag--;
        }
        return settlement;
    }

    /// <summary>Not yet judged as of this date, and not already tried today; a broken study is reported once a day.</summary>
    public static bool IsDue(BondOpportunityMonitorState state, BondOpportunityStudy study, DateTimeOffset now, DateOnly asOf)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(study);
        return asOf > (state.LastJudgedAsOf ?? study.Result.Request.Terms.AsOf)
            && state.LastAttemptUtc?.UtcDateTime.Date != now.UtcDateTime.Date;
    }

    /// <summary>Turns scheduled rechecks on or off. Turning them back on keeps the earlier history.</summary>
    public async Task<BondOpportunityMonitor?> SetEnabledAsync(string tenantId, string companyId, Guid studyId, bool enabled,
        string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (await studies.GetAsync(tenantId, companyId, studyId, ct).ConfigureAwait(false) is not { } study)
            return null;
        var state = await monitors.UpdateAsync(tenantId, companyId, studyId, current => current is null
            ? enabled ? new(tenantId, companyId, new(studyId, study.Name, true, actor, _clock.GetUtcNow(), []), null, null, null) : null
            : current.Monitor.Enabled == enabled ? null : current with
            {
                Monitor = enabled ? current.Monitor with { Enabled = true, EnabledBy = actor, EnabledAtUtc = _clock.GetUtcNow() }
                    : current.Monitor with { Enabled = false }
            }, ct).ConfigureAwait(false);
        return state?.Monitor ?? new(studyId, study.Name, false, actor, _clock.GetUtcNow(), []);
    }

    /// <summary>Marks runs reviewed up to the newest one the reviewer saw. Null when the study is not monitored.</summary>
    public async Task<BondOpportunityMonitor?> MarkReviewedAsync(string tenantId, string companyId, Guid studyId,
        DateTimeOffset through, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var state = await monitors.UpdateAsync(tenantId, companyId, studyId, current =>
        {
            if (current?.Monitor.Runs.FirstOrDefault()?.RanAtUtc is not { } newest)
                return null;
            var mark = through < newest ? through : newest;
            return current.Monitor.ReviewedThroughUtc >= mark ? null
                : current with { Monitor = current.Monitor with { ReviewedThroughUtc = mark, ReviewedBy = actor } };
        }, ct).ConfigureAwait(false);
        return state?.Monitor;
    }

    /// <summary>Rechecks every monitored study that is due.</summary>
    public async Task<BondOpportunityMonitorPass> RunDueAsync(CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        var asOf = MonitorDate(now);
        var enabled = await monitors.ListEnabledAsync(ct).ConfigureAwait(false);
        int ran = 0, failed = enabled.Unreadable, notDue = 0;
        if (enabled.Unreadable > 0)
            _logger.LogWarning("{Unreadable} bond study schedule(s) failed verification and were not run", enabled.Unreadable);
        foreach (var state in enabled.States)
        {
            ct.ThrowIfCancellationRequested();
            var id = state.Monitor.StudyId;
            try
            {
                // Quotes and fixings are tenant-scoped, and no request supplies the tenant here.
                using var authority = FundScopeTenantAuthority.Enter(state.TenantId, "bond-study-recheck");
                if (state.LastAttemptUtc?.UtcDateTime.Date == now.UtcDateTime.Date)
                {
                    notDue++;
                    continue;
                }
                var outcome = await AttemptAsync(state, now, asOf, ct).ConfigureAwait(false);
                if (outcome is null)
                {
                    notDue++;
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                await monitors.UpdateAsync(state.TenantId, state.CompanyId, id, current =>
                    current is null || !current.Monitor.Enabled ? null : outcome.Value.Record(current), ct).ConfigureAwait(false);
                if (outcome.Value.Failed)
                    failed++;
                else
                    ran++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or TimeoutException or DbException)
            {
                // One study that cannot be recorded must not stop the others.
                failed++;
                _logger.LogWarning(ex, "Could not record the scheduled recheck of bond study {StudyId}", id);
            }
        }
        return new(asOf, enabled.States.Count + enabled.Unreadable, ran, failed, notDue);
    }

    private async Task<(bool Failed, Func<BondOpportunityMonitorState, BondOpportunityMonitorState> Record)?> AttemptAsync(
        BondOpportunityMonitorState state, DateTimeOffset now, DateOnly asOf, CancellationToken ct)
    {
        var settlement = asOf;
        string failure;
        try
        {
            if (await studies.GetAsync(state.TenantId, state.CompanyId, state.Monitor.StudyId, ct).ConfigureAwait(false) is not { } study)
                failure = "The saved study could not be found.";
            else if (!IsDue(state, study, now, asOf))
                return null;
            else
            {
                settlement = SettlementFor(study.Result.Request, asOf);
                // Compared with each bond's last judged standing, so a change is reported once.
                var baseline = state.Baseline is { } rows ? study with { Result = study.Result with { Rows = rows } } : study;
                var recheck = await screens.RecheckAsync(state.TenantId, baseline, new(asOf, now, settlement), ct).ConfigureAwait(false);
                var known = state.Monitor.Runs.FirstOrDefault(run => run.Error is null)?.Unresolved.Select(row => row.SecurityId).ToHashSet() ?? [];
                var run = new BondOpportunityMonitorRun(now, asOf, settlement, recheck.Result.Rows.Count(row => row.Shortlisted),
                    recheck.Joined, recheck.Left, recheck.Unresolved,
                    recheck.Joined.Count + recheck.Left.Count > 0 || recheck.Unresolved.Any(row => !known.Contains(row.SecurityId)));
                var unresolved = recheck.Unresolved.Select(row => row.SecurityId).ToHashSet();
                BondOpportunityRow[] next = [.. recheck.Result.Rows.Where(row => !unresolved.Contains(row.SecurityId)),
                    .. baseline.Result.Rows.Where(row => unresolved.Contains(row.SecurityId))];
                return (false, current => Append(current, run) with { LastJudgedAsOf = asOf, LastAttemptUtc = now, Baseline = next });
            }
        }
        catch (ArgumentException ex)
        {
            failure = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or TimeoutException or DbException)
        {
            _logger.LogWarning(ex, "Scheduled recheck of bond study {StudyId} could not run as of {AsOf}", state.Monitor.StudyId, asOf);
            failure = "Retained bond evidence could not be read.";
        }
        var failedRun = new BondOpportunityMonitorRun(now, asOf, settlement, 0, [], [], [], true, failure);
        return (true, current => Append(current, failedRun) with { LastAttemptUtc = now });
    }

    private static BondOpportunityMonitorState Append(BondOpportunityMonitorState state, BondOpportunityMonitorRun run)
        => state with { Monitor = state.Monitor with { Runs = [run, .. state.Monitor.Runs.Take(MaximumRuns - 1)] } };

    private static bool IsWeekend(DateOnly date) => date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
}
