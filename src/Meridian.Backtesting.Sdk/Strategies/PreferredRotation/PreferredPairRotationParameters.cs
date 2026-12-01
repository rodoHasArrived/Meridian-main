namespace Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

/// <summary>
/// Parameters for <see cref="PreferredPairRotationStrategy"/>. Defaults reproduce the
/// PCG-PA / PCG-PB rotation rules: a 30-trading-day yield-spread z-score, entry beyond ±2.0,
/// exit inside ±0.5, a 15-trading-day time stop, a −2.5% pair stop, and rotation size capped by
/// the thinner leg's median dollar volume.
/// </summary>
public sealed record PreferredPairRotationParameters
{
    /// <summary>First leg. A positive z-score means this leg's yield is abnormally high.</summary>
    public string SymbolA { get; init; } = "PCG-PA";

    /// <summary>Second leg.</summary>
    public string SymbolB { get; init; } = "PCG-PB";

    /// <summary>Annual cash coupon per share of <see cref="SymbolA"/> (6.0% of $25 par = $1.50).</summary>
    public decimal AnnualCouponA { get; init; } = 1.50m;

    /// <summary>Annual cash coupon per share of <see cref="SymbolB"/> (5.5% of $25 par = $1.375).</summary>
    public decimal AnnualCouponB { get; init; } = 1.375m;

    /// <summary>Rolling window for the spread mean and deviation, in trading days.</summary>
    public int WindowDays { get; init; } = 30;

    /// <summary>Observations required before a z-score is reported at all.</summary>
    public int MinimumObservations { get; init; } = 10;

    /// <summary>Enter a rotation when |z| exceeds this.</summary>
    public double EntryZ { get; init; } = 2.0;

    /// <summary>Unwind a rotation when |z| falls below this.</summary>
    public double ExitZ { get; init; } = 0.5;

    /// <summary>Spread deviation floor in basis points; below it the data is treated as stale.</summary>
    public double MinSpreadDeviationBp { get; init; } = 15;

    /// <summary>Spread deviation ceiling in basis points; above it the pair relationship is treated as broken.</summary>
    public double MaxSpreadDeviationBp { get; init; } = 80;

    /// <summary>Unwind a rotation after this many trading days regardless of the z-score.</summary>
    public int MaxHoldTradingDays { get; init; } = 15;

    /// <summary>Unwind when the rotation underperforms not rotating by this fraction of its notional.</summary>
    public decimal StopLossFraction { get; init; } = 0.025m;

    /// <summary>
    /// Trading days a leg's last close may be carried forward when it prints no bar. Beyond this
    /// the window is discarded and the strategy cold-starts.
    /// </summary>
    public int MaxStalePriceDays { get; init; } = 3;

    /// <summary>Fraction of median daily dollar volume a rotation may consume per day.</summary>
    public decimal ParticipationRate { get; init; } = 0.10m;

    /// <summary>Days a rotation is expected to take to fill; scales the capacity ceiling.</summary>
    public int TargetFillDays { get; init; } = 3;

    /// <summary>Trading days of dollar volume behind the median that sets the capacity ceiling.</summary>
    public int LiquidityLookbackDays { get; init; } = 20;

    /// <summary>
    /// Trading days an entry order may work before its unfilled remainder is cancelled, leaving
    /// the rotation at whatever size filled. Unwind orders are never cancelled.
    /// </summary>
    public int EntryOrderWorkingDays { get; init; } = 3;

    /// <summary>Fraction of starting portfolio value bought as the long-held base position.</summary>
    public decimal BaseInvestedFraction { get; init; } = 0.95m;

    /// <summary>Share of the base position allocated to <see cref="SymbolA"/>; the rest goes to <see cref="SymbolB"/>.</summary>
    public decimal BaseWeightA { get; init; } = 0.5m;

    /// <summary>Throws when the parameters cannot describe a runnable strategy.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(SymbolA);
        ArgumentException.ThrowIfNullOrWhiteSpace(SymbolB);
        if (SymbolA.Trim().Equals(SymbolB.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The two legs must be different symbols.", nameof(SymbolB));

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(AnnualCouponA);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(AnnualCouponB);
        ArgumentOutOfRangeException.ThrowIfLessThan(WindowDays, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(MinimumObservations, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinimumObservations, WindowDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(EntryZ);
        ArgumentOutOfRangeException.ThrowIfNegative(ExitZ);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ExitZ, EntryZ);
        ArgumentOutOfRangeException.ThrowIfNegative(MinSpreadDeviationBp);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxSpreadDeviationBp, MinSpreadDeviationBp);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxHoldTradingDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(StopLossFraction);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxStalePriceDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ParticipationRate);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ParticipationRate, 1m);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(TargetFillDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(LiquidityLookbackDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(EntryOrderWorkingDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(BaseInvestedFraction);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BaseInvestedFraction, 1m);
        ArgumentOutOfRangeException.ThrowIfNegative(BaseWeightA);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BaseWeightA, 1m);
    }
}
