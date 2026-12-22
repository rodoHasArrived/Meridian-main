namespace Meridian.Contracts.Workstation;

/// <summary>Account-scoped broker evidence used by execution risk and recovery.</summary>
public sealed record TradingBrokerageRecoveryDto(
    Guid? FundAccountId,
    string? ProviderId,
    string? ExternalAccountId,
    string Status,
    string Detail,
    TradingBrokerageRecoveryPortfolioDto? Portfolio,
    IReadOnlyList<string> BlockingReasons,
    IReadOnlyList<TradingBrokerageAffectedRunDto> AffectedRuns)
{
    /// <summary>
    /// Retained orders whose broker outcome is not established, oldest first. Null when the
    /// order book could not be read: unknown, which is not the same as none.
    /// </summary>
    public IReadOnlyList<TradingBrokerageOrderAwaitingEvidenceDto>? OrdersAwaitingBrokerEvidence { get; init; }
}

/// <summary>
/// One retained order the broker has not yet confirmed the outcome of. Quantities are the last
/// state this host fully processed; the broker may have filled or cancelled more.
/// </summary>
/// <param name="Uncertainty">Stable code: SubmissionOutcome, CancelOutcome, AmendmentOutcome, WorkingOrderUnverified or TerminalOutcomeUnverified.</param>
/// <param name="UnconfirmedQuantity">
/// Last known order quantity less the fill processed here. Not a statement of reserved exposure:
/// a finished order reserves nothing, and an unconfirmed replace may have changed the quantity.
/// </param>
public sealed record TradingBrokerageOrderAwaitingEvidenceDto(
    string OrderId,
    string? BrokerOrderId,
    string Symbol,
    string Side,
    decimal Quantity,
    decimal FilledQuantity,
    decimal UnconfirmedQuantity,
    string LastKnownStatus,
    string Uncertainty,
    string Detail,
    string? StrategyId,
    string? RunId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUpdatedAt);

public sealed record TradingBrokerageRecoveryPortfolioDto(
    decimal? Cash,
    decimal? BuyingPower,
    decimal? PortfolioValue,
    string? Currency,
    int PositionCount,
    DateTimeOffset? ObservedAt,
    DateTimeOffset? LastAttemptedAt,
    DateTimeOffset? LastSuccessfulAt,
    bool IsComplete,
    bool IsFresh,
    bool IsConsistent,
    IReadOnlyList<string> Warnings,
    DateTimeOffset? ExpiresAt = null);

public sealed record TradingBrokerageAffectedRunDto(
    string RunId,
    string StrategyId,
    string Status,
    string Detail);

/// <summary>The external account is resolved from the retained account link, never client input.</summary>
public sealed record TradingBrokerageRecoveryRequestDto(Guid FundAccountId);
