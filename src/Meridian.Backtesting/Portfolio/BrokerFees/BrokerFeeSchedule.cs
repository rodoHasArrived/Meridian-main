using Meridian.Backtesting.Interop;

namespace Meridian.Backtesting.Portfolio.BrokerFees;

/// <summary>Instrument classes a broker fee schedule distinguishes.</summary>
public enum FeeInstrumentClass
{
    Equity,
    EquityOption,
    IndexOption,
    Future,
    FutureOption,
    Forex,
    Crypto,
    Cfd
}

/// <summary>Direction of the order being charged.</summary>
public enum FeeOrderSide
{
    Buy,
    Sell
}

/// <summary>
/// Everything a broker fee schedule needs to price one order. Every field is explicit so a
/// schedule never infers instrument economics, currency or position effect on its own.
/// </summary>
/// <param name="InstrumentClass">What is traded.</param>
/// <param name="Market">Market the schedule keys on, for example <c>usa</c> or <c>india</c>.</param>
/// <param name="Side">Buy or sell.</param>
/// <param name="Quantity">Absolute shares, contracts or units; must be positive.</param>
/// <param name="Price">Fill price, or the order's bounding limit price before it fills, per unit in <paramref name="QuoteCurrency"/>.</param>
/// <param name="QuoteCurrency">Currency the price is quoted in (ISO code).</param>
/// <param name="ContractMultiplier">Economic units per contract; 1 for cash equities.</param>
/// <param name="IsMakerOrder">True for a resting, non-marketable limit order; false for a taker.</param>
/// <param name="IsOpeningTrade">True when the order opens or increases a position; required by schedules that charge only to open.</param>
/// <param name="Underlying">Underlying root for index options (for example <c>SPX</c>); ignored elsewhere.</param>
/// <param name="IsMultiLeg">True for a combo (multi-leg) order.</param>
/// <param name="BaseCurrency">Base currency of a crypto or FX pair; required where a fee is charged in it.</param>
public sealed record BrokerFeeRequest(
    FeeInstrumentClass InstrumentClass,
    string Market,
    FeeOrderSide Side,
    decimal Quantity,
    decimal Price,
    string QuoteCurrency,
    decimal ContractMultiplier = 1m,
    bool IsMakerOrder = false,
    bool? IsOpeningTrade = null,
    string? Underlying = null,
    bool IsMultiLeg = false,
    string? BaseCurrency = null)
{
    /// <summary>Notional value in the quote currency: quantity × |price| × multiplier.</summary>
    public decimal TradeValue => Quantity * Math.Abs(Price) * ContractMultiplier;
}

/// <summary>A priced fee, or the reason the schedule refuses to price the request.</summary>
/// <remarks>
/// An unsupported request never becomes a zero fee: a missing schedule branch is not evidence
/// that a broker charges nothing.
/// </remarks>
public sealed record BrokerFeeOutcome(
    string ScheduleId,
    string ScheduleVersion,
    decimal? Amount,
    string? Currency,
    string? UnsupportedReason)
{
    public bool IsSupported => UnsupportedReason is null;

    public static BrokerFeeOutcome Charged(IBrokerFeeSchedule schedule, decimal amount, string currency)
        => new(schedule.Id, schedule.Version, amount, currency, null);

    public static BrokerFeeOutcome Unsupported(IBrokerFeeSchedule schedule, string reason)
        => new(schedule.Id, schedule.Version, null, null, reason);
}

/// <summary>
/// A named, versioned broker commission schedule. Implementations are pure functions of the
/// request; they hold no account state, so monthly-volume tiers are fixed at construction.
/// </summary>
public interface IBrokerFeeSchedule
{
    /// <summary>Stable identifier, for example <c>lean.interactive-brokers.fixed</c>.</summary>
    string Id { get; }

    /// <summary>Schedule version; changes whenever the rates or rules change.</summary>
    string Version { get; }

    string DisplayName { get; }

    /// <summary>Where the schedule came from (upstream file and commit for ported schedules).</summary>
    ExternalComponentDescriptor Provenance { get; }

    BrokerFeeOutcome Quote(BrokerFeeRequest request);
}

/// <summary>The broker fee schedules Meridian ships, by identifier.</summary>
public static class BrokerFeeScheduleCatalog
{
    public static IReadOnlyList<IBrokerFeeSchedule> All { get; } =
    [
        new InteractiveBrokersFixedFeeSchedule(),
        new CharlesSchwabFeeSchedule(),
        new TradeStationFeeSchedule(usResident: true),
        new TradeStationFeeSchedule(usResident: false),
        new TastytradeFeeSchedule(),
        new WebullFeeSchedule(),
        new AlpacaFeeSchedule(),
        LeanPerShareUsEquityFeeSchedule.Wolverine(),
        LeanPerShareUsEquityFeeSchedule.Axos(),
        LeanPerShareUsEquityFeeSchedule.Rbi(),
        new TdAmeritradeFeeSchedule(),
        new ExanteUsFeeSchedule(),
        new PublicCryptoFeeSchedule(),
        new BinanceSpotFeeSchedule()
    ];

    public static IBrokerFeeSchedule? Find(string id)
        => All.FirstOrDefault(schedule => string.Equals(schedule.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Adapts a broker fee schedule to the native engine's <see cref="ICommissionModel"/> for cash
/// equities in one market and currency. The native engine's commission seam carries no instrument
/// class or currency, so this adapter is deliberately limited to the case it can price faithfully
/// and throws instead of guessing when the schedule cannot price an order.
/// </summary>
public sealed class BrokerFeeScheduleCommissionModel(
    IBrokerFeeSchedule schedule,
    string market = "usa",
    string accountCurrency = "USD") : ICommissionModel
{
    public IBrokerFeeSchedule Schedule { get; } = schedule ?? throw new ArgumentNullException(nameof(schedule));

    public decimal Calculate(string symbol, long quantity, decimal fillPrice)
    {
        if (quantity == 0)
            return 0m;
        var outcome = Schedule.Quote(new BrokerFeeRequest(
            FeeInstrumentClass.Equity,
            market,
            quantity > 0 ? FeeOrderSide.Buy : FeeOrderSide.Sell,
            Math.Abs(quantity),
            fillPrice,
            accountCurrency));
        if (!outcome.IsSupported)
            throw new NotSupportedException($"Fee schedule '{Schedule.Id}' cannot price {symbol}: {outcome.UnsupportedReason}");
        if (!string.Equals(outcome.Currency, accountCurrency, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"Fee schedule '{Schedule.Id}' charges {symbol} in {outcome.Currency}, not the {accountCurrency} account currency.");
        }

        return outcome.Amount!.Value;
    }
}
