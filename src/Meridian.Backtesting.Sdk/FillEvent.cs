namespace Meridian.Backtesting.Sdk;

/// <summary>Represents a complete or partial execution of a simulated order.</summary>
public sealed record FillEvent(
    Guid FillId,
    Guid OrderId,
    string Symbol,
    long FilledQuantity,    // positive = bought; negative = sold/shorted
    decimal FillPrice,
    decimal Commission,
    DateTimeOffset FilledAt,
    string? AccountId = null,
    /// <summary>
    /// Optional lot identifier for <see cref="LotSelectionMethod.SpecificId"/> matching.
    /// When set on a sell/cover fill the engine will close the nominated lot first.
    /// Ignored when the account uses a different <see cref="LotSelectionMethod"/>.
    /// </summary>
    Guid? TargetLotId = null)
{
    /// <summary>Paper/live fill evidence. Absent for simulated fills and older retained results.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ObservedFillCostEvidence? ObservedCosts { get; init; }

    /// <summary>
    /// The price the strategy was acting on when it placed the order (<see cref="Order.DecisionPrice"/>).
    /// Absent for contingent exits, forced liquidations and older retained results.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? DecisionPrice { get; init; }
}

/// <summary>Principal in execution quote currency and whether the gateway supplied the signed commission amount.</summary>
public sealed record ObservedFillCostEvidence(decimal Principal, bool CommissionReported);
