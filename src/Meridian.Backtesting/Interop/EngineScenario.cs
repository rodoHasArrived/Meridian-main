using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;

namespace Meridian.Backtesting.Interop;

/// <summary>Instrument classes an engine scenario can describe.</summary>
public enum ScenarioInstrumentKind
{
    Equity,
    EquityOption,
    Future,
    Crypto
}

public enum ScenarioOrderSide
{
    Buy,
    Sell
}

public enum ScenarioOrderType
{
    Market,
    Limit,

    /// <summary>A stop that becomes a market order once the bar's price path reaches the stop price.</summary>
    StopMarket,

    /// <summary>A stop that becomes a limit order at <see cref="ScheduledOrder.LimitPrice"/> once triggered.</summary>
    StopLimit
}

/// <summary>
/// How long a scheduled limit or stop order works. Market orders are always
/// <see cref="GoodTilCancelled"/>: their fill bar is fixed by the market-order convention.
/// </summary>
public enum ScenarioTimeInForce
{
    /// <summary>Works until it fills or the scenario ends.</summary>
    GoodTilCancelled,

    /// <summary>
    /// Expires at the end of a trading session, as the run's declared
    /// <see cref="EngineAssumptionKeys.DayTimeInForceConvention"/> defines it. Limit and stop-market orders only.
    /// </summary>
    Day,

    /// <summary>
    /// Fills what it can on one evaluation and cancels the rest, as the run's declared
    /// <see cref="EngineAssumptionKeys.ImmediateOrCancelConvention"/> defines it. Limit orders only.
    /// </summary>
    ImmediateOrCancel
}

/// <summary>
/// The instrument a scenario trades, identified by Meridian's own identity. Engines receive the
/// ticker only as a local label; the canonical id stays with Meridian.
/// </summary>
/// <param name="Symbol">Ticker label the engines see.</param>
/// <param name="CanonicalSecurityId">Meridian Security Master id, or null for a synthetic instrument with no master record.</param>
/// <param name="Currency">Quote and settlement currency (ISO code).</param>
/// <param name="PricePrecision">Decimal places prices are quoted to.</param>
/// <param name="ContractMultiplier">Economic units per quantity unit.</param>
/// <param name="Kind">Instrument class.</param>
public sealed record ScenarioInstrument(
    string Symbol,
    string? CanonicalSecurityId,
    string Currency,
    int PricePrecision = 2,
    decimal ContractMultiplier = 1m,
    ScenarioInstrumentKind Kind = ScenarioInstrumentKind.Equity);

/// <summary>One raw-price OHLCV bar. <paramref name="CloseTimeUtc"/> is the bar's event time.</summary>
public sealed record ScenarioBar(
    DateOnly SessionDate,
    DateTimeOffset CloseTimeUtc,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume);

/// <summary>
/// An order the strategy submits when bar <paramref name="BarIndex"/> closes. Limit and stop orders
/// are good-til-cancelled unless <paramref name="TimeInForce"/> says otherwise: they work until they
/// fill or the scenario ends, and an unfilled remainder at the end is reported, never filled at a
/// substitute price.
/// </summary>
/// <param name="LimitPrice">Limit price for <see cref="ScenarioOrderType.Limit"/> and <see cref="ScenarioOrderType.StopLimit"/>.</param>
/// <param name="StopPrice">Trigger price for <see cref="ScenarioOrderType.StopMarket"/> and <see cref="ScenarioOrderType.StopLimit"/>.</param>
/// <param name="TimeInForce">
/// <see cref="ScenarioTimeInForce.Day"/> for limit and stop-market orders, <see cref="ScenarioTimeInForce.ImmediateOrCancel"/>
/// for limit orders; everything else is good-til-cancelled.
/// </param>
public sealed record ScheduledOrder(
    int BarIndex,
    ScenarioOrderSide Side,
    decimal Quantity,
    ScenarioOrderType Type = ScenarioOrderType.Market,
    decimal? LimitPrice = null,
    decimal? StopPrice = null,
    ScenarioTimeInForce TimeInForce = ScenarioTimeInForce.GoodTilCancelled);

