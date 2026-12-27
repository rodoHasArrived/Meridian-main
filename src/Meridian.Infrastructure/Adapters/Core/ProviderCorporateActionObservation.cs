namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// What a provider field says about one corporate-action family for one session.
/// </summary>
public enum CorporateActionObservationState
{
    /// <summary>The provider did not supply the field.</summary>
    Missing = 0,

    /// <summary>The provider supplied the field and declared no event (split factor 1, dividend 0).</summary>
    Neutral = 1,

    /// <summary>The provider declared an event with a usable value.</summary>
    Declared = 2,

    /// <summary>The provider supplied a value that cannot describe an event (for example a non-positive split factor).</summary>
    Invalid = 3,
}

/// <summary>A classified provider observation; <see cref="Value"/> is set only when <see cref="State"/> is Declared.</summary>
public readonly record struct CorporateActionObservation(CorporateActionObservationState State, decimal? Value = null)
{
    public bool IsDeclared => State == CorporateActionObservationState.Declared;
}

/// <summary>
/// Classifies provider-declared corporate-action fields. Only fields the provider states as
/// split or dividend evidence are classified here: the ratio between adjusted and ordinary
/// prices reflects every adjustment the vendor applied (dividends included) and is never a
/// split observation.
/// </summary>
public static class ProviderCorporateActionObservation
{
    /// <summary>Failure code for a required corporate-action field the provider omitted.</summary>
    public const string MissingFieldCode = "missing-field";

    /// <summary>Failure code for a malformed or out-of-range provider record.</summary>
    public const string InvalidRecordCode = "invalid-record";

    /// <summary>Failure code for two observations of the same session that disagree.</summary>
    public const string ConflictingObservationCode = "conflicting-observation";

    /// <summary>
    /// Classifies a split factor expressed as new shares per old share (2 for a 2-for-1 split,
    /// 0.125 for a 1-for-8 reverse split).
    /// </summary>
    public static CorporateActionObservation ClassifySplitFactor(decimal? factor) => factor switch
    {
        null => new(CorporateActionObservationState.Missing),
        <= 0m => new(CorporateActionObservationState.Invalid),
        1m => new(CorporateActionObservationState.Neutral),
        { } declared => new(CorporateActionObservationState.Declared, declared),
    };

    /// <summary>
    /// Classifies a split declared as numerator:denominator (4:1 is a 4-for-1 split) and
    /// projects it to new shares per old share.
    /// </summary>
    public static CorporateActionObservation ClassifySplitRatio(decimal? numerator, decimal? denominator)
    {
        if (numerator is null && denominator is null)
            return new(CorporateActionObservationState.Missing);
        if (numerator is not > 0m || denominator is not > 0m)
            return new(CorporateActionObservationState.Invalid);
        return numerator.Value == denominator.Value
            ? new(CorporateActionObservationState.Neutral)
            : new(CorporateActionObservationState.Declared, numerator.Value / denominator.Value);
    }

    /// <summary>Classifies a cash dividend per share.</summary>
    public static CorporateActionObservation ClassifyCashDividend(decimal? amount) => amount switch
    {
        null => new(CorporateActionObservationState.Missing),
        < 0m => new(CorporateActionObservationState.Invalid),
        0m => new(CorporateActionObservationState.Neutral),
        { } declared => new(CorporateActionObservationState.Declared, declared),
    };
}
