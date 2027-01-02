namespace Meridian.Contracts.SecurityMaster;

/// <summary>Composes the existing independently versioned equity features without guessing
/// the missing dimension or substituting another security revision. Read-only, not trading eligibility.</summary>
public sealed record EquityContractFeatureSet(Guid SecurityId, long Version, PreferredEquityTermsDto Preferred,
    PreferredDividendDimensions Dividend, ConvertibleEquityTermsDto? Conversion)
{
    public static EquityContractFeatureSet Compose(PreferredEquityTermsDto preferred, ConvertibleEquityTermsDto? conversion = null)
    {
        ArgumentNullException.ThrowIfNull(preferred);
        if (preferred.SecurityId == Guid.Empty || preferred.Version <= 0
            || preferred.Classification is not ("Preferred" or "ConvertiblePreferred"))
            throw new ArgumentException("A canonical preferred security revision is required.", nameof(preferred));
        var dividend = PreferredDividendDimensions.Resolve(preferred.DividendType,
            preferred.DividendCalculation, preferred.DividendAccumulation);
        if (preferred.IsCumulative is { } cumulative)
        {
            if (dividend.IsCumulative is { } explicitCumulative && cumulative != explicitCumulative)
                throw new ArgumentException("Conflicting preferred accumulation features.", nameof(preferred));
            dividend = dividend with { Accumulation = cumulative ? "Cumulative" : "NonCumulative" };
        }
        if ((preferred.Classification == "ConvertiblePreferred") != (conversion is not null)
            || conversion is not null && (conversion.SecurityId != preferred.SecurityId || conversion.Version != preferred.Version
                || conversion.Classification != preferred.Classification))
            throw new ArgumentException("Convertible terms must identify the same preferred security revision.", nameof(conversion));
        return new(preferred.SecurityId, preferred.Version, preferred, dividend, conversion);
    }
}
