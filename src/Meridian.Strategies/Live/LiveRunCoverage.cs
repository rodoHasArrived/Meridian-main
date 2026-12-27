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
}
