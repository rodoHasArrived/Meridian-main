namespace Meridian.Execution.Sdk;

/// <summary>Execution mode determines whether orders are routed to live brokers or simulated.</summary>
public enum ExecutionMode
{
    /// <summary>Orders are simulated locally (no broker connection).</summary>
    Paper,

    /// <summary>Orders are routed to a live broker for real execution.</summary>
    Live,

    /// <summary>Orders are simulated using historical replay data.</summary>
    Simulation
}

/// <summary>Order side.</summary>
public enum OrderSide
{
    Buy,
    Sell
}

/// <summary>Order type.</summary>
public enum OrderType
{
    Market,
    Limit,
    StopMarket,
    StopLimit,
    MarketOnOpen,
    MarketOnClose,
    LimitOnOpen,
    LimitOnClose,
    TrailingStop
}

/// <summary>Order time-in-force.</summary>
public enum TimeInForce
{
    Day,
    GoodTilCancelled,
    ImmediateOrCancel,
    FillOrKill
}

/// <summary>Current state of an order in the OMS.</summary>
public enum OrderStatus
{
    PendingNew,
    Accepted,
    PartiallyFilled,
    Filled,
    PendingCancel,
    Cancelled,
    Rejected,
    Expired,
    /// <summary>The risk queue retained this intent for approval; it has not reached a gateway.</summary>
    AwaitingApproval,
    /// <summary>A local paper simulator restarted with an unfilled remainder. Prior fills still stand.</summary>
    Interrupted
}

/// <summary>Option leg position intent for option orders and multi-leg strategies.</summary>
public enum PositionIntent
{
    BuyToOpen,
    BuyToClose,
    SellToOpen,
    SellToClose
}

/// <summary>Execution report type.</summary>
public enum ExecutionReportType
{
    New,
    Fill,
    PartialFill,
    Cancelled,
    Rejected,
    Modified,
    Expired,
    /// <summary>The cancellation was refused; OrderStatus describes the actual order.</summary>
    CancelRejected,
    /// <summary>The amendment was refused; OrderStatus describes the actual order.</summary>
    ModificationRejected,
    /// <summary>The amendment may have reached the broker and requires reconciliation.</summary>
    ModificationPending
}

