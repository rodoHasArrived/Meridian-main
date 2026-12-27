using Meridian.Core.Config;
using Meridian.Core.Resilience;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Failover;

/// <summary>
/// When a provider that failed earlier may be tried again. Nothing observes an inactive provider, so
/// without this one refused hand-off would rule it out until the process restarts.
/// </summary>
public sealed partial class StreamingFailoverService
{
    /// <summary>
    /// Wait before a provider that failed as a candidate is tried again. It doubles with each further
    /// refusal, up to <see cref="MaxCandidateRetryDelay"/>.
    /// </summary>
    internal TimeSpan CandidateRetryDelay { get; set; } = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan MaxCandidateRetryDelay = TimeSpan.FromMinutes(5);

    private bool IsUsableCandidate(ProviderHealthState health, FailoverRuleConfig rule)
    {
        var failures = health.ConsecutiveFailures;
        return failures < rule.FailoverThreshold ||
            health.LastFailureTime is not { } failedAt ||
            DateTimeOffset.UtcNow - failedAt >= Backoff.ExponentialDelay(
                failures - rule.FailoverThreshold + 1, CandidateRetryDelay, MaxCandidateRetryDelay);
    }

    /// <summary>
    /// The active provider's transport is down and no candidate took over. Marks the provider so that
    /// every health evaluation looks for one again, until its transport is restored.
    /// </summary>
    private void RequestFailoverWhenCandidateReturns(FailoverRuleConfig rule, string failedProviderId)
    {
        if (_providerHealth.TryGetValue(failedProviderId, out var health))
            health.RaiseFailuresTo(rule.FailoverThreshold);
    }

    /// <summary>
    /// The active provider's lost transport is up again. Failures that called for a failover which did
    /// not happen are now out of date and would move the rule off a healthy feed; the refusals of the
    /// other providers may come from the same outage, so those providers count as usable again.
    /// </summary>
    internal void RecordTransportRestored(string ruleId, string providerId)
    {
        lock (_failoverGate)
        {
            if (!_ruleStates.TryGetValue(ruleId, out var ruleState) ||
                !ProviderIdentity.EqualsId(ruleState.CurrentActiveProviderId, providerId))
            {
                return;
            }

            var rule = ruleState.Rule;
            ruleState.ClearExhausted();
            foreach (var id in rule.BackupProviderIds.Prepend(rule.PrimaryProviderId))
            {
                if (_providerHealth.TryGetValue(ProviderIdentity.NormalizeId(id), out var health) &&
                    health.ConsecutiveFailures >= rule.FailoverThreshold)
                {
                    health.ClearFailures();
                }
            }
        }
    }
}
