using System.Text.Json.Serialization;

namespace Meridian.Strategies.Models;

/// <summary>Where a paper run's fills were priced.</summary>
public static class PaperFillPricingSources
{
    /// <summary>Meridian's in-process paper gateway matched the orders against observed quotes and trades.</summary>
    public const string InProcess = "in-process";

    /// <summary>An external broker's paper venue filled the orders.</summary>
    public const string BrokerPaper = "broker-paper";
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
public sealed record PaperFillPricing(string Source, int? MaxObservationAgeSeconds)
{
    /// <summary>A broker's paper venue filled the orders.</summary>
    public static PaperFillPricing BrokerPaper { get; } = new(PaperFillPricingSources.BrokerPaper, null);

    /// <summary>The in-process matcher priced fills, with the given observation age limit or none.</summary>
    public static PaperFillPricing InProcess(TimeSpan? maxObservationAge) => new(PaperFillPricingSources.InProcess,
        maxObservationAge is { } window ? (int)Math.Ceiling(window.TotalSeconds) : null);

    /// <summary>True when the in-process matcher could fill against an observation of any age.</summary>
    public bool IsUnbounded => Source == PaperFillPricingSources.InProcess && MaxObservationAgeSeconds is null;

    /// <summary>
    /// The weaker of two activations' pricing, so a run that ran under any unbounded activation
    /// reads as unbounded, and one that ran under several windows reads as the widest.
    /// </summary>
    public PaperFillPricing Combine(PaperFillPricing other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Source == PaperFillPricingSources.BrokerPaper)
            return other;
        if (other.Source == PaperFillPricingSources.BrokerPaper)
            return this;
        return IsUnbounded || other.IsUnbounded
            ? InProcess(null)
            : new(PaperFillPricingSources.InProcess, Math.Max(MaxObservationAgeSeconds!.Value, other.MaxObservationAgeSeconds!.Value));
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
    /// the same run recorded. Runs other than paper runs are returned unchanged.
    /// </summary>
    public StrategyRunEntry WithPaperFillPricing(PaperFillPricing pricing)
    {
        ArgumentNullException.ThrowIfNull(pricing);
        if (RunType != RunType.Paper)
            return this;

        return this with { PaperFillPricing = ReadPaperFillPricing() is { } recorded ? recorded.Combine(pricing) : pricing };
    }
}
