using System.Globalization;
using System.Text.RegularExpressions;

namespace Meridian.Ui.Services.Services;

/// <summary>
/// Reading and wording shared by the holdings scenario and the period replay. The browser applies the
/// same rules in <c>portfolio-symbol-list.ts</c> and <c>format.ts</c>; keep them aligned.
/// </summary>
internal static partial class HoldingsStudyText
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    // ------------------------------------------------------------------ //
    //  Reading                                                             //
    // ------------------------------------------------------------------ //

    /// <summary>A plain number, with no exponent, grouping or unit. Anything else is a problem and never a zero.</summary>
    public static decimal Number(string? text, string label, List<string> problems)
    {
        if (PlainNumber().IsMatch(text?.Trim() ?? "") && decimal.TryParse(text, NumberStyles.Number, Invariant, out var value))
            return value;
        problems.Add($"Enter a number for the {label}.");
        return 0m;
    }

    public static List<(string Symbol, decimal Value)> SymbolNumbers(
        string? text, List<string> problems, Func<string, string> unreadable, Func<string, string> repeated, bool percent = false, bool allowZero = true)
    {
        var found = new List<(string Symbol, decimal Value)>();
        foreach (var entry in Entries(text))
        {
            var match = SymbolNumber().Match(entry);
            if (!match.Success || match.Groups[3].Success && !percent || !decimal.TryParse(match.Groups[2].Value, NumberStyles.Number, Invariant, out var value) || value == 0m && !allowZero)
            {
                problems.Add(unreadable(entry));
                continue;
            }

            var symbol = match.Groups[1].Value.ToUpperInvariant();
            if (found.Any(item => item.Symbol == symbol))
                problems.Add(repeated(symbol));
            else
                found.Add((symbol, value));
        }

        return found;
    }

    /// <summary>Trades are a symbol and a quantity; a minus sign sells.</summary>
    public static List<(string Symbol, decimal Value)> Trades(string? text, List<string> problems) => SymbolNumbers(
        text, problems,
        static entry => $"\"{entry}\" is not a trade. Write a symbol and a quantity, such as AAPL -50.",
        static symbol => $"{symbol} appears more than once. Combine its quantities.",
        allowZero: false);

    public static IEnumerable<string> Entries(string? text) =>
        (text ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A number as someone would type it, which the rules above read back unchanged.</summary>
    public static string Typed(decimal value) => value.ToString("0.############################", Invariant);

    public static string TypedPairs(IEnumerable<(string Symbol, decimal Value)> pairs) => string.Join(", ", pairs.Select(static pair => $"{pair.Symbol} {Typed(pair.Value)}"));

    // ------------------------------------------------------------------ //
    //  Wording                                                             //
    // ------------------------------------------------------------------ //

    public static string Amount(decimal value, string? currency) =>
        value.ToString("#,##0.00", Invariant) + (string.IsNullOrWhiteSpace(currency) ? "" : $" {currency.Trim()}");

    /// <summary>A change in value. One that was not measured never reads as zero.</summary>
    public static string Money(decimal? value, string? currency)
    {
        if (value is not { } exact)
            return "Not measured";
        // Rounded first, so half a cent is not shown as a signed zero.
        var amount = Math.Round(exact, 2, MidpointRounding.AwayFromZero);
        return amount == 0m ? Amount(0m, currency) : (amount > 0m ? "+" : "") + Amount(amount, currency);
    }

    public static string Quantity(decimal? value) => value?.ToString("#,##0.########", Invariant) ?? "";

    /// <summary>A percentage already in points, with its sign.</summary>
    public static string SignedPercent(decimal value, string format = "0.##") => Signed(value, format) + "%";

    public static string Signed(decimal value, string format = "0.##")
    {
        var text = value.ToString(format, Invariant);
        return value > 0m && text != "0" ? "+" + text : text == "-0" ? "0" : text;
    }

    public static string Fraction(decimal fraction) => (fraction * 100m).ToString("0.#", Invariant) + "%";

    /// <summary>A stored return, as a signed percentage.</summary>
    public static string Return(double fraction) => SignedPercent((decimal)(fraction * 100d), "0.#");

    public static string Moment(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", Invariant);

    public static string Count(int count, string one) => string.Create(Invariant, $"{count:N0} {one}{(count == 1 ? "" : "s")}");

    /// <summary>What the figures do not cover, or empty when they cover everything.</summary>
    public static string LeftOut(bool partial, decimal? coveredGrossShare, IEnumerable<string> symbols) => !partial ? "" :
        (coveredGrossShare is { } share ? $"The figures cover {Fraction(share)} of gross holdings by value. " : "")
        + $"They say nothing about {string.Join(", ", symbols)}, which could make the loss larger or smaller.";

    public static string Provenance(string? digest, string model) => digest is null ? $"Model {model}"
        : $"Inputs SHA-256 {digest} ({model}). Two results with this value used the same inputs and assumptions.";

    public static string Sentences(params string[] parts) => string.Join(" ", parts.Where(static part => part.Length > 0));

    [GeneratedRegex(@"^[+-]?[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainNumber();

    [GeneratedRegex(@"^(\S+)\s+([+-]?[0-9]+(?:\.[0-9]+)?)(\s*%)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolNumber();
}