/// <summary>Request to place a new order.</summary>
public sealed record OrderRequest
{
    // Admission-only evidence. Never trust a serialized request or caller metadata for sizing.
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal? ResolvedMultiplier { get; internal init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal? PaperReferencePrice { get; internal init; }

    internal decimal? PaperNotionalLimit { get; init; }

    internal (string AssetClass, Meridian.Contracts.SecurityMaster.SecurityLotUnitKind UnitKind,
        decimal Multiplier, Guid SecurityId)? PaperConvention
    { get; init; }
    internal bool PaperLookupCompleted { get; init; }

    public required string Symbol { get; init; }
    public required OrderSide Side { get; init; }
    public required OrderType Type { get; init; }
    public required decimal Quantity { get; init; }
    public decimal? LimitPrice { get; init; }
    public decimal? StopPrice { get; init; }
    public decimal? TrailPrice { get; init; }
    public decimal? TrailPercent { get; init; }
    public TimeInForce TimeInForce { get; init; } = TimeInForce.Day;
    public string? ClientOrderId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? IntentId { get; init; }
    public string? StrategyId { get; init; }
    public Guid? FundAccountId { get; init; }

    /// <summary>
    /// Security Master identity resolved at order admission, when known. Gateways stamp it onto
    /// execution reports so fills post to SecurityId-keyed ledger accounts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SecurityId { get; init; }
    public PositionIntent? PositionIntent { get; init; }
    public OptionContractIdentity? OptionContract { get; init; }
    public IReadOnlyList<OrderLeg>? Legs { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OrderSessionIntent? SessionIntent { get; init; }

    /// <summary>
    /// The price in the market event a strategy run was handling when it placed this order, and
    /// that event's time. Absent for an order in another symbol or placed outside a market event.
    /// Only a strategy run records this; an operator ticket that supplies one is refused. It is
    /// evidence for measuring cost between decision and dispatch. It never prices, sizes, routes
    /// or admits the order.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OrderMarketReference? DecisionReference { get; init; }

    /// <summary>
    /// The strategy decision that placed this order. Only a strategy run records it; an operator
    /// ticket that supplies one is refused. Null means the order is not attributed to a decision.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StrategyDecision? StrategyDecision { get; init; }
}

/// <summary>Which part of the market event a strategy run was handling gave its decision price.</summary>
public static class OrderDecisionReferenceSources
{
    /// <summary>The price of the trade event.</summary>
    public const string Trade = "strategy-event:trade";

    /// <summary>The close of the bar event.</summary>
    public const string BarClose = "strategy-event:bar-close";

    /// <summary>The midpoint of the quote event, when both sides were positive and uncrossed.</summary>
    public const string QuoteMidpoint = "strategy-event:quote-midpoint";
}

/// <summary>One leg in a multi-leg options order.</summary>
public sealed record OrderLeg
{
    public required string Symbol { get; init; }
    public required OrderSide Side { get; init; }
    public required decimal RatioQuantity { get; init; }
    public PositionIntent? PositionIntent { get; init; }
    public OptionContractIdentity? OptionContract { get; init; }
}

/// <summary>Canonical identity for options contracts across broker adapters and execution events.</summary>
public sealed record OptionContractIdentity
{
    public string? UnderlyingSymbol { get; init; }
    public DateOnly? ExpirationDate { get; init; }
    public decimal? StrikePrice { get; init; }
    /// <summary>Normalized right code (C/P) where available.</summary>
    public string? Right { get; init; }
    public string? Multiplier { get; init; }
    public string? ContractMonth { get; init; }
    public string? TradingClass { get; init; }
    public string? LocalSymbol { get; init; }
}

/// <summary>Request to modify an existing order.</summary>
public sealed record OrderModification
{
    public decimal? NewQuantity { get; init; }
    public decimal? NewLimitPrice { get; init; }
    public decimal? NewStopPrice { get; init; }
    public decimal? NewTrail { get; init; }

    /// <summary>
    /// Client reference for a replacement order, assigned and persisted by the caller before
    /// dispatch. Honored only by gateways implementing <see cref="IPreassignedReplacementReferenceGateway"/>.
    /// </summary>
    public string? ReplacementClientOrderId { get; init; }
}

/// <summary>Report from the execution gateway about an order event.</summary>
public sealed record ExecutionReport
{
    /// <summary>
    /// Canonical OMS fill identity passed to authoritative subscribers after the accounting handoff.
    /// It is recreated by the OMS on replay and is never part of a broker-report fingerprint.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? AccountingFillId { get; init; }

    /// <summary>Canonical identity retained from the accepted order admission; absent on older reports.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AccountingSecurityId { get; init; }

    /// <summary>Server-owned run identity retained with the fill for native position accounting.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountingRunId { get; init; }

    /// <summary>Source and quality snapshot of the observations used to produce this fill.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Meridian.Contracts.Operations.MarketDataInputEvidence>? MarketDataEvidence { get; init; }

    public required string OrderId { get; init; }
    public required ExecutionReportType ReportType { get; init; }
    public required string Symbol { get; init; }
    public required OrderSide Side { get; init; }
    public required OrderStatus OrderStatus { get; init; }
    public decimal OrderQuantity { get; init; }
    public decimal FilledQuantity { get; init; }
    public decimal? FillPrice { get; init; }
    public decimal? Commission { get; init; }

    /// <summary>
    /// Quantity executed by this specific fill event, when the gateway reports it alongside the
    /// cumulative <see cref="FilledQuantity"/> (Alpaca's trade-update <c>qty</c> and FILL-activity
    /// <c>qty</c>). The OMS derives fill increments from tracked order state, so this is not
    /// consulted for orders it placed; it is what lets a fill for an order the process no longer
    /// tracks -- a durably admitted event replayed into a restarted host -- be booked as exactly
    /// the increment the broker executed rather than as the whole cumulative quantity. Null when
    /// the gateway does not report per-event quantities, and omitted from serialized payloads so
    /// existing durable fill records keep their canonical content hash.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? LastFillQuantity { get; init; }

    /// <summary>
    /// The broker's own identifier for the single execution this report describes (Interactive
    /// Brokers' <c>execId</c>), when the gateway reports one. When present it is the fill's
    /// canonical identity, so two executions with identical economics stay distinct and a
    /// re-delivered execution resolves to the fill already recorded. Null for reports that do not
    /// describe one execution (status updates, snapshots), and omitted from serialized payloads so
    /// existing durable fill records keep their canonical content hash and FillId.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionId { get; init; }

    /// <summary>
    /// The broker's asset class for the filled instrument, in the broker's own vocabulary (for
    /// Alpaca: <c>us_equity</c>, <c>us_option</c>, <c>crypto</c>, and the fixed-income classes),
    /// when the gateway reports it. Read only when a fill arrives for an order this process does
    /// not track: an equity fill can be booked from the report alone, while an option or bond
    /// fill needs the contract multiplier or face-value sizing a submission would have carried,
    /// so an adoption that cannot establish those refuses rather than books at share semantics.
    /// Omitted from serialized payloads when null so existing durable records are unaffected.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AssetClass { get; init; }

    /// <summary>
    /// Security Master identity of the filled instrument, carried from order admission (or the
    /// gateway's security definition). Per-security ledger accounts are keyed by it (Security Master
    /// review F2). Omitted from serialized payloads when null so existing durable records are unaffected.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SecurityId { get; init; }

    /// <summary>Security-definition lot denomination retained for paper fill replay; absent on legacy reports.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.SecurityMaster.SecurityLotUnitKind? LotUnitKind { get; init; }

    /// <summary>Positive security-definition multiplier retained alongside the lot denomination.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? LotMultiplier { get; init; }

    /// <summary>
    /// The money multiplier the paper book applied to this fill: quote × quantity × this value is
    /// the cash it moved (the contract multiplier for listed premium contracts, 1 otherwise).
    /// Stamped when the fill is booked so a session replay reproduces the same economics. Absent on
    /// records written before paper books scaled contract premiums; those replay at 1×, as they
    /// were booked. Omitted from serialized payloads when null so existing records are unaffected.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BookedMoneyMultiplier { get; init; }

    /// <summary>
    /// Whether the paper book booked this fill under daily variation margin (futures): opening
    /// moves no notional and a close settles only the change since the last settlement. Stamped
    /// with <see cref="BookedMoneyMultiplier"/> so a replay books the fill the same way. Absent on
    /// records written before paper futures settled variation margin; those replay on the 1×
    /// notional model they were booked on. Omitted from serialized payloads when null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? BookedVariationMargin { get; init; }

    /// <summary>
    /// Accrued interest per 100 face at <see cref="SettlementDate"/>, for a face-value fill of a
    /// coupon-bearing bond whose clean price is <see cref="FillPrice"/>. The buyer pays and the
    /// seller receives it on top of the clean consideration, so settlement cash is the dirty
    /// amount. Stated per 100 face (like the price) so a partial-fill increment scales it by its
    /// own face. Absent when the gateway priced no accrual; those fills settle clean, as before.
    /// Omitted from serialized payloads when null so existing durable records are unaffected.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AccruedInterestPer100 { get; init; }

    /// <summary>Contractual settlement date the accrued interest was measured to; absent when none was priced.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? SettlementDate { get; init; }

    /// <summary>Regulatory/exchange fees for this fill, when the gateway models them.</summary>
    public decimal? Fees { get; init; }

    /// <summary>Explicit slippage cash cost for this fill, when the gateway models it.</summary>
    public decimal? SlippageCost { get; init; }

    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string? RejectReason { get; init; }
    /// <summary>Broker-assigned order ID (may differ from the client-provided <see cref="OrderId"/>).</summary>
    public string? GatewayOrderId { get; init; }
    /// <summary>Broker-reported external account that owns the order, never caller routing metadata.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BrokerAccountId { get; init; }
    /// <summary>Exact account-activity identifier supplied by the broker for this fill.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BrokerActivityId { get; init; }
    /// <summary>The client-provided order ID from the original <see cref="OrderRequest"/>.</summary>
    public string? ClientOrderId { get; init; }
    /// <summary>Broker identity superseded by this replacement, when explicitly reported.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReplacesOrderId { get; init; }
    /// <summary>Provisional successor identity; it is not yet the active broker order.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CandidateGatewayOrderId { get; init; }
    /// <summary>Provisional client/ref identity, distinct from the broker order namespace.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CandidateClientOrderId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? OrderLimitPrice { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? OrderStopPrice { get; init; }
    /// <summary>Both order prices (including absent prices) are authoritative broker terms.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasOrderTerms { get; init; }
    /// <summary>FillPrice is a snapshot's cumulative average, rather than the latest fill price.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool FillPriceIsCumulativeAverage { get; init; }
    public OptionContractIdentity? OptionContract { get; init; }
    public IReadOnlyList<OrderLeg>? Legs { get; init; }
    public ExecutionDiagnostics? Diagnostics { get; init; }

    /// <summary>
    /// Broker-created child orders accompanying this acknowledgement — the take-profit and
    /// stop-loss legs a bracket/OCO submission spawned server-side, each with its own broker
    /// order id. Populated by gateways that parse child legs out of the submit response so the
    /// OMS can register them as tracked orders; without this, their execution reports are
    /// dropped as untracked and a kill-switch sweep never sees them. Null on every other report,
    /// and omitted from serialized payloads so existing durable records keep their canonical
    /// content hash.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BrokerOrder>? ChildOrders { get; init; }

    /// <summary>
    /// The active gateway routed <see cref="FilledQuantity"/> as face value with prices quoted
    /// as a percentage of par (fixed income). Stamped server-side by the OMS from the
    /// gateway-resolved order sizing, so booking, session persistence, and restart replay all
    /// read one authoritative classification instead of each re-deriving it. Omitted from
    /// serialized payloads when false so existing durable fill records keep their canonical
    /// content hash.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsesFaceValuePercentageOfPar { get; init; }
}

/// <summary>Normalized operational diagnostics derived from broker status/reject payloads.</summary>
public sealed record ExecutionDiagnostics
{
    public string? BrokerStatus { get; init; }
    public string? BrokerRejectReason { get; init; }
    public string? RejectCode { get; init; }
    public string? Category { get; init; }
    public string? Severity { get; init; }
    public string? RecommendedAction { get; init; }
}

/// <summary>Result of an order management operation.</summary>
public sealed record OrderResult
{
    public required bool Success { get; init; }
    public required string OrderId { get; init; }
    public string? ErrorMessage { get; init; }
    public OrderState? OrderState { get; init; }

    /// <summary>
    /// This receipt confirms an earlier admission whose local paper remainder stopped working.
    /// Clients need not infer this from a numeric order status or a risk warning.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PaperOrderInterrupted => OrderState?.Status == OrderStatus.Interrupted;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? IntentId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? IntentStatus { get; init; }

    /// <summary>True when a failed submission may have routed and requires reconciliation before retrying.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresOrderReconciliation { get; init; }

    /// <summary>
    /// Non-blocking risk flags raised while the order was approved (e.g. concentration
    /// observe-band or warning-severity rule breaches), surfaced so callers and operators
    /// see them even though the order routed.
    /// </summary>
    public IReadOnlyList<string>? RiskWarnings { get; init; }

    /// <summary>
    /// True when the order did not route because a risk escalation parked it for governed
    /// approval rather than rejecting it outright; <see cref="EscalationId"/> identifies
    /// the approval-queue entry an operator can approve or deny.
    /// </summary>
    public bool RequiresApproval { get; init; }

    /// <summary>Approval-queue entry id when <see cref="RequiresApproval"/> is true.</summary>
    public string? EscalationId { get; init; }

    /// <summary>
    /// Pre-trade risk findings for this submission, when the risk gate produced any. Populated on
    /// both the admitted and the rejected path so an order ticket can render the decision without
    /// a second query — the asynchronous decision history offers no deterministic read-back for
    /// the submission that just returned.
    /// </summary>
    /// <remarks>
    /// Structured counterpart to <see cref="RiskWarnings"/>: the same breaches carrying the rule
    /// name, severity, and stable code rather than a rendered sentence. Both are populated because
    /// <see cref="RiskWarnings"/> is already on the wire and rendered by shipped clients.
    /// </remarks>
    public RiskDecisionSummary? RiskDecision { get; init; }

    /// <summary>
    /// The order-authority outcome for this submission: set when order authority refused it, and
    /// when a typed submission was admitted. Null for untyped submissions refused or admitted by
    /// other gates.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AuthorityDecisionSummary? AuthorityDecision { get; init; }
}

/// <summary>Current state of an order tracked by the OMS.</summary>
public sealed record OrderState
{
    /// <summary>Canonical identity captured by the successful admission gate, before routing.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AccountingSecurityId { get; init; }

    /// <summary>Run captured only from new, successfully authorized typed strategy-run admission.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountingRunId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StrategyArtifactId { get; init; }

    /// <summary>Who or what originated the order; null for states created outside order submission.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OrderCommandOrigin? Origin { get; init; }

    /// <summary>The journal submission attempt associated with this tracked order incarnation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? JournalAttemptId { get; init; }

    /// <summary>Exact execution-journal scope retained at admission, not the current gateway scope.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AdmittedJournalScope { get; init; }

    /// <summary>The paper session bound to this in-process order instance.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? PaperSessionId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OrderSessionIntent? SessionIntent { get; init; }
    public required string OrderId { get; init; }
    public required string Symbol { get; init; }
    public required OrderSide Side { get; init; }
    public required OrderType Type { get; init; }
    public required decimal Quantity { get; init; }
    public decimal FilledQuantity { get; init; }
    public decimal? LimitPrice { get; init; }
    public decimal? StopPrice { get; init; }
    public required OrderStatus Status { get; init; }
    public decimal? AverageFillPrice { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastUpdatedAt { get; init; }
    public string? StrategyId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? IntentId { get; init; }

    /// <summary>Accounting scope the order was submitted under, when fund-scoped.</summary>
    public Guid? FundAccountId { get; init; }

    /// <summary>External account retained from the broker acknowledgement for exact restart recovery.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BrokerAccountId { get; init; }

    /// <summary>
    /// The tracked order whose acknowledgement created this one, for a broker-side bracket/OCO
    /// exit leg; <see langword="null"/> for an ordinary order. Sibling legs of one parent are
    /// one-cancels-other, so at most one of them executes — a control that sums working orders
    /// uses this to count the legs once rather than twice.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentOrderId { get; init; }

    /// <summary>Strategy run that authorized this retained order, when supplied.</summary>
    public string? RunId { get; init; }

    /// <summary>
    /// Broker-native routed notional when the order is sized in dollars rather than
    /// quantity (see <see cref="BrokerNotionalMetadata"/>). Exposure reserves for working
    /// orders must value these at the routed dollars, not quantity x price.
    /// </summary>
    public decimal? RoutedNotional { get; init; }

    /// <summary>
    /// The active gateway routes <see cref="Quantity"/> as face value and quotes the order price
    /// as a percentage of par. Retained so working-order reserves and amendments use the same
    /// economic sizing semantics as initial validation.
    /// </summary>
    public bool UsesFaceValuePercentageOfPar { get; init; }

    /// <summary>
    /// Contract multiplier for a derivative order: the notional one unit of
    /// <see cref="Quantity"/> represents. 1 for outright instruments, 100 for standard
    /// equity option contracts. A working-order exposure reserve that ignores it holds back
    /// a hundredth of what 100 contracts will actually execute.
    /// </summary>
    public decimal ContractMultiplier { get; init; } = 1m;

    // Newly submitted orders historically booked multipliers below one at 1x. Restored
    // orders used the retained multiplier. Keep that distinction without changing the wire format.
    internal bool UseLegacyNewOrderMultiplierFloor { get; init; }

    // A locally refused or withdrawn request is visible in the order table for audit,
    // but its requested account and sizing were never admitted for fill booking.
    internal bool IsUnadmittedOrder { get; init; }

    /// <summary>
    /// Security Master identity resolved at order admission. Retained with the order so fills that
    /// arrive after a restart are still stamped with it and post to SecurityId-keyed ledger accounts
    /// (Security Master review F2). Omitted when null so orders retained before it are unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SecurityId { get; init; }

    /// <summary>
    /// Derivative identity of the working order, retained so its exposure reserve and any
    /// amendment are valued the same way the pre-trade gate valued it.
    /// </summary>
    public OptionContractIdentity? OptionContract { get; init; }

    /// <summary>
    /// Position intent the order was admitted with (typed or from metadata), retained so an
    /// amendment is rechecked against the same opening or closing intent that routed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PositionIntent? PositionIntent { get; init; }

    /// <summary>
    /// Legs of a working combination order. A spread's reserve is the sum of its legs'
    /// absolute notionals, not its net package price — without the legs, a $1 net-debit
    /// spread reserves $100 where the gate charged $1,900.
    /// </summary>
    public IReadOnlyList<OrderLeg>? Legs { get; init; }
}

/// <summary>Current position state for a symbol.</summary>
public sealed record PositionState
{
    public required string Symbol { get; init; }
    public decimal Quantity { get; init; }
    public decimal AverageCostBasis { get; init; }
    public decimal MarketPrice { get; init; }

    /// <summary>
    /// Multiplier that turns quantity × quote into money for this position (100 for a standard
    /// equity option, 1 for outright instruments). <see cref="AverageCostBasis"/> and
    /// <see cref="MarketPrice"/> stay per-unit quotes; the money fields below apply it.
    /// </summary>
    public decimal ContractMultiplier { get; init; } = 1m;

    public decimal UnrealizedPnl => (MarketPrice - AverageCostBasis) * Quantity * ContractMultiplier;
    public decimal RealizedPnl { get; init; }
    public decimal MarketValue => MarketPrice * Math.Abs(Quantity) * ContractMultiplier;
    public DateTimeOffset LastUpdated { get; init; }
}
