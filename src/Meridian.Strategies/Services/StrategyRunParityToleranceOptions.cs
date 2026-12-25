using System.Globalization;

namespace Meridian.Strategies.Services;

/// <summary>
/// How far an observed run may sit from its backtest and still read as within tolerance. The
/// banded verdict is evidence beside the strict one, which still requires the same fills and net
/// P&amp;L within one cent. Neither grants promotion or live authority.
/// </summary>
public sealed class StrategyRunParityToleranceOptions
{
    public const string SectionKey = "Strategies:Parity:Tolerance";

    /// <summary>The longest timing tolerance accepted: the window fills are paired over.</summary>
    public static readonly int MaximumTimingToleranceSeconds = (int)StrategyRunFillAttribution.PairingWindow.TotalSeconds;

    /// <summary>Gap in money, after every charge, that is always within tolerance. Default one cent.</summary>
    public decimal AbsoluteGapTolerance { get; set; } = 0.01m;

    /// <summary>Gap allowed in basis points of the backtest's traded value, when larger than the absolute figure. Default none.</summary>
    public decimal RelativeGapToleranceBasisPoints { get; set; }

    /// <summary>
    /// Paired fills further apart than this are read as filled at a different time, and their
    /// price difference is attributed to timing rather than price. Default one minute.
    /// </summary>
    public int TimingToleranceSeconds { get; set; } = 60;

    /// <summary>Orders only one run filled that are still within tolerance. Default none.</summary>
    public int MaxUnmatchedFills { get; set; }

    /// <summary>Paired orders with different filled quantities that are still within tolerance. Default none.</summary>
    public int MaxQuantityDifferences { get; set; }

    /// <summary>Why these options cannot be used, or null when they can.</summary>
    public string? Validate()
    {
        if (AbsoluteGapTolerance < 0m)
            return $"{SectionKey}:AbsoluteGapTolerance must not be negative.";
        if (RelativeGapToleranceBasisPoints is < 0m or > 10_000m)
            return $"{SectionKey}:RelativeGapToleranceBasisPoints must be between 0 and 10000.";
        if (TimingToleranceSeconds < 0 || TimingToleranceSeconds > MaximumTimingToleranceSeconds)
            return string.Create(CultureInfo.InvariantCulture,
                $"{SectionKey}:TimingToleranceSeconds must be between 0 and {MaximumTimingToleranceSeconds}.");
        if (MaxUnmatchedFills < 0)
            return $"{SectionKey}:MaxUnmatchedFills must not be negative.";
        if (MaxQuantityDifferences < 0)
            return $"{SectionKey}:MaxQuantityDifferences must not be negative.";
        return null;
    }

    /// <summary>Returns the options when they are valid, and throws otherwise.</summary>
    public StrategyRunParityToleranceOptions EnsureValid() =>
        Validate() is { } error ? throw new ArgumentException(error) : this;

    /// <summary>The bands as a value for reports.</summary>
    public StrategyRunParityToleranceBands ToBands() => new(AbsoluteGapTolerance, RelativeGapToleranceBasisPoints,
        TimingToleranceSeconds, MaxUnmatchedFills, MaxQuantityDifferences);
}

/// <summary>The tolerance bands a <see cref="StrategyRunParityBandedVerdict"/> was read against.</summary>
public sealed record StrategyRunParityToleranceBands(
    decimal AbsoluteGapTolerance, decimal RelativeGapToleranceBasisPoints, int TimingToleranceSeconds,
    int MaxUnmatchedFills, int MaxQuantityDifferences);

/// <summary>How a <see cref="StrategyRunParityBandedVerdict"/> reads.</summary>
public static class StrategyRunParityBandedStatus
{
    public const string WithinTolerance = "within-tolerance";
    public const string OutsideTolerance = "outside-tolerance";

    /// <summary>The gap could not be attributed in full, so no tolerance claim is made.</summary>
    public const string Unassessed = "unassessed";
}

