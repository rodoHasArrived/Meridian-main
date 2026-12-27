using System.Text.Json.Serialization;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// A strategy described as data rather than code: the instruments it trades, the series it
/// derives from their prices, and the rules that open and close trades on those series.
/// <see cref="ComposedStrategy"/> runs a definition; <see cref="StrategyDefinitionJson"/> reads
/// and writes it as JSON.
/// </summary>
/// <remarks>
/// <para>
/// All conditions, series, and sizes are written in one small expression language
/// (see <see cref="StrategyExpression"/>): arithmetic, comparisons, <c>&amp;&amp; || !</c>, instrument
/// fields such as <c>A.close</c>, named parameters, series names, and a closed set of functions.
/// Rolling functions (<c>mean</c>, <c>stdev</c>, <c>zscore</c>, <c>median</c>, ...) are only
/// allowed in <see cref="Series"/>, which are evaluated exactly once per trading day in the
/// order declared, so their windows always advance one observation per day.
/// </para>
/// <para>
/// Sell legs are capped at the shares held unless <see cref="AllowShort"/> is set. A trading
/// day is a day on which at least one declared instrument printed a bar.
/// </para>
/// <para>
/// Properties are settable so that a setting omitted from JSON keeps its default; a strategy
/// reads its definition once, when it is constructed, and later changes do not affect it.
/// </para>
/// </remarks>
public sealed record StrategyDefinition
{
    /// <summary>Display name of the strategy.</summary>
    public string Name { get; set; } = "";

    /// <summary>Free-text description of what the strategy is for.</summary>
    public string Description { get; set; } = "";

    /// <summary>Author-assigned version of this definition.</summary>
    public string Version { get; set; } = "1";

    /// <summary>Instruments the strategy reads and trades, each with a short alias.</summary>
    public IReadOnlyList<InstrumentDefinition> Instruments { get; set; } = [];

    /// <summary>Named numeric constants usable in any expression (thresholds, windows, rates).</summary>
    public IReadOnlyDictionary<string, double> Parameters { get; set; } = new Dictionary<string, double>();

    /// <summary>Derived daily series, evaluated in order; a series may use the ones before it.</summary>
    public IReadOnlyList<SeriesDefinition> Series { get; set; } = [];

    /// <summary>Long-held positions bought once, before any rule trades.</summary>
    public IReadOnlyList<BaseAllocation> BaseAllocations { get; set; } = [];

    /// <summary>Rules that open and close trades.</summary>
    public IReadOnlyList<TradeRule> Rules { get; set; } = [];

    /// <summary>Rules that move the portfolio to target weights.</summary>
    public IReadOnlyList<RebalanceRule> Rebalances { get; set; } = [];

    /// <summary>Conditions that stop the strategy from opening new positions.</summary>
    public IReadOnlyList<HaltRule> Halts { get; set; } = [];

    /// <summary>
    /// When true, a sell leg may sell more than is held, opening a short position that the
    /// trade's exit buys back. The account must permit short selling.
    /// </summary>
    public bool AllowShort { get; set; }

    /// <summary>How missing bars are handled.</summary>
    public DataPolicy Data { get; set; } = new();

    /// <summary>Trades that may be open at once across all rules.</summary>
    public int MaxOpenTrades { get; set; } = 1;

    /// <summary>
    /// Which evaluation rules the expressions follow: <c>builder-v1</c> or <c>aligned-v2</c>
    /// (see <see cref="StrategyExpressionSemantics"/>). Absent means <c>builder-v1</c>, so a
    /// definition written before the version existed keeps its results and its revision. The
    /// version is part of the definition's content, so its revision and research identity
    /// differ between versions and runs under one are never counted as runs of the other.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpressionSemantics { get; set; }
    // The members below are written only when used, so a definition without them keeps the
    // revision, research identity and evidence it had before they existed.

    /// <summary>Named sets of instruments that series, cross-sections and selections range over.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InstrumentGroup>? Groups { get; set; }

    /// <summary>Reusable expressions, called like functions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ExpressionComponent>? Components { get; set; }

    /// <summary>Rules that rank a group and hold its best members.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SelectionRule>? Selections { get; set; }

    /// <summary>Meaning and allowed range of parameters, by parameter name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, ParameterSpecification>? ParameterSpecifications { get; set; }

    /// <summary>Relations the parameters must satisfy together.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ParameterConstraint>? ParameterConstraints { get; set; }

    /// <summary>
    /// When true, mixing financial units (comparing a price with a share count, sizing a trade
    /// with a ratio) is an error instead of a warning, and a plain number that scales a value is
    /// taken to carry no unit of its own.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StrictUnits { get; set; }
}

