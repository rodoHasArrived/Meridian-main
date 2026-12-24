using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Models;

/// <summary>Where a paper run's fills were priced.</summary>
public static class PaperFillPricingSources
{
    /// <summary>Meridian's in-process paper gateway matched the orders against observed quotes and trades.</summary>
    public const string InProcess = "in-process";

    /// <summary>An external broker's paper venue filled the orders.</summary>
    public const string BrokerPaper = "broker-paper";

    /// <summary>
    /// Retained on a run that was, or may have been, active without a readable pricing record. Its
    /// earlier fills stay unexplained, so no later activation can replace it.
    /// </summary>
    internal const string NotRecorded = "not-recorded";

    /// <summary>
    /// Retained when a run is deferred before it ever activates, so its first activation can still
    /// record its pricing although the deferral replaced the run's lifecycle state.
    /// </summary>
    internal const string NotActivated = "not-activated";
}

/// <summary>
/// How a paper run's fills were priced: by Meridian's in-process matcher, and if so within what
/// observation age, or by a broker's paper venue. Promotion reviews read it, because an in-process
/// match with no age limit can fill against a quote the market left long ago.
/// </summary>
/// <param name="Source">One of <see cref="PaperFillPricingSources"/>.</param>
/// <param name="MaxObservationAgeSeconds">
/// For <see cref="PaperFillPricingSources.InProcess"/>, the oldest quote or trade print that could
/// still price a fill, in whole seconds rounded up; null when no limit applied.
/// </param>
/// <param name="AllowedScaffoldFills">
/// For <see cref="PaperFillPricingSources.InProcess"/>, true when a market order with no market price
/// could fill at the configured placeholder price instead of being rejected.
/// </param>
public sealed record PaperFillPricing(string Source, int? MaxObservationAgeSeconds, bool AllowedScaffoldFills = false)
{
    /// <summary>A broker's paper venue filled the orders.</summary>
    public static PaperFillPricing BrokerPaper { get; } = new(PaperFillPricingSources.BrokerPaper, null);

    /// <summary>
    /// The in-process matcher priced fills, with the given observation age limit or none, and with
    /// or without placeholder fills for market orders that had no market price.
    /// </summary>
    public static PaperFillPricing InProcess(TimeSpan? maxObservationAge, bool allowedScaffoldFills = false) =>
        new(PaperFillPricingSources.InProcess,
            maxObservationAge is { } window ? (int)Math.Ceiling(window.TotalSeconds) : null,
            allowedScaffoldFills);

    /// <summary>True when the in-process matcher could fill against an observation of any age.</summary>
    public bool IsUnbounded => Source == PaperFillPricingSources.InProcess && MaxObservationAgeSeconds is null;

    /// <summary>
    /// The weaker of two activations' pricing, so a run that ran under any unbounded activation
    /// reads as unbounded, one that ran under several windows reads as the widest, and one that could
    /// ever fill at the placeholder price keeps saying so.
    /// </summary>
    public PaperFillPricing Combine(PaperFillPricing other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Source == PaperFillPricingSources.BrokerPaper)
            return other;
        if (other.Source == PaperFillPricingSources.BrokerPaper)
            return this;
        return new(PaperFillPricingSources.InProcess,
            IsUnbounded || other.IsUnbounded
                ? null
                : Math.Max(MaxObservationAgeSeconds!.Value, other.MaxObservationAgeSeconds!.Value),
            AllowedScaffoldFills || other.AllowedScaffoldFills);
    }
}

public sealed partial record StrategyRunEntry
{
    /// <summary>
    /// How this paper run's fills were priced, recorded when the run activates and combined across
    /// later activations. Null for runs that are not paper runs and for paper runs that never
    /// recorded it, including every run retained before it was recorded.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PaperFillPricing? PaperFillPricing { get; init; }

    /// <summary>How this paper run's fills were priced, or null when it was not recorded or cannot be read.</summary>
    public PaperFillPricing? ReadPaperFillPricing() => PaperFillPricing switch
    {
        { Source: PaperFillPricingSources.BrokerPaper } => Models.PaperFillPricing.BrokerPaper,
        { Source: PaperFillPricingSources.InProcess, MaxObservationAgeSeconds: null or > 0 } pricing => pricing,
        _ => null
    };

    /// <summary>
    /// Records how this activation prices paper fills, combined with what earlier activations of
    /// the same run recorded. A run that was active before without a readable record stays
    /// unrecorded, because this activation says nothing about its earlier fills, and so does one
    /// whose host cannot say (<paramref name="pricing"/> is null). Runs other than paper runs are
    /// returned unchanged. Call it before changing the run's lifecycle state.
    /// </summary>
    public StrategyRunEntry WithPaperFillPricing(PaperFillPricing? pricing)
    {
        if (RunType != RunType.Paper)
            return this;

        var recorded = ReadPaperFillPricing();
        if (pricing is null || (recorded is null && !IsKnownNeverActivated))
            return this with { PaperFillPricing = new(PaperFillPricingSources.NotRecorded, null) };

        return this with { PaperFillPricing = recorded?.Combine(pricing) ?? pricing };
    }

    /// <summary>
    /// Keeps, across a deferral, whether this paper run was ever active. The deferral replaces the
    /// lifecycle state that says so, and the next activation needs it. Recorded pricing is kept.
    /// </summary>
    internal StrategyRunEntry WithPaperFillPricingDeferred()
    {
        if (RunType != RunType.Paper || ReadPaperFillPricing() is not null)
            return this;

        return this with
        {
            PaperFillPricing = new(IsKnownNeverActivated
                ? PaperFillPricingSources.NotActivated
                : PaperFillPricingSources.NotRecorded, null)
        };
    }

    // Only a run still in the state it was created in, or one deferred from that state, has
    // certainly filled nothing. Any other state can follow an activation that recorded no pricing,
    // including a deferral retained before deferrals kept this.
    private bool IsKnownNeverActivated => PaperFillPricing is null
        ? LastLifecycleEvent == StrategyRunLifecycleEventType.Started &&
          TerminalStatus is null or StrategyRunStatus.Pending
        : PaperFillPricing.Source == PaperFillPricingSources.NotActivated;
}
