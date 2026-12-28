using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Risk.Rules;

namespace Meridian.Execution.PreTradeRisk;

/// <summary>
/// The positions the pre-trade exposure snapshot measures. Supplied by the host: the workstation
/// adapts the strategy aggregation service, so enforcement and the Portfolio workspace read one book.
/// </summary>
public interface IExposurePositionSource
{
    /// <summary>The current netted positions, one per symbol, with their per-account contributions.</summary>
    IReadOnlyList<IExposurePosition> GetExposurePositions();
}

/// <summary>One symbol's netted position as the exposure snapshot reads it.</summary>
public interface IExposurePosition
{
    /// <summary>Ticker symbol.</summary>
    string Symbol { get; }

    /// <summary>Net signed quantity (long positive, short negative).</summary>
    decimal TotalQuantity { get; }

    /// <summary>Per-account contributions, each valued at its own cost basis when no live mark exists.</summary>
    IReadOnlyList<IExposurePositionContribution> Contributions { get; }
}

/// <summary>One account's contribution to an <see cref="IExposurePosition"/>.</summary>
public interface IExposurePositionContribution
{
    /// <summary>Execution account holding the contribution.</summary>
    string AccountId { get; }

    /// <summary>Signed quantity.</summary>
    decimal Quantity { get; }

    /// <summary>Average cost basis, money per unit of quantity.</summary>
    decimal CostBasis { get; }

    /// <summary>Notional one unit of quantity represents (1 outright, 100 for standard equity options).</summary>
    decimal ContractMultiplier { get; }

    /// <summary>How live quotes for the symbol relate to <see cref="CostBasis"/>.</summary>
    PositionPriceQuotation MarkQuotation { get; }
}

/// <summary>Whether a synchronized brokerage account may serve as pre-trade exposure authority.</summary>
public interface IBrokerageExposureReadiness
{
    /// <summary>Connected, fresh, complete, consistent and reconciled, with nothing blocking.</summary>
    bool IsReady { get; }

    /// <summary>The broker observation is within its maximum age.</summary>
    bool IsFresh { get; }

    /// <summary>Why the account cannot serve as authority; empty when ready.</summary>
    IReadOnlyList<string> BlockingReasons { get; }
}

/// <summary>
/// Broker-held portfolio evidence that replaces local run projections while a live brokerage
/// gateway is active. Supplied by the host's brokerage portfolio synchronization.
/// </summary>
public interface IBrokerageExposureSource
{
    /// <summary>A brokerage gateway is composed, so broker holdings are the exposure authority.</summary>
    bool IsActive { get; }

    /// <summary>The account's readiness to serve as exposure authority.</summary>
    IBrokerageExposureReadiness GetExposureReadiness(Guid fundAccountId);

    /// <summary>The account's last complete broker observation, or <see langword="null"/>.</summary>
    BrokeragePortfolioSnapshotDto? GetRiskSnapshot(Guid fundAccountId);

    /// <summary>Accepted-but-unfilled orders for the account that still reserve exposure.</summary>
    IReadOnlyList<OrderState> GetExposureReservingOrders(Guid fundAccountId);
}

/// <summary>
/// The operator-tuned thresholds and guardrail evaluations the enforced pre-trade rules read on
/// every order. The workstation implements this with its persisted risk-rule runtime, so the
/// dashboard and the enforcement read one set of numbers; a headless host supplies its own.
/// </summary>
public interface IPreTradeRiskLimits
{
    /// <summary>Order-rate ceiling per rolling minute.</summary>
    int MaxOrdersPerMinute { get; }

    /// <summary>
    /// Set by the composition to the enforcing throttle's live usage, so a reported rate is the
    /// number the gate compares against the ceiling.
    /// </summary>
    Func<int>? OrderRateUsageProbe { get; set; }

    /// <summary>Gross exposure ceiling, or <see langword="null"/> when unset.</summary>
    decimal? MaxGrossExposure { get; }

    /// <summary>Single-symbol concentration ceiling in percent of portfolio value, or <see langword="null"/>.</summary>
    decimal? MaxSymbolConcentrationPercent { get; }

    /// <summary>Per-order notional ceiling, or <see langword="null"/>.</summary>
    decimal? MaxOrderNotional { get; }

    /// <summary>Per-order notional above which an order escalates for approval, or <see langword="null"/>.</summary>
    decimal? EscalateOrderNotional { get; }

    /// <summary>Fat-finger bands.</summary>
    FatFingerThresholds FatFingerThresholds { get; }

    /// <summary>Price-collar bands.</summary>
    PriceCollarThresholds PriceCollarThresholds { get; }

    /// <summary>The drawdown circuit-breaker verdict for the current portfolio.</summary>
    RiskValidationResult EvaluateDrawdownGuardrail();

    /// <summary>Whether the operator controls confirm the order only moves an existing position toward flat.</summary>
    bool IsConfirmedReduction(OrderRequest request);

    /// <summary>Risk controls that are composed but currently approve without measuring.</summary>
    IReadOnlyList<InactiveRiskControlDto> GetInactiveControls();
}

/// <summary>
/// Stands in for a missing <see cref="IBrokerageExposureSource"/> while a brokerage gateway is
/// composed: active, never ready, with no broker observation, so the brokerage portfolio gate
/// rejects every order instead of the snapshot falling back to local run projections.
/// </summary>
internal sealed class UnsynchronizedBrokerageExposureSource : IBrokerageExposureSource, IBrokerageExposureReadiness
{
    internal const string BlockingReason =
        "A brokerage gateway is composed but no brokerage portfolio synchronization (IBrokerageExposureSource) is registered; broker holdings, buying power and entitlements cannot be verified.";

    public static UnsynchronizedBrokerageExposureSource Instance { get; } = new();

    private UnsynchronizedBrokerageExposureSource()
    {
    }

    public bool IsActive => true;

    bool IBrokerageExposureReadiness.IsReady => false;

    bool IBrokerageExposureReadiness.IsFresh => false;

    IReadOnlyList<string> IBrokerageExposureReadiness.BlockingReasons { get; } = [BlockingReason];

    public IBrokerageExposureReadiness GetExposureReadiness(Guid fundAccountId) => this;

    public BrokeragePortfolioSnapshotDto? GetRiskSnapshot(Guid fundAccountId) => null;

    public IReadOnlyList<OrderState> GetExposureReservingOrders(Guid fundAccountId) => [];
}