/// <summary>One tradable instrument and the per-instrument constants expressions may read.</summary>
public sealed record InstrumentDefinition
{
    /// <summary>Short name used in expressions, for example <c>A</c> in <c>A.close</c>.</summary>
    public string Alias { get; set; } = "";

    /// <summary>Symbol as stored in market data, for example <c>PCG-PA</c>.</summary>
    public string Symbol { get; set; } = "";

    /// <summary>
    /// Fixed attributes of the instrument, read as <c>Alias.name</c> (for example a preferred
    /// share's annual <c>coupon</c>).
    /// </summary>
    public IReadOnlyDictionary<string, double> Constants { get; set; } = new Dictionary<string, double>();
}

/// <summary>A named daily series defined by an expression.</summary>
public sealed record SeriesDefinition
{
    /// <summary>Name other expressions refer to.</summary>
    public string Name { get; set; } = "";

    /// <summary>Expression evaluated once per trading day.</summary>
    public string Expression { get; set; } = "";

    /// <summary>Immutable economic research input instead of an expression. Missing evidence stays missing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FredEconomicSeriesBinding? EconomicInput { get; set; }

    /// <summary>
    /// Group to calculate the series for. The expression reads the instrument as <c>member</c>,
    /// and each result is read as <c>Alias.name</c>, or <c>member.name</c> in another
    /// per-member expression.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ForEach { get; set; }
}

/// <summary>A base position, as a fraction of portfolio value when it is first bought.</summary>
public sealed record BaseAllocation
{
    /// <summary>Alias of the instrument to hold.</summary>
    public string Instrument { get; set; } = "";

    /// <summary>Fraction of portfolio value to buy, between 0 and 1.</summary>
    public decimal Weight { get; set; }
}

/// <summary>Missing-data policy.</summary>
public sealed record DataPolicy
{
    /// <summary>
    /// Trading days an instrument's last prices may be carried forward when it prints no bar.
    /// Beyond this its price fields are unavailable. Volume is never carried forward.
    /// </summary>
    public int MaxStaleDays { get; set; } = 3;

    /// <summary>
    /// When an instrument exceeds <see cref="MaxStaleDays"/>, discard every rolling window so
    /// signals cold-start on fresh data instead of spanning the gap.
    /// </summary>
    public bool ResetWindowsOnGap { get; set; } = true;

    /// <summary>
    /// When true, an instrument's price fields (and yields computed from its price) are missing
    /// on a day it prints no bar, instead of repeating its last price. A series that combines
    /// instruments then only has a value on days every one of them traded, and rolling windows
    /// hold only such days. Positions are still valued at the carried price.
    /// </summary>
    public bool RequireFreshPrices { get; set; }
}

/// <summary>
/// A rule that opens one trade when its entry condition holds and no filter blocks it, and
/// closes that trade when any exit condition holds.
/// </summary>
public sealed record TradeRule
{
    /// <summary>Name recorded in the journal.</summary>
    public string Name { get; set; } = "";

    /// <summary>Condition that signals an entry.</summary>
    public string Entry { get; set; } = "";

    /// <summary>
    /// Requirements checked in order once <see cref="Entry"/> holds. The first one that is not
    /// met blocks the entry and its reason is journalled.
    /// </summary>
    public IReadOnlyList<EntryFilter> Filters { get; set; } = [];

    /// <summary>Dollar size of the trade, evaluated when it is opened.</summary>
    public string Notional { get; set; } = "";

    /// <summary>
    /// What the trade buys and sells. Sell legs are sized from <see cref="Notional"/> and, unless
    /// short selling is allowed, capped at shares held; when there are sell legs, buy legs spend
    /// what the sells are expected to raise, so a rotation is self-funding.
    /// </summary>
    public IReadOnlyList<TradeLeg> Legs { get; set; } = [];

    /// <summary>
    /// Conditions that close the trade, checked in order. They may read <c>holding_days</c>,
    /// <c>trade_return</c>, <c>peak_trade_return</c> and <c>trade_giveback</c>.
    /// </summary>
    public IReadOnlyList<ExitCondition> Exits { get; set; } = [];

    /// <summary>Additions to an open trade; each happens at most once per trade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ScaleInStage>? ScaleIns { get; set; }

    /// <summary>Partial closes of an open trade; each happens at most once per trade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ScaleOutStage>? ScaleOuts { get; set; }

    /// <summary>
    /// Trading days an entry order may work before its unfilled remainder is cancelled; zero
    /// means entry orders work until filled. Exit orders are never cancelled.
    /// </summary>
    public int EntryOrderWorkingDays { get; set; } = 3;

    /// <summary>Trading days after closing a trade before the rule may open another.</summary>
    public int CooldownDays { get; set; }

