namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// Reference data about a definition's instruments, supplied by whoever compiles it: typically
/// the Security Master. It lets expressions read an instrument's recorded terms and dividend
/// history instead of constants typed into the definition.
/// </summary>
/// <remarks>
/// The model is deliberately source-neutral so the engine does not depend on the Security
/// Master. For each instrument alias it carries:
/// <list type="bullet">
///   <item>constants, read as <c>Alias.name</c> (for example <c>A.dividend_rate</c>);</item>
///   <item>dates, read as a day count: <c>Alias.days_to_name</c> (for example <c>A.days_to_call</c>),
///   negative once the date has passed;</item>
///   <item>cash distributions, which feed the dividend fields
///   (<c>A.trailing_dividend</c>, <c>A.dividend_yield</c>, <c>A.last_dividend</c>,
///   <c>A.days_since_ex_dividend</c>).</item>
/// </list>
/// A constant the definition declares itself takes precedence over a reference constant of the
/// same name. Dividend fields only ever use distributions whose ex-date is on or before the day
/// being evaluated, so they cannot look ahead.
/// </remarks>
public sealed class StrategyReferenceData
{
    private readonly Dictionary<string, StrategyInstrumentReference> _byAlias;

    /// <param name="byAlias">Reference data keyed by instrument alias.</param>
    public StrategyReferenceData(IReadOnlyDictionary<string, StrategyInstrumentReference> byAlias)
    {
        ArgumentNullException.ThrowIfNull(byAlias);
        _byAlias = new Dictionary<string, StrategyInstrumentReference>(byAlias, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>No reference data: every instrument has only what the definition declares.</summary>
    public static StrategyReferenceData Empty { get; } = new(new Dictionary<string, StrategyInstrumentReference>());

    /// <summary>Returns the reference data for an alias, or an empty one.</summary>
    public StrategyInstrumentReference For(string alias) =>
        _byAlias.GetValueOrDefault(alias) ?? StrategyInstrumentReference.Empty;

    /// <summary>
    /// Names an expression may use for reference constants and dates, with what they mean. The
    /// list is the well-known vocabulary; a source may supply further names.
    /// </summary>
    public static IReadOnlyList<(string Name, string Description)> WellKnownNames { get; } =
    [
        ("dividend_rate", "Stated dividend rate of a preferred share, as recorded."),
        ("annual_dividend", "Annual cash dividend per share, as recorded in the dividend schedule."),
        ("is_cumulative", "1 when a preferred share's dividends are cumulative, otherwise 0."),
        ("redemption_price", "Redemption price per share of a preferred share."),
        ("liquidation_multiple", "Liquidation preference multiple of a preferred share."),
        ("conversion_ratio", "Shares of the underlying received per convertible share."),
        ("conversion_price", "Conversion price of a convertible share."),
        ("tick_size", "Minimum price increment."),
        ("lot_size", "Standard trading lot."),
        ("is_investment_grade", "1 when the composite credit rating is investment grade, otherwise 0."),
        ("days_to_call", "Calendar days until the first call date; negative once callable."),
        ("days_to_redemption", "Calendar days until the redemption date."),
        ("days_to_conversion_start", "Calendar days until conversion becomes possible."),
        ("days_to_conversion_end", "Calendar days until conversion stops being possible.")
    ];
}

/// <summary>Reference data for one instrument.</summary>
public sealed class StrategyInstrumentReference
{
    private readonly (DateOnly ExDate, decimal Amount)[] _distributions;

    /// <param name="constants">Numeric terms, read as <c>Alias.name</c>.</param>
    /// <param name="dates">Dated terms, read as <c>Alias.days_to_name</c>.</param>
    /// <param name="distributions">Cash paid per share, by ex-date.</param>
    public StrategyInstrumentReference(
        IReadOnlyDictionary<string, double>? constants = null,
        IReadOnlyDictionary<string, DateOnly>? dates = null,
        IEnumerable<StrategyCashDistribution>? distributions = null)
    {
        Constants = new Dictionary<string, double>(constants ?? new Dictionary<string, double>(), StringComparer.OrdinalIgnoreCase);
        Dates = new Dictionary<string, DateOnly>(dates ?? new Dictionary<string, DateOnly>(), StringComparer.OrdinalIgnoreCase);
        Distributions = [.. (distributions ?? []).Where(d => d.AmountPerShare > 0m).OrderBy(d => d.ExDate)];
        _distributions = [.. Distributions.Select(d => (d.ExDate, d.AmountPerShare))];
    }

    /// <summary>An instrument with no reference data.</summary>
    public static StrategyInstrumentReference Empty { get; } = new();

    /// <summary>Numeric terms.</summary>
    public IReadOnlyDictionary<string, double> Constants { get; }

    /// <summary>Dated terms.</summary>
    public IReadOnlyDictionary<string, DateOnly> Dates { get; }

    /// <summary>Cash distributions, oldest first.</summary>
    public IReadOnlyList<StrategyCashDistribution> Distributions { get; }

    /// <summary>The most recent distribution with an ex-date on or before <paramref name="date"/>.</summary>
    public StrategyCashDistribution? LastDistribution(DateOnly date)
    {
        for (var i = _distributions.Length - 1; i >= 0; i--)
        {
            if (_distributions[i].ExDate <= date)
                return new StrategyCashDistribution(_distributions[i].ExDate, _distributions[i].Amount);
        }

        return null;
    }

    /// <summary>
    /// Cash distributed per share with an ex-date in the year ending on <paramref name="date"/>,
    /// or <c>null</c> when no distribution is on record up to that date.
    /// </summary>
    public decimal? TrailingDistributions(DateOnly date)
    {
        var from = date.AddYears(-1);
        var total = 0m;
        var any = false;
        foreach (var (exDate, amount) in _distributions)
        {
            if (exDate > date)
                break;
            any = true;
            if (exDate > from)
                total += amount;
        }

        return any ? total : null;
    }
}

/// <summary>A cash payment per share.</summary>
/// <param name="ExDate">First day the shares trade without the payment.</param>
/// <param name="AmountPerShare">Cash per share.</param>
public sealed record StrategyCashDistribution(DateOnly ExDate, decimal AmountPerShare);
