namespace Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

/// <summary>What the strategy did on one trading day.</summary>
public enum PairRotationAction
{
    /// <summary>No order was placed.</summary>
    None,

    /// <summary>The base position orders were placed.</summary>
    EstablishBase,

    /// <summary>A rotation was opened.</summary>
    Enter,

    /// <summary>The open rotation was unwound.</summary>
    Exit
}

/// <summary>Which leg a rotation moves money into.</summary>
public enum PairRotationDirection
{
    /// <summary>Sell leg B, buy leg A (leg A's yield is abnormally high).</summary>
    IntoA,

    /// <summary>Sell leg A, buy leg B (leg B's yield is abnormally high).</summary>
    IntoB
}

/// <summary>
/// One row of the strategy's signal journal: the inputs it saw on a trading day, what it decided,
/// and why. One row is written per trading day, so the journal answers "what signal were we
/// acting on?" for any date in the run.
/// </summary>
/// <param name="Date">Trading day the row describes.</param>
/// <param name="PriceA">Close used for leg A (carried forward when the leg printed no bar).</param>
/// <param name="PriceB">Close used for leg B (carried forward when the leg printed no bar).</param>
/// <param name="SpreadBp">Yield of A minus yield of B, in basis points; null when a price was unusable.</param>
/// <param name="RollingMeanBp">Rolling mean of the spread, including this day.</param>
/// <param name="RollingDeviationBp">Rolling sample deviation of the spread, including this day.</param>
/// <param name="ZScore">Z-score of the spread; null below the minimum observation count.</param>
/// <param name="Action">What the strategy did.</param>
/// <param name="Direction">Rotation direction for <see cref="PairRotationAction.Enter"/> and <see cref="PairRotationAction.Exit"/>.</param>
/// <param name="Reason">
/// Why: the filter that blocked an entry (for example <c>deviation_too_high</c>), or the exit
/// trigger (<c>z_reverted</c>, <c>max_hold</c>, <c>stop_loss</c>). Null when nothing was signalled.
/// </param>
/// <param name="RotationNotional">Dollar size of the rotation ordered on entry.</param>
public sealed record PairRotationObservation(
    DateOnly Date,
    decimal? PriceA,
    decimal? PriceB,
    double? SpreadBp,
    double? RollingMeanBp,
    double? RollingDeviationBp,
    double? ZScore,
    PairRotationAction Action,
    PairRotationDirection? Direction = null,
    string? Reason = null,
    decimal? RotationNotional = null);
