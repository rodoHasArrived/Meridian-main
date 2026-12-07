using Meridian.Application.Scheduling;
using Meridian.Contracts.Backfill;
using Meridian.Core.Config;

namespace Meridian.Application.Backfill;

/// <summary>
/// Counts the provider allowance already promised to outstanding workstation jobs, so a new
/// plan is measured against what is left rather than against the whole daily allowance.
/// </summary>
/// <remarks>
/// A commitment is the request estimate retained when an outstanding job was submitted. Only
/// jobs for the same provider, workspace and quota unit that run in the same UTC day are counted.
/// Running jobs count at their full estimate because their progress is not metered here, so the
/// remaining allowance can be understated, never overstated, by host-observed usage. Planning
/// sends no provider requests.
/// </remarks>
internal static class BackfillQuotaCommitments
{
    public static BackfillQuotaEstimate Apply(
        BackfillQuotaEstimate estimate,
        string provider,
        string? tenantId,
        IEnumerable<BackfillExecutionLog> outstanding,
        DateTimeOffset? runAt,
        DateTimeOffset now,
        BackfillOperationalBudgetConfig policy)
    {
        if (estimate.RequestsPerWindow is null)
            return estimate;

        var period = PeriodOf(runAt, now);
        var jobs = 0;
        var running = 0;
        var unestimated = 0;
        long committed = 0;
        foreach (var execution in outstanding)
        {
            var submission = execution.WorkstationSubmission;
            if (submission is null || execution.Status is not (ExecutionStatus.Pending or ExecutionStatus.Running) ||
                !string.Equals(submission.TenantId, tenantId, StringComparison.Ordinal) ||
                !submission.Request.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase))
                continue;

            var jobPeriod = execution.Status == ExecutionStatus.Running
                ? PeriodOf(null, now)
                : PeriodOf(execution.ScheduledAt, now);
            if (jobPeriod != period)
                continue;

            jobs++;
            if (execution.Status == ExecutionStatus.Running)
                running++;
            if (submission.Estimate.ExpectedRequests is not { } expected ||
                !string.Equals(submission.Estimate.QuotaUnit, estimate.QuotaUnit, StringComparison.OrdinalIgnoreCase))
                unestimated++;
            else
                committed += expected;
        }

        int? remainingAfter = null;
        string? enforcementGap = null;
        if (estimate.DailyBackfillAllowance is { } allowance)
        {
            // Today's host-observed usage applies only when the job runs today.
            var baseline = (long)allowance;
            if (period == PeriodOf(null, now) && estimate is { DailyLimit: { } limit, ObservedDailyRemaining: { } observedRemaining })
                baseline = Math.Max(0, allowance - Math.Max(0, (long)limit - observedRemaining));
            remainingAfter = (int)Math.Max(0, baseline - committed);
        }
        else if (policy.EnforceDailyAllowance)
        {
            enforcementGap = "The provider publishes no daily limit, so the daily allowance cannot be enforced.";
        }

        if (policy.EnforceDailyAllowance && enforcementGap is null && unestimated > 0)
            enforcementGap = $"{unestimated} outstanding job(s) for this provider have no comparable request estimate.";

        var exceeds = remainingAfter is { } left && estimate.ExpectedRequests is { } calls && calls > left;
        var commitment = new BackfillQuotaCommitment(
            period, jobs, running, committed, unestimated, remainingAfter,
            Enforced: policy.EnforceDailyAllowance && remainingAfter.HasValue,
            WouldBeRefused: policy.EnforceDailyAllowance && remainingAfter.HasValue && (exceeds || unestimated > 0),
            Basis: Describe(jobs, running, unestimated, remainingAfter, policy.EnforceDailyAllowance, enforcementGap));

        return estimate with
        {
            ExceedsBudget = estimate.ExceedsBudget || exceeds,
            QueuedCommitment = commitment
        };
    }

    /// <summary>Throws when an enforced daily allowance would be exceeded by this submission.</summary>
    public static void EnsureAdmissible(BackfillQuotaEstimate estimate, string provider)
    {
        if (estimate.QueuedCommitment is not { WouldBeRefused: true } commitment)
            return;

        var unit = estimate.QuotaUnit == "credits" ? "credits" : "requests";
        throw new BackfillSubmissionConflictException(commitment.UnestimatedJobCount > 0
            ? $"The daily allowance for '{provider}' is enforced, and {commitment.UnestimatedJobCount} outstanding job(s) have no comparable estimate. Wait for them to finish before submitting."
            : $"The daily allowance for '{provider}' is enforced. This job needs {estimate.ExpectedRequests:N0} {unit}; " +
              $"{commitment.DailyRemainingAfterCommitments:N0} remain for {commitment.Period:yyyy-MM-dd} UTC after " +
              $"{commitment.OutstandingJobCount} outstanding job(s) committing {commitment.CommittedUnits:N0}. " +
              "Reduce the scope, schedule it for another day, or wait for a queued job to finish.");
    }

    private static DateOnly PeriodOf(DateTimeOffset? at, DateTimeOffset now) =>
        DateOnly.FromDateTime((at is { } value && value > now ? value : now).UtcDateTime);

    private static string Describe(int jobs, int running, int unestimated, int? remainingAfter, bool enforce, string? gap)
    {
        var parts = new List<string>
        {
            jobs == 0
                ? "No other outstanding workstation jobs use this provider in the same UTC day."
                : $"{jobs} outstanding workstation job(s) use this provider in the same UTC day; their submitted estimates are committed."
        };
        if (running > 0)
            parts.Add("Running jobs count at their full estimate, so the remaining allowance may be understated by what they have already used.");
        if (unestimated > 0)
            parts.Add($"{unestimated} job(s) have no comparable estimate, so the commitment is a lower bound.");
        if (remainingAfter is null)
            parts.Add("The provider publishes no daily limit; queued jobs share the per-window pacing instead.");
        parts.Add(enforce
            ? gap ?? "The provider administrator enforces this daily allowance at submission."
            : "Advisory only: submissions over the allowance are paced, not refused.");
        parts.Add("Jobs from other workspaces, scheduled runs and other clients of the same provider account are not counted.");
        return string.Join(" ", parts);
    }
}
