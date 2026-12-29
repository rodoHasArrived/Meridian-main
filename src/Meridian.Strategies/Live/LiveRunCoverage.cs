namespace Meridian.Strategies.Live;

/// <summary>Coverage statements a paper or live result retains, shared with the readers that act on them.</summary>
public static class LiveRunCoverage
{
    /// <summary>
    /// Retained when the run's cash and equity were captured from its financial account. The
    /// figures then describe the whole account, including anything else trading in it, and not
    /// an amount attributable to the run.
    /// </summary>
    public const string AccountObservationWarning =
        "Cash and equity describe the captured financial account; allocation to this strategy run is unavailable.";

    /// <summary>
    /// Retained when a restarted run's own book was continued. The capital, fills and totals are the
    /// whole run's, and the daily snapshots begin at the latest activation, so a reader must not take
    /// the opening capital for the equity just before the first snapshot.
    /// </summary>
    public const string ContinuedBookWarning =
        "The result covers the run from its first activation, continued from its journal. The day closes before the "
        + "latest activation keep their equity only, so the snapshots start at the latest activation.";
}
