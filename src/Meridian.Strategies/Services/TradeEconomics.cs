using Meridian.Backtesting.Sdk;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Strategies.Services;

/// <summary>Where a <see cref="TradeEconomics"/> row was read from.</summary>
public static class TradeEconomicsSources
{
    /// <summary>A simulated backtest fill.</summary>
    public const string Backtest = "backtest";

    /// <summary>A paper or live run's own retained fill, which carries commission only.</summary>
    public const string RunFill = "run-fill";

    /// <summary>A fill report retained in the execution journal.</summary>
    public const string ExecutionJournal = "execution-journal";

    /// <summary>A fill the ledger posting consumer books.</summary>
    public const string LedgerPosting = "ledger-posting";
}

/// <summary>How a source books modelled slippage.</summary>
public static class TradeEconomicsSlippageTreatments
{
    /// <summary>
    /// Modelled slippage moved the fill price and no separate cash was charged (backtest). The
    /// amount and the price before it are not retained.
    /// </summary>
    public const string InPrice = "in-price";

    /// <summary>Slippage was charged as separate cash; the fill price excludes it (paper, ledger posting).</summary>
    public const string ExplicitCash = "explicit-cash";

    /// <summary>The source states no slippage either way.</summary>
    public const string NotReported = "not-reported";
}

