namespace Meridian.Contracts.Ledger;

/// <summary>Shared minor-unit precision for currency-specific monetary allocations.</summary>
public static class CurrencyMinorUnits
{
    /// <summary>
    /// Returns the currency's ISO 4217 decimal precision, with two decimals for ordinary currencies.
    /// The code is matched after trimming and upper-casing, so <c>"jpy"</c> and <c>" JPY "</c>
    /// resolve to the same zero-decimal precision as <c>"JPY"</c> instead of falling through to the
    /// two-decimal default and producing fractional yen.
    /// </summary>
    public static int GetPrecision(string? currency)
        => Normalize(currency) switch
        {
            "CLF" or "UYW" => 4,
            "BHD" or "IQD" or "JOD" or "KWD" or "LYD" or "OMR" or "TND" => 3,
            "BIF" or "BYR" or "CLP" or "DJF" or "GNF" or "ISK" or "JPY" or "KMF" or "KRW" or "PYG" or
                "RWF" or "UGX" or "UYI" or "VND" or "VUV" or "XAF" or "XOF" or "XPF" => 0,
            _ => 2
        };

    private static string Normalize(string? currency)
    {
        if (string.IsNullOrEmpty(currency))
            return string.Empty;

        // Fast path: canonical three-letter upper-case codes need no allocation.
        if (currency.Length == 3 && char.IsAsciiLetterUpper(currency[0])
            && char.IsAsciiLetterUpper(currency[1]) && char.IsAsciiLetterUpper(currency[2]))
            return currency;

        return currency.Trim().ToUpperInvariant();
    }
}
