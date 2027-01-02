namespace Meridian.Contracts.Domain.Enums;

/// <summary>
/// Provider-agnostic canonical trade condition codes.
/// Maps raw provider-specific condition codes (CTA/UTP, Massive numeric, IB text)
/// to a unified set of canonical conditions for cross-provider comparison.
/// </summary>
public enum CanonicalTradeCondition : byte
{
    /// <summary>
    /// Regular trade (normal market conditions).
    /// </summary>
    Regular = 0,

    /// <summary>
    /// Form T / extended hours trade (pre-market or after-hours).
    /// </summary>
    FormT_ExtendedHours = 1,

    /// <summary>
    /// Odd lot trade as identified by the reporting market.
    /// </summary>
    OddLot = 2,

    /// <summary>
    /// Average price trade.
    /// </summary>
    AveragePrice = 3,

    /// <summary>
    /// Intermarket sweep order (ISO).
    /// </summary>
    Intermarket_Sweep = 4,

    /// <summary>
    /// Opening print.
    /// </summary>
    OpeningPrint = 5,

    /// <summary>
    /// Closing print.
    /// </summary>
    ClosingPrint = 6,

    /// <summary>
    /// Derivatively priced trade.
    /// </summary>
    DerivativelyPriced = 7,

    /// <summary>
    /// Cross trade.
    /// </summary>
    CrossTrade = 8,

    /// <summary>
    /// Stock option trade.
    /// </summary>
    StockOption = 9,

    /// <summary>
    /// Trading halt indicator.
    /// </summary>
    Halted = 10,

    /// <summary>
    /// Corrected consolidated closing price.
    /// </summary>
    CorrectedConsolidated = 11,

    /// <summary>
    /// Sold out of sequence (late report).
    /// </summary>
    SoldOutOfSequence = 12,

    /// <summary>
    /// Contingent trade.
    /// </summary>
    Contingent = 13,

    /// <summary>
    /// Acquisition trade.
    /// </summary>
    Acquisition = 14,

    /// <summary>
    /// Bunched trade.
    /// </summary>
    Bunched = 15,

    /// <summary>
    /// Cash settlement.
    /// </summary>
    Cash = 16,

    /// <summary>
    /// Next day settlement.
    /// </summary>
    NextDay = 17,

    /// <summary>
    /// Explicit seller initiation. Seller's option settlement is a different condition.
    /// </summary>
    SellerInitiated = 18,

    /// <summary>
    /// Prior reference price.
    /// </summary>
    PriorReferencePrice = 19,

    /// <summary>
    /// Market-wide circuit breaker halt (MWCB Level 1: 7% drop in S&amp;P 500).
    /// </summary>
    CircuitBreakerLevel1 = 20,

    /// <summary>
    /// Market-wide circuit breaker halt (MWCB Level 2: 13% drop in S&amp;P 500).
    /// </summary>
    CircuitBreakerLevel2 = 21,

    /// <summary>
    /// Market-wide circuit breaker halt (MWCB Level 3: 20% drop in S&amp;P 500, trading halted for remainder of day).
    /// </summary>
    CircuitBreakerLevel3 = 22,

    /// <summary>
    /// LULD (Limit Up/Limit Down) trading pause. Individual stock halted due to
    /// price moving outside its LULD band for more than 15 seconds.
    /// </summary>
    LuldPause = 23,

    /// <summary>
    /// Regulatory halt (SEC or exchange-imposed trading halt, e.g., news pending).
    /// </summary>
    RegulatoryHalt = 24,

    /// <summary>
    /// Trading resumed after halt.
    /// </summary>
    TradingResumed = 25,

    /// <summary>
    /// IPO halt (pre-opening, price discovery).
    /// </summary>
    IpoHalt = 26,

    /// <summary>Price away from the prevailing market under a price variation rule.</summary>
    PriceVariation = 27,

    /// <summary>Extended hours sale reported out of sequence.</summary>
    ExtendedHoursOutOfSequence = 28,

    /// <summary>Bunched sale reported out of sequence.</summary>
    BunchedSold = 29,

    /// <summary>Market center reopening execution.</summary>
    ReopeningPrint = 30,

    /// <summary>Seller's option settlement. This carries no aggressor information.</summary>
    SellerOption = 31,

    /// <summary>Late report of the last sale.</summary>
    SoldLast = 32,

    /// <summary>Qualified contingent trade.</summary>
    QualifiedContingent = 33,

    /// <summary>Official opening price notice. Adds no execution volume.</summary>
    OfficialOpen = 34,

    /// <summary>Official closing price notice. Adds no execution volume.</summary>
    OfficialClose = 35,

    /// <summary>Automatic execution.</summary>
    AutomaticExecution = 36,

    /// <summary>Distribution.</summary>
    Distribution = 37,

    /// <summary>Rule 127 or Rule 155 sale. The provider code may identify the specific rule.</summary>
    Rule127Or155 = 38,

    /// <summary>Yellow flag regular trade.</summary>
    YellowFlag = 39,

    /// <summary>
    /// Unknown / unmapped condition code.
    /// </summary>
    Unknown = 255
}
