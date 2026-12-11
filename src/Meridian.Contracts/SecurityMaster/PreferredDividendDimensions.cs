namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// The two independent dimensions of a preferred dividend: how the rate is set
/// (<c>Fixed</c> or <c>Floating</c>) and whether missed dividends accumulate
/// (<c>Cumulative</c> or <c>NonCumulative</c>). A null dimension is unknown.
/// </summary>
/// <remarks>
/// The retired <c>dividendType</c> field held one value from both dimensions at once
/// (<c>Fixed</c>, <c>Floating</c> or <c>Cumulative</c>), so a fixed-rate cumulative preferred could
/// not be recorded. A legacy value fills only the dimension it names and never guesses the other.
/// </remarks>
public sealed record PreferredDividendDimensions(string? Calculation, string? Accumulation)
{
    /// <summary>Values of the rate-setting dimension.</summary>
    public static IReadOnlyList<string> CalculationValues { get; } = ["Fixed", "Floating"];

    /// <summary>Values of the accumulation dimension.</summary>
    public static IReadOnlyList<string> AccumulationValues { get; } = ["Cumulative", "NonCumulative"];

    /// <summary>Values the retired single-valued <c>dividendType</c> field accepted.</summary>
    public static IReadOnlyList<string> LegacyValues { get; } = ["Fixed", "Floating", "Cumulative"];

    /// <summary>True when neither dimension is known.</summary>
    public bool IsEmpty => Calculation is null && Accumulation is null;

    /// <summary>Cumulative → true, NonCumulative → false, unknown → null.</summary>
    public bool? IsCumulative => Accumulation switch
    {
        "Cumulative" => true,
        "NonCumulative" => false,
        _ => null
    };

    /// <summary>
    /// The single legacy label that best describes these dimensions, for callers that still read
    /// <c>DividendType</c>: the accumulation when it is cumulative, otherwise the calculation.
    /// </summary>
    public string? LegacyLabel => Accumulation == "Cumulative" ? "Cumulative" : Calculation;

    /// <summary>
    /// Combines the explicit dimensions with an optional legacy value. Explicit values win; the
    /// legacy value fills only the dimension it names. Returns an error when a value is outside its
    /// vocabulary or when the legacy value contradicts an explicit one.
    /// </summary>
    public static bool TryResolve(
        string? legacyDividendType,
        string? calculation,
        string? accumulation,
        out PreferredDividendDimensions dimensions,
        out string? error)
    {
        dimensions = new PreferredDividendDimensions(null, null);
        error = null;

        if (calculation is not null && !CalculationValues.Contains(calculation))
        {
            error = $"Dividend calculation '{calculation}' is not one of: {string.Join(", ", CalculationValues)}.";
            return false;
        }

        if (accumulation is not null && !AccumulationValues.Contains(accumulation))
        {
            error = $"Dividend accumulation '{accumulation}' is not one of: {string.Join(", ", AccumulationValues)}.";
            return false;
        }

        if (legacyDividendType is not null)
        {
            switch (legacyDividendType)
            {
                case "Fixed" or "Floating":
                    if (calculation is not null && calculation != legacyDividendType)
                    {
                        error = $"Legacy dividendType '{legacyDividendType}' contradicts dividendCalculation '{calculation}'.";
                        return false;
                    }

                    calculation = legacyDividendType;
                    break;
                case "Cumulative":
                    if (accumulation is not null && accumulation != legacyDividendType)
                    {
                        error = $"Legacy dividendType '{legacyDividendType}' contradicts dividendAccumulation '{accumulation}'.";
                        return false;
                    }

                    accumulation = legacyDividendType;
                    break;
                default:
                    error = $"Legacy dividendType '{legacyDividendType}' is not one of: {string.Join(", ", LegacyValues)}.";
                    return false;
            }
        }

        dimensions = new PreferredDividendDimensions(calculation, accumulation);
        return true;
    }

    /// <summary>As <see cref="TryResolve"/>, throwing <see cref="InvalidOperationException"/> on an error.</summary>
    public static PreferredDividendDimensions Resolve(string? legacyDividendType, string? calculation, string? accumulation)
        => TryResolve(legacyDividendType, calculation, accumulation, out var dimensions, out var error)
            ? dimensions
            : throw new InvalidOperationException(error);
}