/// <summary>
/// One fill's economics in a form every booking can be read into. The backtest moves the fill price
/// by its modelled slippage and charges commission alone; the paper book keeps the fill price
/// inside the observed market and charges commission, fees and slippage as cash. This projection
/// changes neither booking. It records what each source states and leaves null whatever the source
/// does not state, so a comparison can say what it could not see instead of assuming zero.
/// </summary>
/// <param name="Quantity">Always positive; <paramref name="Side"/> gives the direction.</param>
/// <param name="Multiplier">Money per unit of quantity per unit of price (1 for cash equities, 0.01 for face value at percent of par).</param>
/// <param name="FillPrice">The price the source booked.</param>
/// <param name="ReferencePrice">The price before modelled slippage, or null when the source does not retain it.</param>
/// <param name="SlippageCost">
/// Modelled slippage in money, positive as a cost, whether in the price or as cash. Null when not
/// retained: a backtest leaves its amount inside the fill price.
/// </param>
/// <param name="SlippageTreatment">One of <see cref="TradeEconomicsSlippageTreatments"/>.</param>
/// <param name="Commission">Null when the source did not report it.</param>
/// <param name="Fees">Null when the source did not report them.</param>
/// <param name="OrderKey">Groups the partial fills of one order; null treats the row as its own order.</param>
public sealed record TradeEconomics(
    string Source, string Symbol, OrderSide Side, decimal Quantity, decimal Multiplier, DateTimeOffset At,
    decimal FillPrice, decimal? ReferencePrice, decimal? SlippageCost, string SlippageTreatment,
    decimal? Commission, decimal? Fees, string? OrderKey = null)
{
    /// <summary>False when the book moved no notional for this fill (variation margin), so its net cash is not read here.</summary>
    public bool SettlesPrincipal { get; init; } = true;

    /// <summary>
    /// False when the source does not state the money multiplier it booked at, so
    /// <see cref="Multiplier"/> is a stand-in rather than the source's own figure.
    /// </summary>
    public bool MultiplierKnown { get; init; } = true;

    /// <summary>The settlement currency the source states, or null when it states none.</summary>
    public string? Currency { get; init; }

    /// <summary>
    /// Bond accrued interest that changed hands on this fill, always nonnegative: paid on a purchase,
    /// received on a sale. Zero when none did; null when the source does not state whether it did.
    /// </summary>
    public decimal? AccruedInterest { get; init; } = 0m;

    public bool IsBuy => Side == OrderSide.Buy;

    /// <summary>Traded value, always positive.</summary>
    public decimal Principal => Quantity * FillPrice * Multiplier;

    /// <summary>Slippage charged as cash: zero when it is in the price, null when not reported.</summary>
    public decimal? ExplicitSlippage => SlippageTreatment switch
    {
        TradeEconomicsSlippageTreatments.ExplicitCash => SlippageCost,
        TradeEconomicsSlippageTreatments.InPrice => 0m,
        _ => null
    };

    /// <summary>Signed cash the fill moved after every charge, positive as an inflow; null when any part is unknown.</summary>
    public decimal? NetCash => !SettlesPrincipal || !MultiplierKnown || Commission is not { } commission || Fees is not { } fees
        || ExplicitSlippage is not { } slippage || AccruedInterest is not { } accrued
        ? null
        : (IsBuy ? -1m : 1m) * (Principal + accrued) - commission - fees - slippage;

    /// <summary>The parts of this row the source did not state.</summary>
    public IReadOnlyList<string> UnknownComponents
    {
        get
        {
            var unknown = new List<string>(6);
            if (!MultiplierKnown)
                unknown.Add("multiplier");
            if (Commission is null)
                unknown.Add("commission");
            if (Fees is null)
                unknown.Add("fees");
            if (ExplicitSlippage is null)
                unknown.Add("slippage");
            if (AccruedInterest is null)
                unknown.Add("accrued interest");
            if (!SettlesPrincipal)
                unknown.Add("cash");
            return unknown;
        }
    }

    /// <summary>
    /// A simulated fill. Its fill price includes the modelled slippage and nothing records the price
    /// before it, so <see cref="ReferencePrice"/> and <see cref="SlippageCost"/> stay null. The engine
    /// charges no fees beyond commission and settles bonds clean, so fees and accrued interest are zero.
    /// </summary>
    /// <param name="multiplier">
    /// The money the backtest booked per unit of quantity per unit of price: 1, or 0.01 for face value
    /// quoted as a percentage of par. A backtest fill does not carry it; the caller reads it from the
    /// run's lot conventions and marks it unknown with <see cref="MultiplierKnown"/> when it cannot.
    /// </param>
    public static TradeEconomics FromBacktestFill(FillEvent fill, decimal multiplier = 1m)
    {
        ArgumentNullException.ThrowIfNull(fill);
        return new(TradeEconomicsSources.Backtest, fill.Symbol, fill.FilledQuantity >= 0 ? OrderSide.Buy : OrderSide.Sell,
            Math.Abs((decimal)fill.FilledQuantity), PositiveOrOne(multiplier), fill.FilledAt, fill.FillPrice,
            ReferencePrice: null, SlippageCost: null, TradeEconomicsSlippageTreatments.InPrice,
            fill.Commission, Fees: 0m, KeyOf(fill));
    }

    /// <summary>
    /// A paper or live run's own fill. It keeps the commission the report gave and no fees or
    /// slippage, so both are unknown here; the execution journal holds them. Its multiplier is read
    /// from the principal it retained, and is unknown without one; a face-value fill does not state
    /// whether accrued interest changed hands.
    /// </summary>
    public static TradeEconomics FromRunFill(FillEvent fill)
    {
        ArgumentNullException.ThrowIfNull(fill);
        var quantity = Math.Abs((decimal)fill.FilledQuantity);
        var stated = fill.ObservedCosts is { Principal: > 0m } && quantity > 0m && fill.FillPrice > 0m;
        var multiplier = stated ? fill.ObservedCosts!.Principal / (quantity * fill.FillPrice) : 1m;
        return new(TradeEconomicsSources.RunFill, fill.Symbol, fill.FilledQuantity >= 0 ? OrderSide.Buy : OrderSide.Sell,
            quantity, multiplier, fill.FilledAt, fill.FillPrice, ReferencePrice: null, SlippageCost: null,
            TradeEconomicsSlippageTreatments.NotReported,
            fill.ObservedCosts is { CommissionReported: false } ? null : fill.Commission, Fees: null, KeyOf(fill))
        {
            MultiplierKnown = stated,
            AccruedInterest = multiplier == FaceValueFactor ? null : 0m
        };
    }

    /// <summary>
    /// A fill report retained in the execution journal. A reported slippage charge is cash beside a
    /// fill price that excludes it, so the fill price is the reference price.
    /// </summary>
    public static TradeEconomics FromJournalFill(JournalRunFill fill)
    {
        ArgumentNullException.ThrowIfNull(fill);
        var reported = fill.SlippageCost is >= 0m;
        return new(TradeEconomicsSources.ExecutionJournal, fill.Symbol, fill.Side, Math.Abs(fill.Quantity),
            PositiveOrOne(fill.ValueFactor), fill.FilledAt, fill.Price,
            reported ? fill.Price : null, reported ? fill.SlippageCost : null,
            reported ? TradeEconomicsSlippageTreatments.ExplicitCash : TradeEconomicsSlippageTreatments.NotReported,
            fill.Commission, fill.Fees, fill.OrderId)
        {
            SettlesPrincipal = !fill.SettlesVariationMargin,
            MultiplierKnown = fill.MultiplierKnown,
            Currency = fill.Currency,
            AccruedInterest = fill.AccruedInterestPer100 is > 0m ? null : 0m
        };
    }

    /// <summary>
    /// A fill as the ledger posting consumer books it: commission, fees and slippage are posted as
    /// charges beside the fill price, and bond accrued interest as cash beside the clean consideration.
    /// Without accounting evidence the fees and slippage are unknown, and so is the accrued interest
    /// of a face-value fill. <see cref="TradeExecutedEvent.Fees"/> is not read: the consumer posts the
    /// evidence's charges, and that list repeats the synthetic fees and slippage for another posting path.
    /// </summary>
    public static TradeEconomics FromLedgerPosting(TradeExecutedEvent posted)
    {
        ArgumentNullException.ThrowIfNull(posted);
        var evidence = posted.AccountingEvidence;
        var multiplier = posted.UsesFaceValuePercentageOfPar ? FaceValueFactor : ContractSizing.MultiplierOrOne(posted.ContractMultiplier);
        return new(TradeEconomicsSources.LedgerPosting, posted.Symbol, posted.Side, Math.Abs(posted.FilledQuantity), multiplier,
            posted.OccurredAt, posted.FillPrice,
            evidence is null ? null : posted.FillPrice, evidence?.SlippageCost,
            evidence is null ? TradeEconomicsSlippageTreatments.NotReported : TradeEconomicsSlippageTreatments.ExplicitCash,
            posted.Commission, evidence?.Fees, posted.OrderId)
        {
            SettlesPrincipal = !(posted.SettlesVariationMargin || evidence?.SettlesVariationMargin == true),
            Currency = posted.SettlementCurrency,
            AccruedInterest = evidence?.AccruedInterest ?? (posted.UsesFaceValuePercentageOfPar ? null : 0m)
        };
    }

    /// <summary>
    /// The partial fills of one order read as one: prices at their quantity-weighted average, charges
    /// summed, and any part unknown on one fill unknown on the whole.
    /// </summary>
    public static TradeEconomics Combine(IReadOnlyList<TradeEconomics> fills)
    {
        ArgumentNullException.ThrowIfNull(fills);
        if (fills.Count == 0)
            throw new ArgumentException("At least one fill is required.", nameof(fills));
        if (fills.Count == 1)
            return fills[0];
        var first = fills[0];
        var quantity = fills.Sum(fill => fill.Quantity);
        var treatment = fills.All(fill => fill.SlippageTreatment == first.SlippageTreatment)
            ? first.SlippageTreatment : TradeEconomicsSlippageTreatments.NotReported;
        return first with
        {
            Quantity = quantity,
            At = fills.Min(fill => fill.At),
            FillPrice = quantity == 0m ? first.FillPrice : fills.Sum(fill => fill.Quantity * fill.FillPrice) / quantity,
            ReferencePrice = quantity > 0m && fills.All(fill => fill.ReferencePrice.HasValue)
                ? fills.Sum(fill => fill.Quantity * fill.ReferencePrice!.Value) / quantity : null,
            SlippageCost = treatment == TradeEconomicsSlippageTreatments.NotReported ? null : Sum(fills, fill => fill.SlippageCost),
            SlippageTreatment = treatment,
            Commission = Sum(fills, fill => fill.Commission),
            Fees = Sum(fills, fill => fill.Fees),
            AccruedInterest = Sum(fills, fill => fill.AccruedInterest),
            SettlesPrincipal = fills.All(fill => fill.SettlesPrincipal),
            // Fills of one order booked at different scales or in different currencies cannot be read as one.
            MultiplierKnown = fills.All(fill => fill.MultiplierKnown && fill.Multiplier == first.Multiplier),
            Currency = fills.All(fill => fill.Currency == first.Currency) ? first.Currency : null
        };
    }

    private static decimal? Sum(IReadOnlyList<TradeEconomics> fills, Func<TradeEconomics, decimal?> part) =>
        fills.All(fill => part(fill).HasValue) ? fills.Sum(fill => part(fill)!.Value) : null;

    /// <summary>Money per unit of face per point of a price quoted as a percentage of par.</summary>
    public const decimal FaceValueFactor = 0.01m;

    private static decimal PositiveOrOne(decimal multiplier) => multiplier > 0m ? multiplier : 1m;

    private static string KeyOf(FillEvent fill) => (fill.OrderId == Guid.Empty ? fill.FillId : fill.OrderId).ToString("N");
}
