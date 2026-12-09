namespace Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;

/// <summary>How the ladder's reference price is taken each session.</summary>
public enum LadderReferencePrice
{
    /// <summary>The traded security's latest close.</summary>
    PriorClose,

    /// <summary>The median close over <see cref="PreferredLiquidityHarvestingParameters.ReferenceWindowSessions"/>.</summary>
    RollingMedian,

    /// <summary>
    /// The price at which the traded security yields
    /// <see cref="PreferredLiquidityHarvestingParameters.RequiredYield"/> on
    /// <see cref="PreferredLiquidityHarvestingParameters.AnnualDividendPerShare"/>.
    /// </summary>
    RequiredYield,

    /// <summary>
    /// <c>D_A / (y_B + Δŷ)</c>: the reference security's current yield plus the historical mean
    /// yield spread of the traded security over it. Unavailable while the reference is stale.
    /// </summary>
    RelativeValue
}

/// <summary>
/// Parameters for <see cref="PreferredLiquidityHarvestingStrategy"/>. Defaults describe one
/// $10,000 strategy in PCG-PA: a $3,000 core position, a $3,000 trading ladder of four resting
/// limit buys, and a $4,000 protected cash reserve, with exits at a 2% return net of 0.25% costs
/// on each side.
/// </summary>
public sealed record PreferredLiquidityHarvestingParameters
{
    /// <summary>The preferred share the strategy holds and trades.</summary>
    public string TradedSymbol { get; init; } = "PCG-PA";

    /// <summary>
    /// A related preferred used only as a valuation reference by
    /// <see cref="LadderReferencePrice.RelativeValue"/>. It is never traded.
    /// </summary>
    public string? ReferenceSymbol { get; init; } = "PCG-PB";

    /// <summary>Account the strategy trades; <c>null</c> uses the run's default brokerage account.</summary>
    public string? AccountId { get; init; }

    /// <summary>Acquisition cost, including fees, the core position may use.</summary>
    public decimal CoreBudget { get; init; } = 3_000m;

    /// <summary>
    /// Acquisition cost, including fees, of open trading lots plus working ladder buys. A lower
    /// market value of held lots does not free budget; only an exit does.
    /// </summary>
    public decimal TradingBudget { get; init; } = 3_000m;

    /// <summary>Settled cash no order may use.</summary>
    public decimal ProtectedReserve { get; init; } = 4_000m;

    /// <summary>Number of ladder rungs.</summary>
    public int RungCount { get; init; } = 4;

    /// <summary>Budget each rung's buy is sized to, including fees.</summary>
    public decimal RungNotional { get; init; } = 750m;

    /// <summary>Distance of the first rung below the reference price, in basis points.</summary>
    public decimal FirstRungOffsetBps { get; init; } = 100m;

    /// <summary>Additional distance of each later rung, in basis points.</summary>
    public decimal RungSpacingBps { get; init; } = 100m;

    /// <summary>
    /// Extra distance, in basis points, added to every new rung for each trading lot already
    /// held, so the ladder buys lower as inventory builds.
    /// </summary>
    public decimal InventoryStepUpBps { get; init; } = 50m;

    /// <summary>Most trading shares held and working together; 0 means no share limit.</summary>
    public long MaxTradingShares { get; init; }

    /// <summary>How the reference price is taken.</summary>
    public LadderReferencePrice ReferencePrice { get; init; } = LadderReferencePrice.PriorClose;

    /// <summary>Sessions in the rolling-median reference; the ladder waits until it is full.</summary>
    public int ReferenceWindowSessions { get; init; } = 20;

    /// <summary>
    /// Governed forward annual dividend per share of the traded security used by the yield
    /// methods. It is an assumption, not trailing payments, so catch-up arrears never enter it.
    /// </summary>
    public decimal AnnualDividendPerShare { get; init; } = 1.50m;

    /// <summary>Governed forward annual dividend per share of the reference security.</summary>
    public decimal ReferenceAnnualDividendPerShare { get; init; } = 1.375m;

    /// <summary>Target current yield for <see cref="LadderReferencePrice.RequiredYield"/>.</summary>
    public decimal RequiredYield { get; init; } = 0.075m;

    /// <summary>Synchronized sessions in the yield-spread window of the relative-value method.</summary>
    public int RelativeValueWindowSessions { get; init; } = 30;

    /// <summary>Spread observations required before the relative-value method produces a price.</summary>
    public int RelativeValueMinimumObservations { get; init; } = 10;

    /// <summary>Weekdays without a reference close after which the reference is stale.</summary>
    public int MaxReferenceStaleDays { get; init; } = 3;

    /// <summary>
    /// When true the ladder anchor is the lower of the valuation price and the last close, so a
    /// valuation above the market never bids above it.
    /// </summary>
    public bool AnchorAtOrBelowMarket { get; init; } = true;

