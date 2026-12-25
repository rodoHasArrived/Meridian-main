namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Request to re-run a backtest once per disputed day, reading that day from another source.</summary>
/// <param name="Backtest">The backtest to repeat. Its own source restriction, if any, is ignored.</param>
/// <param name="BaseSource">The source every run reads, except on the replaced days.</param>
/// <param name="OtherSource">The source the replaced days are read from.</param>
/// <param name="PriceToleranceBasisPoints">
/// How far the two closes for an instrument and day may differ, as a fraction of their average in
/// basis points, before the day counts as disputed. The source comparison uses the same measure.
/// </param>
public sealed record StrategyBuilderDecisiveDaysRequest(
    StrategyBuilderBacktestRequest? Backtest,
    string? BaseSource,
    string? OtherSource,
    decimal PriceToleranceBasisPoints = 10m);

/// <summary>One instrument's two closes on a disputed day, where they differ by more than the tolerance.</summary>
public sealed record StrategyBuilderDisputedClose(
    string Alias, string Symbol, decimal BaseClose, decimal OtherClose, decimal DifferenceBasisPoints);

/// <summary>What changed when one disputed day was read from the other source.</summary>
/// <param name="Date">The disputed day.</param>
/// <param name="Prices">The closes that differ by more than the tolerance.</param>
/// <param name="NetPnl">Net P&amp;L with only this day replaced; null when that run failed.</param>
/// <param name="Effect">That net P&amp;L less the base run's; null, never zero, when the run failed.</param>
/// <param name="Agreement">How the run's trades and result compare with the base run's.</param>
/// <param name="NetPnlSignDiffers">True when one of the two runs made money and the other lost it.</param>
/// <param name="Error">Why the run failed, when it did.</param>
public sealed record StrategyBuilderDecisiveDay(
    DateOnly Date,
    IReadOnlyList<StrategyBuilderDisputedClose> Prices,
    decimal? NetPnl = null,
    decimal? Effect = null,
    StrategyBuilderProviderAgreement? Agreement = null,
    bool? NetPnlSignDiffers = null,
    string? Error = null);

/// <summary>
/// Which disputed days changed the simulated result. It shows which prices the result depends on.
/// It does not show which source is right.
/// </summary>
/// <remarks>
/// When every figure is known, <see cref="SumOfDayEffects"/> + <see cref="ActingTogether"/> +
/// <see cref="OutsideDisputedDays"/> equals <see cref="TotalDifference"/>.
/// </remarks>
public sealed record StrategyBuilderDecisiveDaysResponse(
    StrategyBuilderValidation Validation, decimal PriceToleranceBasisPoints = 10m, string? Error = null)
{
    public string? BaseSource { get; init; }

    public string? OtherSource { get; init; }

    /// <summary>Days on which at least one instrument's closes differ by more than the tolerance.</summary>
    public int? DisputedDays { get; init; }

    /// <summary>Days on which both sources have a close for at least one instrument.</summary>
    public int? SharedDays { get; init; }

    /// <summary>Days on which only one source has a close for at least one instrument. Never tested.</summary>
    public int? OneSidedDays { get; init; }

    /// <summary>Net P&amp;L on the base source alone.</summary>
    public decimal? BaseNetPnl { get; init; }

    /// <summary>Net P&amp;L on the other source alone.</summary>
    public decimal? OtherNetPnl { get; init; }

    /// <summary><see cref="OtherNetPnl"/> less <see cref="BaseNetPnl"/>.</summary>
    public decimal? TotalDifference { get; init; }

    /// <summary>One row per disputed day, largest effect first and unknown effects last; null when the study did not run.</summary>
    public IReadOnlyList<StrategyBuilderDecisiveDay>? Days { get; init; }

    /// <summary>What replacing every disputed day in one run did to net P&amp;L; null when that run failed.</summary>
    public decimal? AllDaysEffect { get; init; }

    /// <summary>How the run with every disputed day replaced compares with the base run; null when it failed or no day is disputed.</summary>
    public StrategyBuilderProviderAgreement? AllDaysAgreement { get; init; }

    /// <summary>The known single-day effects added up; null when every single-day run failed.</summary>
    public decimal? SumOfDayEffects { get; init; }

    /// <summary>
    /// <see cref="AllDaysEffect"/> less <see cref="SumOfDayEffects"/>: what the days do in combination.
    /// When a single-day run failed it also holds that day's own effect.
    /// </summary>
    public decimal? ActingTogether { get; init; }

    /// <summary>
    /// The difference the disputed days do not explain: differences within the tolerance, opens,
    /// highs, lows and volumes on other days, days only one source has, and warm-up bars.
    /// </summary>
    public decimal? OutsideDisputedDays { get; init; }

    /// <summary>
    /// When too many days are disputed, a tolerance that leaves few enough to test; null when no
    /// allowed tolerance does.
    /// </summary>
    public decimal? ToleranceForLimit { get; init; }

    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>Verified sealed dataset shared by every run. Null for mutable storage.</summary>
    public string? DatasetIdentity { get; init; }
}
