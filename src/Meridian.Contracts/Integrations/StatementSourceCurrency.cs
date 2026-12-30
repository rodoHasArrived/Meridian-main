using System.Text;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.Integrations;

/// <summary>
/// Reads the currency unit from the retained bytes of a bank statement. A plan retained by an earlier
/// version holds an upper-cased code, so <c>GBp</c> reads as <c>GBP</c> there and only the file still
/// shows that its amounts may be pence.
/// </summary>
public static class StatementSourceCurrency
{
    /// <summary>The <see cref="StatementPublicationRun.FailureCode"/> of a delivery whose file states a minor unit.</summary>
    public const string MinorUnitFailure = "MinorCurrencyUnit";

    /// <summary>
    /// True when a whole field of <paramref name="source"/> is a minor unit that upper-cases to
    /// <paramref name="currency"/>. Text such as "250 GBp dividend" is not a currency field. The CSV,
    /// BAI2, OFX and camt.053 formats all state the currency as a delimited field, element or attribute.
    /// </summary>
    public static bool StatesMinorUnit(ReadOnlySpan<byte> source, string currency)
    {
        // Codes and delimiters are ASCII. Dropping NUL bytes lets one scan read UTF-8, Latin-1 and UTF-16.
        var text = Encoding.Latin1.GetString(source).Replace("\0", string.Empty, StringComparison.Ordinal);
        for (var at = text.IndexOf(currency, StringComparison.OrdinalIgnoreCase); at >= 0;
             at = text.IndexOf(currency, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (ProviderCurrencyCodes.FoldsToMajorUnit(text.Substring(at, currency.Length)) &&
                EndsField(text, at - 1, -1) && EndsField(text, at + currency.Length, 1))
                return true;
        }
        return false;
    }

    private static bool EndsField(string text, int at, int step)
    {
        while (at >= 0 && at < text.Length && text[at] == ' ')
            at += step;
        return at < 0 || at >= text.Length || !char.IsLetterOrDigit(text[at]) && text[at] is not ('(' or ')');
    }
}
