using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Meridian.Infrastructure.Utilities;

/// <summary>
/// Symbol conventions for one exchange-listed preferred series. The same issue is written
/// differently by each market-data source (e.g. Arbor Realty Series D: ACT <c>ABR$D</c>,
/// CQS <c>ABRpD</c>, Nasdaq Integrated <c>ABR-D</c>, Meridian/Yahoo <c>ABR-PD</c>,
/// Interactive Brokers local symbol <c>ABR PRD</c>).
/// </summary>
public enum PreferredSymbolConvention
{
    /// <summary>Meridian's canonical form, shared with Yahoo Finance: <c>ROOT-P{Series}</c>.</summary>
    Canonical = 0,

    /// <summary>Nasdaq Integrated (Nasdaq protocol) symbology: <c>ROOT-{Series}</c>.</summary>
    NasdaqIntegrated = 1,

    /// <summary>CQS / CTA symbology, also used by Polygon: <c>ROOTp{Series}</c>.</summary>
    Cqs = 2,

    /// <summary>FINRA ACT symbology: <c>ROOT${Series}</c>.</summary>
    Act = 3,

    /// <summary>Interactive Brokers local symbol: <c>ROOT PR{Series}</c>.</summary>
    InteractiveBrokers = 4
}

/// <summary>
/// A preferred series identified by its common-stock root and series letter(s), convertible
/// between the source-specific symbol conventions in <see cref="PreferredSymbolConvention"/>.
/// </summary>
/// <remarks>
/// This is a deterministic formatting aid for aliases. It does not establish identity: the
/// Security Master remains the authority for which security a symbol names.
/// </remarks>
public readonly partial record struct PreferredSeriesSymbol
{
    private PreferredSeriesSymbol(string root, string series)
    {
        Root = root;
        Series = series;
    }

    /// <summary>The issuer's root symbol, e.g. <c>ABR</c>.</summary>
    public string Root { get; }

    /// <summary>The series designator, one or two letters, e.g. <c>D</c>.</summary>
    public string Series { get; }

    /// <summary>Creates a series from a root and series designator, validating both.</summary>
    public static PreferredSeriesSymbol Create(string root, string series)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(series);
        var normalizedRoot = root.Trim().ToUpperInvariant();
        var normalizedSeries = series.Trim().ToUpperInvariant();
        if (!RootPattern().IsMatch(normalizedRoot))
            throw new ArgumentException($"'{root}' is not a valid preferred root symbol.", nameof(root));
        if (!SeriesPattern().IsMatch(normalizedSeries))
            throw new ArgumentException($"'{series}' is not a valid preferred series designator.", nameof(series));
        return new PreferredSeriesSymbol(normalizedRoot, normalizedSeries);
    }

    /// <summary>Renders the series in the given convention.</summary>
    public string Format(PreferredSymbolConvention convention) => convention switch
    {
        PreferredSymbolConvention.Canonical => $"{Root}-P{Series}",
        PreferredSymbolConvention.NasdaqIntegrated => $"{Root}-{Series}",
        PreferredSymbolConvention.Cqs => $"{Root}p{Series}",
        PreferredSymbolConvention.Act => $"{Root}${Series}",
        PreferredSymbolConvention.InteractiveBrokers => $"{Root} PR{Series}",
        _ => throw new ArgumentOutOfRangeException(nameof(convention), convention, null)
    };

    /// <inheritdoc />
    public override string ToString() => Format(PreferredSymbolConvention.Canonical);

    /// <summary>
    /// Parses a symbol written in a known convention. The convention must be supplied because
    /// some forms are ambiguous without it: <c>BRK-B</c> is a Nasdaq Integrated preferred but a
    /// Tiingo class share.
    /// </summary>
    public static bool TryParse(string? symbol, PreferredSymbolConvention convention, out PreferredSeriesSymbol result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(symbol))
            return false;

        var trimmed = symbol.Trim();
        var match = convention switch
        {
            PreferredSymbolConvention.Canonical => CanonicalForm().Match(trimmed.ToUpperInvariant()),
            PreferredSymbolConvention.NasdaqIntegrated => NasdaqForm().Match(trimmed.ToUpperInvariant()),
            // CQS keeps the lowercase 'p' as the preferred marker, so it is matched case-sensitively.
            PreferredSymbolConvention.Cqs => CqsForm().Match(trimmed),
            PreferredSymbolConvention.Act => ActForm().Match(trimmed.ToUpperInvariant()),
            PreferredSymbolConvention.InteractiveBrokers => IbForm().Match(trimmed.ToUpperInvariant()),
            _ => Match.Empty
        };

        if (!match.Success)
            return false;

        result = new PreferredSeriesSymbol(match.Groups["root"].Value.ToUpperInvariant(), match.Groups["series"].Value.ToUpperInvariant());
        return true;
    }

    /// <summary>
    /// Parses a symbol in whichever convention it unambiguously belongs to: canonical
    /// (<c>-P</c>), CQS (<c>p</c>), ACT (<c>$</c>) or Interactive Brokers (<c> PR</c>). The bare
    /// Nasdaq Integrated dash form is never inferred, because it collides with class shares.
    /// </summary>
    public static bool TryParseUnambiguous(string? symbol, [NotNullWhen(true)] out PreferredSymbolConvention? convention, out PreferredSeriesSymbol result)
    {
        foreach (var candidate in UnambiguousConventions)
        {
            if (TryParse(symbol, candidate, out result))
            {
                convention = candidate;
                return true;
            }
        }

        convention = null;
        result = default;
        return false;
    }

    private static readonly PreferredSymbolConvention[] UnambiguousConventions =
    [
        PreferredSymbolConvention.Act,
        PreferredSymbolConvention.Cqs,
        PreferredSymbolConvention.InteractiveBrokers,
        PreferredSymbolConvention.Canonical
    ];

    [GeneratedRegex("^[A-Z]{1,6}$", RegexOptions.CultureInvariant)]
    private static partial Regex RootPattern();

    [GeneratedRegex("^[A-Z]{1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex SeriesPattern();

    [GeneratedRegex("^(?<root>[A-Z]{1,6})-P(?<series>[A-Z]{1,2})$", RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalForm();

    [GeneratedRegex("^(?<root>[A-Z]{1,6})-(?<series>[A-Z]{1,2})$", RegexOptions.CultureInvariant)]
    private static partial Regex NasdaqForm();

    [GeneratedRegex("^(?<root>[A-Z]{1,6})p(?<series>[A-Z]{1,2})$", RegexOptions.CultureInvariant)]
    private static partial Regex CqsForm();

    [GeneratedRegex(@"^(?<root>[A-Z]{1,6})\$(?<series>[A-Z]{1,2})$", RegexOptions.CultureInvariant)]
    private static partial Regex ActForm();

    [GeneratedRegex("^(?<root>[A-Z]{1,6}) PR ?(?<series>[A-Z]{1,2})$", RegexOptions.CultureInvariant)]
    private static partial Regex IbForm();
}
