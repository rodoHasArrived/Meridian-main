namespace Meridian.Execution.Services;

/// <summary>Single initial state with competing absorbing outcomes. One endpoint per attempt.</summary>
internal static class ExecutionIncidenceEstimator
{
    internal static ExecutionIncidence[] Estimate(IEnumerable<ExecutionEndpoint> endpoints)
    {
        var observations = endpoints.ToArray();
        var atRisk = observations.Length;
        decimal survival = 1, fill = 0, cancel = 0, reject = 0, expire = 0;
        var curve = new List<ExecutionIncidence>();
        foreach (var group in observations.GroupBy(e => e.Elapsed).OrderBy(g => g.Key))
        {
            // Aalen–Johansen increments all use the same pre-event survival and risk set.
            // Censoring tied with an event removes a subject only after the event update.
            var filled = group.Count(e => e.Cause == ExecutionExit.Filled);
            var cancelled = group.Count(e => e.Cause == ExecutionExit.Cancelled);
            var rejected = group.Count(e => e.Cause == ExecutionExit.Rejected);
            var expired = group.Count(e => e.Cause == ExecutionExit.Expired);
            var censored = group.Count(e => e.Cause == ExecutionExit.Censored);
            var events = filled + cancelled + rejected + expired;
            fill += survival * filled / atRisk;
            cancel += survival * cancelled / atRisk;
            reject += survival * rejected / atRisk;
            expire += survival * expired / atRisk;
            survival = survival * (atRisk - events) / atRisk;
            curve.Add(new(group.Key, atRisk, filled, cancelled, rejected, expired, censored,
                fill, cancel, reject, expire, survival));
            atRisk -= events + censored;
        }
        return [.. curve];
    }
}