/// <summary>
/// A self-contained, engine-neutral backtest: one instrument, raw bars, a fixed order schedule,
/// starting cash in one currency and a per-unit commission. Every engine receives exactly this,
/// so differences in their results come from the engines, not from different inputs.
/// </summary>
/// <param name="ScenarioId">Stable scenario name.</param>
/// <param name="Version">Scenario version; change it whenever the content changes.</param>
/// <param name="Instrument">The traded instrument.</param>
/// <param name="Bars">Raw-price bars in strictly increasing close-time order.</param>
/// <param name="Orders">Orders submitted at bar closes.</param>
/// <param name="StartingCash">Starting cash, in <see cref="ScenarioInstrument.Currency"/>.</param>
/// <param name="PerUnitCommission">Commission per share or contract, in the instrument currency; no minimum or maximum.</param>
/// <param name="IsSynthetic">True when the bars were generated rather than observed.</param>
/// <param name="DataProvenance">Where the bars came from: a generator name or a reconciled dataset id.</param>
public sealed record EngineScenario(
    string ScenarioId,
    string Version,
    ScenarioInstrument Instrument,
    IReadOnlyList<ScenarioBar> Bars,
    IReadOnlyList<ScheduledOrder> Orders,
    decimal StartingCash,
    decimal PerUnitCommission,
    bool IsSynthetic,
    string DataProvenance)
{
    /// <summary>Problems that make the scenario unusable by any engine; empty when it is valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ScenarioId))
            problems.Add("Scenario id is required.");
        if (string.IsNullOrWhiteSpace(Instrument.Symbol))
            problems.Add("Instrument symbol is required.");
        if (Instrument.Currency is not { Length: 3 })
            problems.Add("Instrument currency must be a three-letter code.");
        if (Instrument.ContractMultiplier <= 0)
            problems.Add("Contract multiplier must be positive.");
        if (Instrument.PricePrecision is < 0 or > 9)
            problems.Add("Price precision must be between 0 and 9.");
        if (Bars.Count == 0)
            problems.Add("At least one bar is required.");
        if (StartingCash < 0)
            problems.Add("Starting cash cannot be negative.");
        if (PerUnitCommission < 0)
            problems.Add("Commission cannot be negative.");

        for (var i = 0; i < Bars.Count; i++)
        {
            var bar = Bars[i];
            if (bar.Open <= 0 || bar.High <= 0 || bar.Low <= 0 || bar.Close <= 0)
                problems.Add($"Bar {i}: prices must be positive.");
            if (Instrument.PricePrecision is >= 0 and <= 9
                && !(OnPriceGrid(bar.Open) && OnPriceGrid(bar.High) && OnPriceGrid(bar.Low) && OnPriceGrid(bar.Close)))
                problems.Add($"Bar {i}: prices have more than {Instrument.PricePrecision} decimal places; engines would round them differently.");
            if (bar.High < Math.Max(bar.Open, bar.Close) || bar.Low > Math.Min(bar.Open, bar.Close))
                problems.Add($"Bar {i}: high and low must bound open and close.");
            if (bar.Volume < 0)
                problems.Add($"Bar {i}: volume cannot be negative.");
            if (i > 0 && bar.CloseTimeUtc <= Bars[i - 1].CloseTimeUtc)
                problems.Add($"Bar {i}: close time must be later than bar {i - 1}.");
            if (i > 0 && bar.SessionDate <= Bars[i - 1].SessionDate)
                problems.Add($"Bar {i}: one bar per session date, in order.");
        }

        // A limit buy may never fill, so only market buys count as inventory a later sell may use;
        // every sell (market or limit) is counted as if it fills. The schedule can then never sell
        // short in a cash account, whichever limit orders fill.
        var assuredPosition = 0m;
        foreach (var (order, index) in Orders.OrderBy(o => o.BarIndex).Select((o, i) => (o, i)))
        {
            if (order.BarIndex < 0 || order.BarIndex >= Bars.Count)
                problems.Add($"Order {index}: bar index {order.BarIndex} is outside the {Bars.Count} bars.");
            if (order.Quantity <= 0)
                problems.Add($"Order {index}: quantity must be positive.");
            var needsLimit = order.Type is ScenarioOrderType.Limit or ScenarioOrderType.StopLimit;
            var needsStop = order.Type is ScenarioOrderType.StopMarket or ScenarioOrderType.StopLimit;
            if (needsLimit && order.LimitPrice is not > 0)
                problems.Add($"Order {index}: a {order.Type} order needs a positive limit price.");
            if (needsLimit && order.LimitPrice is > 0 and var limit
                && Instrument.PricePrecision is >= 0 and <= 9 && !OnPriceGrid(limit))
                problems.Add($"Order {index}: limit price {CanonicalDecimal.Format(limit)} is not on the {Instrument.PricePrecision}-decimal price grid.");
            if (!needsLimit && order.LimitPrice is not null)
                problems.Add($"Order {index}: a {(order.Type == ScenarioOrderType.Market ? "market" : order.Type.ToString())} order cannot carry a limit price.");
            if (needsStop && order.StopPrice is not > 0)
                problems.Add($"Order {index}: a {order.Type} order needs a positive stop price.");
            if (needsStop && order.StopPrice is > 0 and var stop)
            {
                if (Instrument.PricePrecision is >= 0 and <= 9 && !OnPriceGrid(stop))
                    problems.Add($"Order {index}: stop price {CanonicalDecimal.Format(stop)} is not on the {Instrument.PricePrecision}-decimal price grid.");
                // A stop already through the market when submitted is a market order in disguise: brokers
                // and NautilusTrader reject it while bar engines trigger it on the next bar. Refuse it so
                // no engine's answer to an ill-formed order is mistaken for a fill rule.
                if (order.BarIndex >= 0 && order.BarIndex < Bars.Count)
                {
                    var close = Bars[order.BarIndex].Close;
                    if (order.Side == ScenarioOrderSide.Buy ? stop <= close : stop >= close)
                        problems.Add($"Order {index}: stop {CanonicalDecimal.Format(stop)} is already through the submission close {CanonicalDecimal.Format(close)}; a stop must be outside the market when submitted.");
                }
            }

            if (!needsStop && order.StopPrice is not null)
                problems.Add($"Order {index}: a {order.Type} order cannot carry a stop price.");
            if (!Enum.IsDefined(order.TimeInForce))
                problems.Add($"Order {index}: time in force {(int)order.TimeInForce} is not defined.");
            else if (order.TimeInForce == ScenarioTimeInForce.Day && order.Type is not (ScenarioOrderType.Limit or ScenarioOrderType.StopMarket))
                problems.Add($"Order {index}: a {order.Type} order cannot be a day order; day time in force is characterised for limit and stop-market orders only.");
            else if (order.TimeInForce == ScenarioTimeInForce.ImmediateOrCancel && order.Type != ScenarioOrderType.Limit)
                problems.Add($"Order {index}: a {order.Type} order cannot be immediate-or-cancel; immediate-or-cancel is characterised for limit orders only.");
            if (order.Side == ScenarioOrderSide.Buy)
            {
                if (order.Type == ScenarioOrderType.Market)
                    assuredPosition += order.Quantity;
            }
            else
            {
                assuredPosition -= order.Quantity;
            }

            if (assuredPosition < 0)
                problems.Add($"Order {index}: the schedule would sell short; scenarios model a cash account, and only market buys count as inventory.");
        }

        // Engines report fills against (bar, side, type, limit, stop). Two orders that differ only in
        // time in force would share that identity, and a fill could not be told apart from the other's.
        foreach (var clash in Orders
                     .GroupBy(o => (o.BarIndex, o.Side, o.Type, o.LimitPrice, o.StopPrice))
                     .Where(g => g.Select(o => o.TimeInForce).Distinct().Count() > 1))
        {
            problems.Add($"Orders at bar {clash.Key.BarIndex} ({clash.Key.Side}, {clash.Key.Type}) differ only in time in force; "
                + "give them different prices or bars so every fill identifies its order.");
        }

        return problems;
    }

    private bool OnPriceGrid(decimal price)
        => decimal.Round(price, Instrument.PricePrecision, MidpointRounding.ToEven) == price;

    /// <summary>
    /// True when a bar's volume could change some order's fill under a characterised liquidity
    /// convention: a market order larger than the last trade print its submission bar leaves (the
    /// only print NautilusTrader fills it against, which a flat bar can carry over from an earlier,
    /// thinner bar), or a limit or stop order larger than a quarter of a bar it could fill on. Below
    /// that, every characterised convention fills the order in full at its rule's price, so runs
    /// declare no <see cref="EngineAssumptionKeys.BarLiquidityConvention"/> and keep their earlier hashes.
    /// </summary>
    public bool HasOrdersAboveQuarterBarVolume
    {
        get
        {
            if (Bars.Count == 0 || Bars.Any(bar => bar.Volume < 0))
                return false;
            var lastPrints = BarLiquidityConventions.LastPrintSizes(Bars);
            return Orders.Any(order => order.BarIndex >= 0 && order.BarIndex < Bars.Count
                && (order.Type == ScenarioOrderType.Market
                    ? order.Quantity > lastPrints[order.BarIndex]
                    : Bars.Skip(order.BarIndex).Any(bar => order.Quantity > BarLiquidityConventions.QuarterPrintSizes(bar.Volume).Quarter)));
        }
    }

    /// <summary>True when any scheduled order is a (plain) limit order.</summary>
    public bool HasLimitOrders => Orders.Any(order => order.Type == ScenarioOrderType.Limit);

    /// <summary>True when any scheduled order is a stop-market order.</summary>
    public bool HasStopMarketOrders => Orders.Any(order => order.Type == ScenarioOrderType.StopMarket);

    /// <summary>True when any scheduled order is a stop-limit order.</summary>
    public bool HasStopLimitOrders => Orders.Any(order => order.Type == ScenarioOrderType.StopLimit);

    /// <summary>True when any scheduled order is a day order.</summary>
    public bool HasDayOrders => Orders.Any(order => order.TimeInForce == ScenarioTimeInForce.Day);

    /// <summary>True when any scheduled order is immediate-or-cancel.</summary>
    public bool HasImmediateOrCancelOrders => Orders.Any(order => order.TimeInForce == ScenarioTimeInForce.ImmediateOrCancel);

    /// <summary>
    /// SHA-256 over a canonical text rendering of every field that changes what an engine
    /// computes. Two scenarios with the same hash present engines with identical inputs.
    /// </summary>
    public string ContentHash()
    {
        var text = new StringBuilder();
        text.Append("meridian.engine-scenario/v1\n")
            .Append(ScenarioId).Append('|').Append(Version).Append('\n')
            .Append(Instrument.Symbol).Append('|').Append(Instrument.CanonicalSecurityId ?? "-").Append('|')
            .Append(Instrument.Currency.ToUpperInvariant()).Append('|').Append(Instrument.PricePrecision).Append('|')
            .Append(CanonicalDecimal.Format(Instrument.ContractMultiplier)).Append('|').Append(Instrument.Kind).Append('\n')
            .Append(CanonicalDecimal.Format(StartingCash)).Append('|').Append(CanonicalDecimal.Format(PerUnitCommission)).Append('|')
            .Append(IsSynthetic).Append('|').Append(DataProvenance).Append('\n');
        foreach (var bar in Bars)
        {
            text.Append(bar.SessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                .Append(bar.CloseTimeUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)).Append('|')
                .Append(CanonicalDecimal.Format(bar.Open)).Append('|').Append(CanonicalDecimal.Format(bar.High)).Append('|')
                .Append(CanonicalDecimal.Format(bar.Low)).Append('|').Append(CanonicalDecimal.Format(bar.Close)).Append('|')
                .Append(bar.Volume.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        foreach (var order in Orders)
        {
            text.Append(order.BarIndex.ToString(CultureInfo.InvariantCulture)).Append('|').Append(order.Side).Append('|')
                .Append(CanonicalDecimal.Format(order.Quantity)).Append('|').Append(order.Type).Append('|')
                .Append(order.LimitPrice is { } limit ? CanonicalDecimal.Format(limit) : "-")
                // Appended only when present, so scenarios without stops keep their earlier hash.
                .Append(order.StopPrice is { } stop ? "|stop " + CanonicalDecimal.Format(stop) : string.Empty)
                // Likewise only for non-default time in force, so good-til-cancelled scenarios keep their hash.
                .Append(order.TimeInForce == ScenarioTimeInForce.GoodTilCancelled ? string.Empty : "|tif " + order.TimeInForce)
                .Append('\n');
        }

        return CanonicalDecimal.Sha256(text.ToString());
    }
}

/// <summary>Culture-invariant decimal and hashing helpers shared by the interop layer.</summary>
public static class CanonicalDecimal
{
    /// <summary>Formats without trailing zeros, so 1.50 and 1.5 render identically.</summary>
    public static string Format(decimal value)
        => (value / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

    public static bool TryParse(string? text, out decimal value)
        => decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value);

    public static string Sha256(string text) => Sha256Digest.ComputeUtf8(text);
}