/// <summary>
/// The run's gap to its backtest set against configured tolerance bands. Evidence for review: it
/// changes no limit, approval or order.
/// </summary>
/// <param name="TotalGap">Backtest less observed trading cash, after every charge; positive is a cost to the observed run.</param>
/// <param name="AllowedGap">The larger of the absolute and relative tolerance on the backtest's traded value.</param>
public sealed record StrategyRunParityBandedVerdict(
    string Status, string Detail, StrategyRunParityToleranceBands Bands,
    decimal? TotalGap = null, decimal? AllowedGap = null, int UnmatchedFills = 0, int QuantityDifferences = 0)
{
    /// <summary>Reads <paramref name="gap"/> against <paramref name="tolerance"/>.</summary>
    public static StrategyRunParityBandedVerdict Evaluate(StrategyRunGapAttribution? gap, StrategyRunParityToleranceOptions tolerance)
    {
        ArgumentNullException.ThrowIfNull(tolerance);
        var bands = tolerance.ToBands();
        if (gap is null)
            return new(StrategyRunParityBandedStatus.Unassessed,
                "Fill economics are compared only with a parent run of the same strategy and parameters.", bands);
        if (gap.Status == StrategyRunGapAttributionStatus.Unassessed || gap.TotalGap is not { } total)
            return new(StrategyRunParityBandedStatus.Unassessed, gap.Detail, bands);
        var unmatched = gap.Missed + gap.Extra;
        if (gap.Status == StrategyRunGapAttributionStatus.Partial)
            return new(StrategyRunParityBandedStatus.Unassessed,
                $"Not every part of the fills' economics is retained ({string.Join(", ", gap.UnknownComponents ?? [])}), so the gap is not set against the tolerance bands.",
                bands, total, null, unmatched, gap.QuantityDifferences);

        var allowed = Math.Max(tolerance.AbsoluteGapTolerance,
            decimal.Round(gap.BacktestTradedValue * tolerance.RelativeGapToleranceBasisPoints / 10_000m, 2));
        var reasons = new List<string>(3);
        if (unmatched > tolerance.MaxUnmatchedFills)
            reasons.Add(string.Create(CultureInfo.InvariantCulture,
                $"{unmatched} orders filled in only one run, more than the {tolerance.MaxUnmatchedFills} allowed"));
        if (gap.QuantityDifferences > tolerance.MaxQuantityDifferences)
            reasons.Add(string.Create(CultureInfo.InvariantCulture,
                $"{gap.QuantityDifferences} paired orders filled different quantities, more than the {tolerance.MaxQuantityDifferences} allowed"));
        // Missed, extra and quantity-difference fills count at the cash they moved. When they leave
        // the runs holding different positions, that cash is matched by holdings nobody marked, so
        // the cash gap alone supports no tolerance claim either way.
        if (gap.PositionDifferences is { Count: > 0 } held)
        {
            if (reasons.Count == 0)
                return new(StrategyRunParityBandedStatus.Unassessed, string.Create(CultureInfo.InvariantCulture,
                    $"The runs end the dates both cover holding different quantities of {string.Join(", ", held)}, and the cash those fills moved is matched by holdings that are not marked, so the gap of {total:0.00} is not set against the tolerance bands."),
                    bands, total, null, unmatched, gap.QuantityDifferences);
        }
        else if (Math.Abs(total) > allowed)
            reasons.Insert(0, string.Create(CultureInfo.InvariantCulture, $"the gap of {total:0.00} is beyond the {allowed:0.00} allowed"));
        return reasons.Count == 0
            ? new(StrategyRunParityBandedStatus.WithinTolerance, string.Create(CultureInfo.InvariantCulture,
                $"The gap of {total:0.00} after every charge is within the {allowed:0.00} allowed, with {unmatched} unpaired orders and {gap.QuantityDifferences} quantity differences."),
                bands, total, allowed, unmatched, gap.QuantityDifferences)
            : new(StrategyRunParityBandedStatus.OutsideTolerance,
                $"Outside tolerance: {string.Join("; ", reasons)}.", bands, total, allowed, unmatched, gap.QuantityDifferences);
    }
}
