using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.ReferenceRates;

/// <summary>
/// A rate source's own statement of whether it is the publisher of record of the rates it serves.
/// A source that does not implement this is judged by the consumer's existing rules.
/// </summary>
public interface IRateFixingAuthorityDeclaration
{
    /// <summary>
    /// True when the source is the rate's own publisher of record. False when it redistributes
    /// another publisher's rate: its fixings can be read and compared, but not recorded as
    /// contractual index fixings.
    /// </summary>
    bool IsPublisherOfRecord { get; }
}

/// <summary>The one rule for whether a source's fixings may be recorded as contractual index fixings.</summary>
public static class RateFixingAuthority
{
    /// <summary>
    /// Why <paramref name="provider"/>'s fixings cannot be recorded as contractual, or null when
    /// the source has not declared itself a redistributor. Reading and comparing are never refused.
    /// </summary>
    public static string? RecordingRefusal(ISecurityRateObservationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider is IRateFixingAuthorityDeclaration { IsPublisherOfRecord: false }
            ? $"{provider.Name} is declared as a distributor of another publisher's rate, not the publisher of record, so its fixings cannot be recorded as contractual index fixings. Use the publisher of record, or record the fixing by hand with its source."
            : null;
    }
}
