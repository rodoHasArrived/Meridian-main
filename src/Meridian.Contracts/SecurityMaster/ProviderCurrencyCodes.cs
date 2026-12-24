namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// The one reader of a currency code stated by a data provider beside an amount.
/// <para>
/// Vendors mark a minor unit with a lower-case last letter: <c>GBp</c> is pence, <c>ZAr</c> is
/// South African cents. Upper-casing such a code turns it into the major currency and makes the
/// amount a hundred times too large, so case is read before it is folded. Pence has an accepted
/// code, <see cref="PenceSterling"/>, and is kept as that; no amount is converted. The other
/// minor units have none, so they are refused with a reason rather than guessed.
/// </para>
/// </summary>
public static class ProviderCurrencyCodes
{
    /// <summary>Pence sterling, the one minor unit with an accepted code (<see cref="Iso4217Currencies.MarketExtensions"/>).</summary>
    public const string PenceSterling = "GBX";

    /// <summary>
    /// Reads <paramref name="stated"/>. True with the canonical upper-case code, or with null when
    /// nothing was stated; false with the reason when the code names a minor unit that has no
    /// accepted code. Any other text is trimmed and upper-cased for the caller's own validation.
    /// </summary>
    public static bool TryNormalize(string? stated, out string? code, out string? refusal)
    {
        refusal = null;
        code = null;
        if (string.IsNullOrWhiteSpace(stated))
            return true;

        var trimmed = stated.Trim();
        var upper = trimmed.ToUpperInvariant();
        if (upper == PenceSterling || trimmed == "GBp")
        {
            code = PenceSterling;
            return true;
        }

        // ZAC, ILA and USX are market codes for cents and agorot that are not ISO currencies.
        if (upper is "ZAC" or "ILA" or "USX"
            || trimmed.Length == 3 && char.IsAsciiLetterUpper(trimmed[0]) && char.IsAsciiLetterUpper(trimmed[1]) && char.IsAsciiLetterLower(trimmed[2]))
        {
            refusal = $"Currency '{trimmed}' names a minor unit that has no accepted currency code; only pence sterling ({PenceSterling}) is supported. State the amount in the major currency.";
            return false;
        }

        code = upper;
        return true;
    }

    /// <summary>
    /// <see cref="TryNormalize"/> for a caller that validates afterwards: a refused code keeps the
    /// spelling the provider sent, so it can never read as the major currency.
    /// </summary>
    public static string? Canonicalize(string? stated)
        => TryNormalize(stated, out var code, out _) ? code : stated!.Trim();
}
