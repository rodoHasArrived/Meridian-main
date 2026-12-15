using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>History available for the requested half-open accounting period, as known at read time.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityTermsHistoryStatus>))]
public enum SecurityTermsHistoryStatus
{
    Unknown,
    Complete,
    NoApplicableDefinition,
    MissingReader,
    Partial
}

/// <summary>
/// One assessment per held security. SourceVersion identifies the definition actually read.
/// A compatibility projection cannot supply missing valid-time evidence.
/// </summary>
public sealed record SecurityAccountingTermsCoverage(
    Guid SecurityId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    SecurityTermsHistoryStatus History,
    long? SourceVersion,
    bool UsedCompatibilityFallback,
    DateTimeOffset? ChangedWithinPeriodAt = null)
{
    // The current generator cannot split an accrual across different economics.
    public bool SupportsSingleTermsPreview =>
        History == SecurityTermsHistoryStatus.Complete && SourceVersion is > 0 &&
        !UsedCompatibilityFallback && ChangedWithinPeriodAt is null;
}
