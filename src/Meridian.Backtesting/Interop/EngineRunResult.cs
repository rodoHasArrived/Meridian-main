using System.Globalization;
using System.Text;

namespace Meridian.Backtesting.Interop;

/// <summary>Terminal state of one engine run.</summary>
public enum EngineRunStatus
{
    /// <summary>The engine ran the scenario and returned results.</summary>
    Completed,

    /// <summary>The engine cannot run this scenario faithfully; see <see cref="EngineRunResult.Unsupported"/>.</summary>
    Rejected,

    /// <summary>The engine is not installed, not reachable, or not a supported version.</summary>
    Unavailable,

    /// <summary>The engine started but failed, or returned output Meridian could not accept.</summary>
    Failed,

    /// <summary>The engine did not finish within the configured time limit and was stopped.</summary>
    TimedOut
}

/// <summary>Which engine produced a result, at which version, through which adapter.</summary>
public sealed record EngineIdentity(string ComponentId, string? EngineVersion, string? AdapterVersion)
{
    public override string ToString()
        => $"{ComponentId}@{EngineVersion ?? "unknown"}" + (AdapterVersion is null ? string.Empty : $" (adapter {AdapterVersion})");
}

/// <summary>
/// One fill as an engine reported it. Values are the engine's own; Meridian does not correct them.
/// </summary>
/// <param name="SubmittedBarIndex">Bar whose close triggered the order submission.</param>
/// <param name="Side">Buy or sell.</param>
/// <param name="Quantity">Absolute filled quantity.</param>
/// <param name="Price">Fill price per unit.</param>
/// <param name="Fee">Commission charged on this fill.</param>
/// <param name="FeeCurrency">Currency the commission was charged in.</param>
/// <param name="EventTimeUtc">When the engine says the fill happened.</param>
/// <param name="EngineFillId">The engine's own fill or trade id; used only to detect duplicates.</param>
/// <param name="OrderType">Type of the scheduled order the fill belongs to.</param>
/// <param name="LimitPrice">The scheduled order's limit price, for limit and stop-limit orders; identifies which order filled.</param>
/// <param name="StopPrice">The scheduled order's stop price, for stop orders; identifies which order filled.</param>
/// <param name="TimeInForce">The scheduled order's time in force.</param>
public sealed record NormalizedFill(
    int SubmittedBarIndex,
    ScenarioOrderSide Side,
    decimal Quantity,
    decimal Price,
    decimal Fee,
    string FeeCurrency,
    DateTimeOffset? EventTimeUtc,
    string EngineFillId,
    ScenarioOrderType OrderType = ScenarioOrderType.Market,
    decimal? LimitPrice = null,
    decimal? StopPrice = null,
    ScenarioTimeInForce TimeInForce = ScenarioTimeInForce.GoodTilCancelled);

/// <summary>Canonical names for the assumptions engines declare about a run.</summary>
public static class EngineAssumptionKeys
{
    /// <summary>When and at what price a bar-driven market order fills.</summary>
    public const string FillConvention = "fillConvention";

    /// <summary>The per-unit commission the engine actually charged, after any rounding.</summary>
    public const string FeePerUnit = "feePerUnit";

    /// <summary>Slippage applied to market fills, in basis points.</summary>
    public const string SlippageBps = "slippageBps";

    /// <summary>Account model, for example <c>cash</c>.</summary>
    public const string AccountType = "accountType";

    /// <summary>Settlement currency of the account.</summary>
    public const string Currency = "currency";

    /// <summary>
    /// When and at what price a good-til-cancelled limit order fills against bars; one of
    /// <see cref="LimitFillConventions"/>. Declared only by runs whose scenario has limit orders.
    /// </summary>
    public const string LimitFillConvention = "limitFillConvention";

    /// <summary>
    /// When a stop-market order triggers on a bar and at what price it fills; one of
    /// <see cref="StopFillConventions"/>. Declared only by runs whose scenario has stop-market orders.
    /// </summary>
    public const string StopMarketFillConvention = "stopMarketFillConvention";

    /// <summary>
    /// When a stop-limit order triggers, and how its limit leg fills on the trigger bar and after;
    /// one of <see cref="StopFillConventions"/>. Declared only by runs whose scenario has stop-limit orders.
    /// </summary>
    public const string StopLimitFillConvention = "stopLimitFillConvention";

    /// <summary>
    /// How much of a market order a bar absorbs at the fill rule's price and what happens to the
    /// rest; one of <see cref="BarLiquidityConventions"/>. Declared only when it can change the
    /// outcome (see <see cref="BarLiquidityConventions"/>).
    /// </summary>
    public const string BarLiquidityConvention = "barLiquidityConvention";

    /// <summary>
    /// The participation cap, as a fraction of bar volume, that
    /// <see cref="BarLiquidityConventions.NextBarParticipationCapRemainderExpires"/> applies.
    /// Declared only with that convention.
    /// </summary>
    public const string ParticipationRate = "participationRate";

    /// <summary>
    /// When a day limit or stop-market order stops working; one of <see cref="TimeInForceConventions.Day"/>.
    /// Declared only by runs whose scenario has day orders, so earlier evidence keeps its hashes.
    /// </summary>
    public const string DayTimeInForceConvention = "dayTimeInForceConvention";

