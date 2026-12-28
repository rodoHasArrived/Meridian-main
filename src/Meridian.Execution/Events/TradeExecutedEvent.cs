using System.Text.Json.Serialization;
using Meridian.Execution.Sdk;
using Meridian.Ledger;

namespace Meridian.Execution.Events;

/// <summary>
/// Canonical event for an accepted execution fill. For an OMS-tracked paper order it is published
/// after the portfolio mutation; live fills can carry zero realized P&amp;L when no portfolio
/// accounting context is attached. An order manager publishes it only for tracked orders and when an
/// <see cref="ITradeEventPublisher"/> is explicitly composed for the owning ledger scope; merely
/// enabling paper or live execution does not create an accounting book implicitly.
/// </summary>
/// <param name="FillId">Unique identifier for the fill that triggered this event.</param>
/// <param name="OrderId">The order that produced the fill.</param>
/// <param name="Symbol">Instrument symbol.</param>
/// <param name="Side">Buy or sell side.</param>
/// <param name="FilledQuantity">Number of shares/contracts filled (always positive).</param>
/// <param name="FillPrice">Price at which the fill was executed.</param>
/// <param name="Commission">Brokerage commission charged on this fill.</param>
/// <param name="RealizedPnl">
///     Realized P&amp;L produced by this fill (non-zero only when the fill closes or reduces
///     an existing position).
/// </param>
/// <param name="NewCash">Portfolio cash balance after applying the fill, or zero when unavailable.</param>
/// <param name="OccurredAt">Wall-clock timestamp of the fill.</param>
/// <param name="FinancialAccountId">
///     Optional brokerage account ID. <c>null</c> when the portfolio operates on a single
///     default account.
/// </param>
/// <param name="UsesFaceValuePercentageOfPar">
///     The gateway routed <paramref name="FilledQuantity"/> as face value and quoted
///     <paramref name="FillPrice"/> as a percentage of par (fixed income). Booking consumers
///     must not multiply the two raw: 100,000 face at 101.25 is $101,250, not $10,125,000.
/// </param>
/// <param name="ContractMultiplier">
///     Value of one unit of <paramref name="FilledQuantity"/> per unit of <paramref name="FillPrice"/>
///     (100 for a standard equity option). <paramref name="RealizedPnl"/> is already in money terms,
///     so <see cref="GrossValue"/> applies the same multiplier; one contract at 3.00 with multiplier
///     100 is $300 of proceeds. Events serialized before this member existed read as 1.
/// </param>
/// <param name="SettlesVariationMargin">
///     The paper book booked the fill under daily variation margin (futures): no notional changed
///     hands, and <paramref name="RealizedPnl"/> is the whole cash movement (the change since the
///     last settlement on a reduce or close, zero on an open). Booking consumers must post that
///     cash flow rather than a securities purchase or sale at <see cref="GrossValue"/>.
/// </param>
public sealed record TradeExecutedEvent(
    Guid FillId,
    string OrderId,
    string Symbol,
    OrderSide Side,
    decimal FilledQuantity,
    decimal FillPrice,
    decimal Commission,
    decimal RealizedPnl,
    decimal NewCash,
    DateTimeOffset OccurredAt,
    string? FinancialAccountId = null,
    bool UsesFaceValuePercentageOfPar = false,
    decimal ContractMultiplier = 1m,
    bool SettlesVariationMargin = false,
    string? StrategyId = null,
    string? RunId = null)
{
    /// <summary>Typed, admitted strategy-run ownership. Historical and untyped labels provide no ownership proof.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountingRunId { get; init; }

    /// <summary>Forward-only origin proof captured from the admitted OMS attempt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionFillOrigin? Origin { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Meridian.Contracts.Operations.MarketDataInputEvidence>? MarketDataEvidence { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SettlementCurrency { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceMode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TradeExecutionFee>? Fees { get; init; }

    /// <summary>Exact broker statement activity identity when the source supplied one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BrokerActivityId { get; init; }

    /// <summary>Set only while a broker fill is posted. The lot book retains it, not the handoff.</summary>
    [JsonIgnore]
    internal BrokerFillLedgerScope? LedgerScope { get; init; }

    internal TradeExecutedEvent FreezeFees() => this with
    {
        MarketDataEvidence = Meridian.Contracts.Operations.MarketDataInputEvidenceTags.Freeze(MarketDataEvidence),
        Fees = Fees is { Count: > 0 }
            ? Array.AsReadOnly(Fees.OrderBy(fee => fee.FeeId, StringComparer.Ordinal).ToArray()) : null
    };

    internal string? GetValidatedAccountingRunId()
    {
        if (AccountingRunId is null)
            return null;
        if (string.IsNullOrWhiteSpace(AccountingRunId)
            || !string.Equals(AccountingRunId, AccountingRunId.Trim(), StringComparison.Ordinal)
            || !string.Equals(AccountingRunId, RunId?.Trim(), StringComparison.Ordinal))
            throw new InvalidDataException("Trusted accounting run identity must exactly match the strategy-run label.");
        return AccountingRunId;
    }

    internal bool HasSameEconomics(TradeExecutedEvent other)
        => this with { Fees = null, BrokerActivityId = null, MarketDataEvidence = null, Origin = null } == other with { Fees = null, BrokerActivityId = null, MarketDataEvidence = null, Origin = null }
            && (Origin is null || other.Origin is null || Origin == other.Origin)
            && (BrokerActivityId is null || other.BrokerActivityId is null
                || string.Equals(BrokerActivityId, other.BrokerActivityId, StringComparison.Ordinal))
            && (Fees ?? []).OrderBy(fee => fee.FeeId, StringComparer.Ordinal)
                .SequenceEqual((other.Fees ?? []).OrderBy(fee => fee.FeeId, StringComparer.Ordinal))
            && (Meridian.Contracts.Operations.MarketDataInputEvidenceTags.Freeze(MarketDataEvidence) ?? [])
                .SequenceEqual(Meridian.Contracts.Operations.MarketDataInputEvidenceTags.Freeze(other.MarketDataEvidence) ?? []);

    /// <summary>
    /// Accounting-evidence contract used by the producer. Zero identifies historical events;
    /// current OMS fills use version one even when their accounting context is unavailable.
    /// An absent version-one payload must block posting rather than imply a position direction.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AccountingEvidenceVersion { get; init; }

    /// <summary>
    /// Exact opening and closing economics captured while the portfolio applies this fill.
    /// A null value does not authorize reconstructing basis or short direction from realized P&amp;L.
    /// Historical event JSON and the positional constructor remain unchanged when absent.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TradeFillAccountingEvidence? AccountingEvidence { get; init; }

    /// <summary>
    /// Gross trade value, always positive. For a face-value fill the clean price is a
    /// percentage of par, so the price is scaled to a fraction of par before multiplying —
    /// the same convention pre-trade risk uses to measure the order — keeping the booked
    /// cash movement equal to the notional the risk gate approved. Otherwise the quoted price is
    /// scaled by <see cref="ContractMultiplier"/>, matching the paper portfolio's cash and
    /// realized P&amp;L.
    /// </summary>
    public decimal GrossValue =>
        FilledQuantity * (UsesFaceValuePercentageOfPar
            ? FillPrice / 100m
            : FillPrice * ContractSizing.MultiplierOrOne(ContractMultiplier));
}

/// <summary>A separately identified source fee; commission is not repeated here.</summary>
public sealed record TradeExecutionFee(string FeeId, string Kind, decimal Amount, string Currency);