    /// <summary>
    /// When true and the rule has sell legs, buy orders are placed only as the sells fill and
    /// are sized by what those fills actually raised. A thin sell leg then limits the whole
    /// trade, instead of the buy leg filling in full out of idle cash.
    /// </summary>
    public bool BalanceLegs { get; set; }

    /// <summary>How entry orders are priced.</summary>
    public OrderStyle EntryOrder { get; set; } = new();

    /// <summary>How exit orders are priced.</summary>
    public OrderStyle ExitOrder { get; set; } = new();
}

/// <summary>How an order is priced.</summary>
public enum StrategyOrderType
{
    /// <summary>Fill at the market from the next bar.</summary>
    Market,

    /// <summary>Rest at a limit set from the signal-day close.</summary>
    Limit
}

/// <summary>Order pricing for a rule.</summary>
public sealed record OrderStyle
{
    /// <summary>Market or limit.</summary>
    public StrategyOrderType Type { get; set; }

    /// <summary>
    /// For limit orders, how far the limit sits from the signal-day close, in basis points, on
    /// the patient side: a buy rests below the close and a sell above it. Zero rests at the
    /// close; a negative value is willing to pay through it.
    /// </summary>
    public decimal LimitOffsetBps { get; set; }
}

/// <summary>
/// Moves the portfolio to target weights whenever its condition holds, no more often than its
/// interval allows.
/// </summary>
public sealed record RebalanceRule
{
    /// <summary>Name recorded in the journal.</summary>
    public string Name { get; set; } = "";

    /// <summary>Condition that permits a rebalance; <c>true</c> rebalances whenever the interval allows.</summary>
    public string When { get; set; } = "true";

    /// <summary>Minimum trading days between rebalances; zero allows one on any day the condition holds.</summary>
    public int EveryDays { get; set; }

    /// <summary>Target weights. Instruments not listed are left alone.</summary>
    public IReadOnlyList<RebalanceTarget> Targets { get; set; } = [];

    /// <summary>
    /// Smallest difference worth trading, as a fraction of portfolio value. An instrument closer
    /// than this to its target is not touched.
    /// </summary>
    public decimal Tolerance { get; set; } = 0.01m;

    /// <summary>How rebalance orders are priced.</summary>
    public OrderStyle Order { get; set; } = new();
}

/// <summary>A target weight for one instrument.</summary>
public sealed record RebalanceTarget
{
    /// <summary>Alias of the instrument.</summary>
    public string Instrument { get; set; } = "";

    /// <summary>Target position value as a fraction of portfolio value; an expression.</summary>
    public string Weight { get; set; } = "";
}

/// <summary>
/// A condition that halts the strategy: while halted it opens no trades and does not rebalance.
/// Open trades keep their own exits unless <see cref="CloseOpenTrades"/> is set.
/// </summary>
public sealed record HaltRule
{
    /// <summary>Reason recorded in the journal.</summary>
    public string Reason { get; set; } = "";

    /// <summary>Condition that triggers the halt.</summary>
    public string When { get; set; } = "";

    /// <summary>Trading days the halt lasts; zero halts for the rest of the run.</summary>
    public int ResumeAfterDays { get; set; }

    /// <summary>When true, every open trade is closed as the halt begins.</summary>
    public bool CloseOpenTrades { get; set; }
}

/// <summary>A requirement an entry must meet, with the reason journalled when it does not.</summary>
public sealed record EntryFilter
{
    /// <summary>Reason recorded when the requirement is not met.</summary>
    public string Reason { get; set; } = "";

    /// <summary>Condition that must hold for the entry to proceed.</summary>
    public string Require { get; set; } = "";
}

/// <summary>A condition that closes an open trade, with the reason journalled.</summary>
public sealed record ExitCondition
{
    /// <summary>Reason recorded when this condition closes the trade.</summary>
    public string Reason { get; set; } = "";

    /// <summary>Condition that closes the trade.</summary>
    public string When { get; set; } = "";
}

/// <summary>Direction of a trade leg.</summary>
public enum TradeLegSide
{
    /// <summary>Buy the instrument on entry; sell it on exit.</summary>
    Buy,

    /// <summary>Sell held shares of the instrument on entry; buy them back on exit.</summary>
    Sell
}

/// <summary>One instrument bought or sold by a trade.</summary>
public sealed record TradeLeg
{
    /// <summary>Alias of the instrument.</summary>
    public string Instrument { get; set; } = "";

    /// <summary>Whether the entry buys or sells it.</summary>
    public TradeLegSide Side { get; set; }

    /// <summary>Share of the trade's size given to this leg, relative to other legs on the same side.</summary>
    public decimal Weight { get; set; } = 1m;
}