    /// <summary>
    /// When an immediate-or-cancel limit order is evaluated, at what price it can fill, and when the
    /// rest is cancelled; one of <see cref="TimeInForceConventions.ImmediateOrCancel"/>. Declared only
    /// by runs whose scenario has immediate-or-cancel orders.
    /// </summary>
    public const string ImmediateOrCancelConvention = "immediateOrCancelConvention";

    /// <summary>The assumptions that must agree before two runs' numbers are comparable.</summary>
    public static IReadOnlyList<string> Comparable { get; } = [FillConvention, FeePerUnit, SlippageBps, AccountType, Currency];

    /// <summary>
    /// Assumptions that only some scenarios need. They are compared whenever either run declares
    /// them, and a run that leaves one undeclared is never presumed to agree with one that does.
    /// </summary>
    public static IReadOnlyList<string> ComparableWhenDeclared { get; } =
        [LimitFillConvention, StopMarketFillConvention, StopLimitFillConvention, BarLiquidityConvention, ParticipationRate,
            DayTimeInForceConvention, ImmediateOrCancelConvention];
}

/// <summary>Canonical values of <see cref="EngineAssumptionKeys.FillConvention"/>.</summary>
public static class BarFillConventions
{
    /// <summary>An order submitted at bar N's close fills at bar N's close.</summary>
    public const string SubmissionBarClose = "submission-bar-close";

    /// <summary>An order submitted at bar N's close fills on bar N+1 at (open + close) / 2.</summary>
    public const string NextBarOpenCloseMidpoint = "next-bar-open-close-midpoint";
}

/// <summary>
/// An engine's normalized output for one scenario. This is a simulation observation from the
/// named engine: it is never a Meridian ledger posting, position of record or account balance,
/// and nothing in the interop layer writes it to authoritative stores.
/// </summary>
public sealed record EngineRunResult(
    EngineIdentity Engine,
    EngineRunStatus Status,
    IReadOnlyList<NormalizedFill> Fills,
    IReadOnlyDictionary<string, decimal> EndingCash,
    IReadOnlyDictionary<string, decimal> Positions,
    IReadOnlyDictionary<string, string> EffectiveAssumptions,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Unsupported,
    IReadOnlyList<string> Errors)
{
    /// <summary>Marks every engine result as a simulation output rather than a record of fact.</summary>
    public const string Provenance = "external-simulation-observation";

    public static EngineRunResult NotRun(EngineIdentity engine, EngineRunStatus status, IReadOnlyList<string>? errors = null, IReadOnlyList<string>? unsupported = null)
        => new(engine, status, [], new Dictionary<string, decimal>(), new Dictionary<string, decimal>(),
            new Dictionary<string, string>(), [], unsupported ?? [], errors ?? []);

    /// <summary>
    /// SHA-256 over the financial content only (fills, cash, positions), excluding engine-assigned
    /// ids and timestamps of the run itself, so two runs that computed the same numbers hash equally.
    /// </summary>
    public string ContentHash()
    {
        var text = new StringBuilder("meridian.engine-run-result/v1\n").Append(Status).Append('\n');
        foreach (var fill in Fills.OrderBy(f => f.SubmittedBarIndex).ThenBy(f => f.Side).ThenBy(f => f.Price))
        {
            text.Append(fill.SubmittedBarIndex.ToString(CultureInfo.InvariantCulture)).Append('|').Append(fill.Side).Append('|')
                .Append(fill.OrderType == ScenarioOrderType.Market ? string.Empty : fill.OrderType + "|")
                .Append(fill.LimitPrice is { } limit ? CanonicalDecimal.Format(limit) + "|" : string.Empty)
                .Append(fill.StopPrice is { } stop ? "stop " + CanonicalDecimal.Format(stop) + "|" : string.Empty)
                .Append(fill.TimeInForce == ScenarioTimeInForce.GoodTilCancelled ? string.Empty : "tif " + fill.TimeInForce + "|")
                .Append(CanonicalDecimal.Format(fill.Quantity)).Append('|').Append(CanonicalDecimal.Format(fill.Price)).Append('|')
                .Append(CanonicalDecimal.Format(fill.Fee)).Append('|').Append(fill.FeeCurrency.ToUpperInvariant()).Append('\n');
        }

        foreach (var (currency, amount) in EndingCash.OrderBy(p => p.Key, StringComparer.Ordinal))
            text.Append("cash|").Append(currency.ToUpperInvariant()).Append('|').Append(CanonicalDecimal.Format(amount)).Append('\n');
        foreach (var (symbol, quantity) in Positions.OrderBy(p => p.Key, StringComparer.Ordinal))
            text.Append("position|").Append(symbol).Append('|').Append(CanonicalDecimal.Format(quantity)).Append('\n');
        return CanonicalDecimal.Sha256(text.ToString());
    }

    /// <summary>SHA-256 over the declared effective assumptions, in key order.</summary>
    public string AssumptionsHash()
    {
        var text = new StringBuilder("meridian.engine-assumptions/v1\n");
        foreach (var (key, value) in EffectiveAssumptions.OrderBy(p => p.Key, StringComparer.Ordinal))
            text.Append(key).Append('=').Append(value).Append('\n');
        return CanonicalDecimal.Sha256(text.ToString());
    }
}