    /// <summary>
    /// Fraction by which each new rung's notional shrinks per trading lot already held;
    /// 0 keeps every rung at <see cref="RungNotional"/>.
    /// </summary>
    public decimal InventorySizeStepDown { get; init; }

    /// <summary>Exit target as a return on the lot's acquisition cost, net of costs on both sides.</summary>
    public decimal ExitTargetNetReturn { get; init; } = 0.02m;

    /// <summary>
    /// Execution cost on each side as a fraction of notional. Used to size orders, commit cash
    /// and price exits; run the backtest with a matching commission model.
    /// </summary>
    public decimal CostRate { get; init; } = 0.0025m;

    /// <summary>Price increment; buy limits round down and exit limits round up to it.</summary>
    public decimal TickSize { get; init; } = 0.01m;

    /// <summary>Sessions an unfilled rung works before it is cancelled and placed again at a new price.</summary>
    public int RepriceAfterSessions { get; init; } = 5;

    /// <summary>Sessions after a rung's lot exits before the rung is placed again.</summary>
    public int ReplenishCooldownSessions { get; init; } = 1;

    /// <summary>Sessions a trading lot may be held before a review is recorded for it.</summary>
    public int LotAgingReviewSessions { get; init; } = 60;

    /// <summary>Weekdays without a bar after which the price is stale and buying pauses.</summary>
    public int MaxStalePriceDays { get; init; } = 3;

    /// <summary>Account equity decline from its high-water mark that pauses buying.</summary>
    public decimal DrawdownPauseFraction { get; init; } = 0.10m;

    /// <summary>Close-to-close decline over five sessions that pauses buying.</summary>
    public decimal FiveSessionDeclinePause { get; init; } = 0.05m;

    /// <summary>Close-to-close decline over twenty sessions that pauses buying.</summary>
    public decimal TwentySessionDeclinePause { get; init; } = 0.10m;

    /// <summary>Throws when the parameters cannot describe a runnable strategy.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(TradedSymbol);
        if (ReferenceSymbol is not null && ReferenceSymbol.Trim().Equals(TradedSymbol.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The reference security must differ from the traded security.", nameof(ReferenceSymbol));

        ArgumentOutOfRangeException.ThrowIfNegative(CoreBudget);
        ArgumentOutOfRangeException.ThrowIfNegative(TradingBudget);
        ArgumentOutOfRangeException.ThrowIfNegative(ProtectedReserve);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RungCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RungNotional);
        ArgumentOutOfRangeException.ThrowIfNegative(FirstRungOffsetBps);
        ArgumentOutOfRangeException.ThrowIfNegative(RungSpacingBps);
        ArgumentOutOfRangeException.ThrowIfNegative(InventoryStepUpBps);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxTradingShares);
        if (!Enum.IsDefined(ReferencePrice))
            throw new ArgumentOutOfRangeException(nameof(ReferencePrice));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ReferenceWindowSessions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ExitTargetNetReturn);
        ArgumentOutOfRangeException.ThrowIfNegative(CostRate);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(CostRate, 0.5m);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(TickSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RepriceAfterSessions);
        ArgumentOutOfRangeException.ThrowIfNegative(ReplenishCooldownSessions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(LotAgingReviewSessions);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxStalePriceDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(DrawdownPauseFraction);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(FiveSessionDeclinePause);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(TwentySessionDeclinePause);
        ArgumentOutOfRangeException.ThrowIfNegative(InventorySizeStepDown);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(InventorySizeStepDown, 1m);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxReferenceStaleDays);
        if (ReferencePrice is LadderReferencePrice.RequiredYield or LadderReferencePrice.RelativeValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(AnnualDividendPerShare);
            if (ReferencePrice == LadderReferencePrice.RequiredYield)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RequiredYield);
        }

        if (ReferencePrice == LadderReferencePrice.RelativeValue)
        {
            if (string.IsNullOrWhiteSpace(ReferenceSymbol))
                throw new ArgumentException("The relative-value method needs a reference security.", nameof(ReferenceSymbol));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ReferenceAnnualDividendPerShare);
            ArgumentOutOfRangeException.ThrowIfLessThan(RelativeValueMinimumObservations, 2);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(RelativeValueMinimumObservations, RelativeValueWindowSessions);
        }

        if (FirstRungOffsetBps + (RungCount - 1) * RungSpacingBps >= 10_000m)
            throw new ArgumentOutOfRangeException(nameof(RungSpacingBps), "The lowest rung must stay above a zero price.");
    }

    /// <summary>
    /// Account rules this strategy is designed for: no margin, no shorting, specific-lot exits
    /// that must find their lot, T+1 settlement, and buys from settled cash only.
    /// </summary>
    public static FinancialAccountRules RequiredAccountRules() =>
        new(AllowMargin: false, AllowShortSelling: false, LotSelection: LotSelectionMethod.SpecificId)
        {
            RequireNominatedLot = true,
            SettlementDays = 1,
            BuysRequireSettledCash = true
        };
}
