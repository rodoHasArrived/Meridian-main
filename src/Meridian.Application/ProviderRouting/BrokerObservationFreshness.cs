using Meridian.Contracts.Workstation;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// The one rule for how recent a retained broker account report is, given its time. Reads that show
/// such a report classify it here, so the same time is not current on one screen and stale on
/// another. A read of amounts may still withhold a report that has a time and no currency.
/// </summary>
public static class BrokerObservationFreshness
{
    /// <summary>
    /// How far ahead of the reader's clock a report may be dated before its age is unknown. Small
    /// clock differences are accepted; anything beyond is not placed in time.
    /// </summary>
    public static readonly TimeSpan MaximumFutureSkew = TimeSpan.FromMinutes(5);

    public static bool IsFutureDated(DateTimeOffset reportedAt, DateTimeOffset now)
        => reportedAt - now > MaximumFutureSkew;

    /// <summary>
    /// <see cref="BrokerObservationFreshnessDto.NotReported"/> without a report time; stale when the
    /// report is older than <paramref name="staleAfter"/> or dated in the future; otherwise current.
    /// </summary>
    public static BrokerObservationFreshnessDto Classify(DateTimeOffset? reportedAt, DateTimeOffset now, TimeSpan staleAfter)
    {
        if (staleAfter <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(staleAfter), "The staleness limit must be positive.");
        if (reportedAt is not { } reported)
            return BrokerObservationFreshnessDto.NotReported;
        return IsFutureDated(reported, now) || now - reported > staleAfter
            ? BrokerObservationFreshnessDto.Stale
            : BrokerObservationFreshnessDto.Current;
    }
}
