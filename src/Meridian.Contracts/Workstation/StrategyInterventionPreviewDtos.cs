namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read a strategy intervention preview.</summary>
public static class StrategyInterventionTokens
{
    public const string ActionPause = "pause";
    public const string ActionStop = "stop";

    /// <summary>The source was read and holds at least one row.</summary>
    public const string Observed = "observed";

    /// <summary>The source was read and holds nothing. This is a measured zero.</summary>
    public const string ObservedEmpty = "observed-empty";

    /// <summary>The source could not be read. Counts are not zero; they are unknown.</summary>
    public const string Unavailable = "unavailable";

    /// <summary>The question does not arise for this run (for example authorization on a paper run).</summary>
    public const string NotApplicable = "not-applicable";

    public const string EffectWill = "will";
    public const string EffectWillNot = "will-not";

    /// <summary>The command is accepted, but the stated condition prevents a clean outcome.</summary>
    public const string EffectBlocks = "blocks";
}

/// <summary>
/// What pausing or stopping a registered strategy would and would not do, read from the order
/// book, the run's portfolio and the retained authorization at one moment. Reading it changes
/// nothing, and it is not a reservation: the order book can move before the command is sent.
/// </summary>
public sealed record StrategyInterventionPreviewDto(
    string StrategyId,
    string Action,
    DateTimeOffset ObservedAt,
    string Status,
    string? RunId,
    string? RunMode,
    bool CommandAccepted,
    string? CommandRefusal,
    StrategyInterventionWorkingOrdersDto WorkingOrders,
    StrategyInterventionPositionsDto Positions,
    StrategyInterventionAuthorizationDto Authorization,
    IReadOnlyList<StrategyInterventionEffectDto> Effects,
    IReadOnlyList<string> Warnings)
{
    /// <summary>
    /// The current run's orders held for risk approval. They have not reached the order book, so
    /// they are read from the approval queue and reported apart from <see cref="WorkingOrders"/>.
    /// </summary>
    public StrategyInterventionApprovalQueueDto ApprovalQueue { get; init; } = StrategyInterventionApprovalQueueDto.NotRead;
}

/// <summary>
/// Orders of the strategy's current run that the risk gate is holding: waiting for a decision,
/// approved and not yet sent, or being sent now. One order is counted once however many approval
/// entries it has.
/// </summary>
/// <param name="State">Observed, observed-empty or unavailable.</param>
/// <param name="Count">Held orders carrying the current run's identifier; null when unavailable.</param>
/// <param name="AwaitingDecisionCount">Of those, orders still waiting for a decision.</param>
/// <param name="ApprovedNotSentCount">Of those, orders approved and not yet sent.</param>
/// <param name="BeingSentCount">Of those, orders whose approved release is in progress. They can no longer be withdrawn.</param>
/// <param name="WithheldCount">Of those, orders whose rows the caller may not read.</param>
/// <param name="OtherRunCount">
/// Held orders naming this strategy but another run, or no run. Neither command is tied to them.
/// </param>
public sealed record StrategyInterventionApprovalQueueDto(
    string State,
    int? Count,
    int? AwaitingDecisionCount,
    int? ApprovedNotSentCount,
    int? BeingSentCount,
    int? WithheldCount,
    int? OtherRunCount,
    IReadOnlyList<StrategyInterventionHeldOrderDto> Orders,
    string Detail)
{
    /// <summary>The queue was not read. Unknown is not empty.</summary>
    public static StrategyInterventionApprovalQueueDto NotRead { get; } = new(
        StrategyInterventionTokens.Unavailable, null, null, null, null, null, null, [],
        "The approval queue was not read, so orders waiting for risk approval are unknown.");
}

/// <summary>
/// One order the risk gate is holding for the current run. It carries no approval identifier:
/// that identifier releases the order and belongs to the approval queue's own listing.
/// </summary>
/// <param name="Status">PendingApproval, Approved or BeingSent.</param>
/// <param name="Reason">Why the risk gate held the order.</param>
public sealed record StrategyInterventionHeldOrderDto(
    string? ClientOrderId,
    string Symbol,
    string Side,
    string Type,
    decimal Quantity,
    decimal? LimitPrice,
    string Status,
    string Reason,
    DateTimeOffset ParkedAt);

/// <summary>
/// Open orders the order manager attributes to the strategy's current run. Orders held for risk
/// approval have not reached the order book and are not counted here; see
/// <see cref="StrategyInterventionApprovalQueueDto"/>.
/// </summary>
/// <param name="State">Observed, observed-empty or unavailable.</param>
/// <param name="Count">Open orders carrying the current run's identifier; null when unavailable.</param>
/// <param name="PartiallyFilledCount">Of those, orders with a filled quantity above zero.</param>
/// <param name="WithheldCount">Of those, orders whose rows the caller may not read.</param>
/// <param name="OtherRunCount">
/// Open orders naming this strategy but another run, or no run. Neither command is tied to them.
/// </param>
public sealed record StrategyInterventionWorkingOrdersDto(
    string State,
    int? Count,
    int? PartiallyFilledCount,
    int? WithheldCount,
    int? OtherRunCount,
    IReadOnlyList<StrategyInterventionOrderDto> Orders,
    string Detail);

public sealed record StrategyInterventionOrderDto(
    string OrderId,
    string Symbol,
    string Side,
    string Type,
    decimal Quantity,
    decimal FilledQuantity,
    decimal RemainingQuantity,
    decimal? LimitPrice,
    decimal? StopPrice,
    string Status,
    DateTimeOffset CreatedAt);

/// <summary>
/// Open positions in the paper session a run owns, otherwise in the book the engine registered for
/// the run. That registered book can be an account book shared with other activity.
/// </summary>
/// <param name="Count">Symbols with a non-zero quantity; null when unavailable.</param>
/// <param name="RowsWithheld">True when the caller may read the count but not the rows.</param>
public sealed record StrategyInterventionPositionsDto(
    string State,
    int? Count,
    bool RowsWithheld,
    IReadOnlyList<StrategyInterventionPositionDto> Positions,
    string Detail);

/// <param name="Quantity">Signed units held, without whole-share rounding; negative is short.</param>
public sealed record StrategyInterventionPositionDto(string Symbol, decimal Quantity);

/// <summary>The live authorization retained for the run, which neither command withdraws.</summary>
/// <param name="State">
/// Not-applicable for a run that is not live, unavailable when it could not be read, otherwise the
/// retained status (Active, Blocked, Expired or Revoked).
/// </param>
public sealed record StrategyInterventionAuthorizationDto(string State, string Detail);

/// <param name="Code">Stable identifier of the statement.</param>
/// <param name="Applies">Will, will-not or blocks.</param>
public sealed record StrategyInterventionEffectDto(string Code, string Applies, string Text);
