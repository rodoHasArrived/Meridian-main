using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;

namespace Meridian.ProviderSdk;

/// <summary>Economic meaning of an observation, independent of its transport encoding.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistoricalMeasurement>))]
public enum HistoricalMeasurement : byte
{
    Unknown, Bid, Ask, BidAsk, Midpoint, LastYield, BidYield, AskYield, BidAskYield,
    HistoricalVolatility, OptionImpliedVolatility, BorrowFeeRate, AggregateTrades, TradingSchedule
}

/// <summary>Non-price units retain the provider's scale. No percentage or annualization conversion is implied.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistoricalMeasurementUnit>))]
public enum HistoricalMeasurementUnit : byte
{
    QuoteCurrency, NativeYield, NativeVolatility, NativeFeeRate, Session
}

/// <summary>One supported request route. Entitlement and availability require runtime evidence.</summary>
public sealed record HistoricalMeasurementCapability(
    HistoricalMeasurement Measurement, string ProviderField, HistoricalMeasurementUnit Unit,
    IReadOnlyList<string> SecurityTypes, bool SupportsIntraday);

/// <summary>CorporateBond is a caller assertion about the identified contract, never inferred from BOND alone.</summary>
public sealed record HistoricalMeasurementRequest(Meridian.Contracts.Configuration.SymbolConfig Instrument,
    HistoricalMeasurement Measurement, bool RegularHours = false, bool CorporateBond = false);

/// <summary>Daily dates are session labels, never assertions of an executable price at midnight.</summary>
public sealed record HistoricalObservationContext(
    string Symbol, string SecurityType, int? ContractId, string Exchange, string Currency,
    HistoricalMeasurement Measurement, HistoricalMeasurementUnit Unit, string BarSize,
    bool RegularHours, DateOnly? SessionDate, ProviderDataProvenance Provenance);

/// <summary>Provider-reported range in the unit indicated by the observation.</summary>
public sealed record HistoricalRange(decimal Open, decimal High, decimal Low, decimal Close);

/// <summary>Typed history stays outside the historical price-bar ingestion and execution paths.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "observationType")]
[JsonDerivedType(typeof(HistoricalQuoteRange), "quote")]
[JsonDerivedType(typeof(HistoricalTwoSidedRange), "two-sided")]
[JsonDerivedType(typeof(HistoricalBondYield), "yield")]
[JsonDerivedType(typeof(HistoricalVolatility), "volatility")]
[JsonDerivedType(typeof(HistoricalBorrowFee), "borrow-fee")]
[JsonDerivedType(typeof(HistoricalAggregateTrades), "aggregate-trades")]
[JsonDerivedType(typeof(HistoricalTradingSession), "session")]
public abstract record HistoricalObservation(HistoricalObservationContext Context)
{
    public VolumeAvailability VolumeStatus => this is HistoricalAggregateTrades
        ? VolumeAvailability.Available : VolumeAvailability.NotApplicable;

    public decimal? TradedQuantity => (this as HistoricalAggregateTrades)?.Quantity;
}

public sealed record HistoricalQuoteRange(HistoricalObservationContext Context, HistoricalRange Quote)
    : HistoricalObservation(Context);

/// <summary>For combined sides, the opening and closing slots are time averages, not first and last.</summary>
public sealed record HistoricalTwoSidedRange(HistoricalObservationContext Context, decimal AverageBid,
    decimal MaximumAsk, decimal MinimumBid, decimal AverageAsk) : HistoricalObservation(Context);

public sealed record HistoricalBondYield(HistoricalObservationContext Context, HistoricalRange Yield)
    : HistoricalObservation(Context);

public sealed record HistoricalVolatility(HistoricalObservationContext Context, HistoricalRange Volatility)
    : HistoricalObservation(Context);

public sealed record HistoricalBorrowFee(HistoricalObservationContext Context, HistoricalRange FeeRate)
    : HistoricalObservation(Context);

public sealed record HistoricalAggregateTrades(HistoricalObservationContext Context, HistoricalRange Prices,
    decimal Quantity) : HistoricalObservation(Context);

public sealed record HistoricalTradingSession(HistoricalObservationContext Context, DateTimeOffset Start,
    DateTimeOffset End, string TimeZone) : HistoricalObservation(Context);
