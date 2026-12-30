namespace Meridian.Contracts.SecurityMaster;

/// <summary>A price in its security's currency, or the reason it cannot be stated there.</summary>
public sealed record SecurityPriceInCurrency(decimal? Price, string? Diagnostic, SecurityValuationBlockerDto? Blocker);

/// <summary>
/// Reads a retained price's quote currency against the currency of the security it values. No FX is
/// performed: a different currency is refused. Pence sterling on a GBP security is the one exact
/// minor-unit conversion, 100 <c>GBX</c> to 1 <c>GBP</c>.
/// </summary>
public static class SecurityPriceCurrency
{
    public const string MismatchCode = "PriceCurrencyMismatch";
    public const string UnstatedDiagnostic = "QuoteCurrencyUnstated";
    public const string MinorUnitDiagnostic = "MinorUnitConverted";
    private const decimal PencePerPound = 100m;

    /// <summary>
    /// The validated canonical code to retain for a stated quote currency, or null when none was
    /// stated. A code that is not recognised, or a minor unit without an accepted code, is rejected.
    /// </summary>
    public static string? ToRetainedCode(string? stated)
    {
        if (!ProviderCurrencyCodes.TryNormalize(stated, out var code, out var refusal))
            throw new ArgumentException(refusal, nameof(stated));
        if (code is not null && !Iso4217Currencies.IsRecognized(code))
            throw new ArgumentException($"Quote currency '{stated!.Trim()}' is not a recognised currency code.", nameof(stated));
        return code;
    }

    /// <summary>Whether a stated quote currency is neither absent nor the security's own currency.</summary>
    public static bool Differs(string? quoteCurrency, string securityCurrency)
        => quoteCurrency is not null
           && !string.Equals(quoteCurrency, ProviderCurrencyCodes.Canonicalize(securityCurrency), StringComparison.Ordinal);

    /// <summary>
    /// <paramref name="price"/> in <paramref name="securityCurrency"/>. A price that states no
    /// currency is read in the security's, as before, and says so when the quote is an amount of
    /// money; a percent-of-par quote is a ratio and needs no such note.
    /// </summary>
    public static SecurityPriceInCurrency Express(
        decimal price, SecurityPriceUnit unit, string? quoteCurrency, string securityCurrency)
    {
        if (quoteCurrency is null)
        {
            return new(price, unit == SecurityPriceUnit.CurrencyPerUnit
                ? $"{UnstatedDiagnostic}: the retained price states no quote currency; it is read as {securityCurrency}."
                : null, null);
        }

        if (!Differs(quoteCurrency, securityCurrency))
            return new(price, null, null);

        if (unit == SecurityPriceUnit.CurrencyPerUnit && quoteCurrency == ProviderCurrencyCodes.PenceSterling
            && ProviderCurrencyCodes.Canonicalize(securityCurrency) == "GBP")
        {
            return new(price / PencePerPound,
                $"{MinorUnitDiagnostic}: the retained price is in pence (GBX); 100 GBX = 1 GBP.", null);
        }

        return new(null, null, new SecurityValuationBlockerDto(MismatchCode,
            $"The retained price is quoted in {quoteCurrency} and the security is in {securityCurrency}. No FX conversion is applied; record a price in {securityCurrency}."));
    }
}
