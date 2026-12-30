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

    /// <summary>
    /// <see cref="TryNormalize"/> for a source whose single currency covers several amounts, or whose
    /// amounts are balances rather than quoted prices. Such files often give a price in pence beside a
    /// value in pounds, so one stated pence code does not say which amounts are pence: neither keeping
    /// them as <see cref="PenceSterling"/> nor dividing by 100 is safe. Pence is refused here as well.
    /// </summary>
    public static bool TryNormalizeMajorUnit(string? stated, out string? code, out string? refusal)
    {
        if (!TryNormalize(stated, out code, out refusal))
            return false;
        if (code != PenceSterling)
            return true;

        code = null;
        refusal = $"Currency '{stated!.Trim()}' is pence sterling. Which of the stated amounts are in pence cannot be proved, so none is converted. State every amount in GBP.";
        return false;
    }

    /// <summary>
    /// True when upper-casing <paramref name="stated"/> would replace a minor unit with its major
    /// currency (<c>GBp</c>, <c>ZAr</c>). False for <c>GBX</c> or <c>ZAC</c>, which keep their unit.
    /// </summary>
    public static bool FoldsToMajorUnit(string? stated)
        => !string.IsNullOrWhiteSpace(stated)
            && !string.Equals(Canonicalize(stated), stated.Trim().ToUpperInvariant(), StringComparison.Ordinal)
            && stated.Trim().ToUpperInvariant() is not ("ZAC" or "ILA" or "USX" or PenceSterling);
}
