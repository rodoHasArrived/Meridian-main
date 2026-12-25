using System.Text.Json.Serialization;

namespace Meridian.Strategies.Promotions;

public sealed record StrategyLiveAuthorizationRequest(
    string ExpectedStrategyArtifactId,
    IReadOnlyList<string> AllowedSymbols,
    decimal MaxOrderNotional,
    string Currency,
    DateTimeOffset ExpiresAt)
{
    /// <summary>
    /// Optional USD gross exposure ceiling for the run: its holdings at mark plus its working
    /// opening orders. Null leaves the run limited only by the per-order ceiling and account controls.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxGrossExposure { get; init; }

    /// <summary>
    /// Optional USD loss limit for the run: once its own book has lost this much (realized and
    /// marked, net of its costs), opening orders are refused. Null leaves the run without one.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxRunLoss { get; init; }
}

public sealed record StrategyLiveAuthorization(
    Guid FundAccountId,
    string GatewayId,
    string BrokerScope,
    IReadOnlyList<string> AllowedSymbols,
    decimal MaxOrderNotional,
    string Currency,
    DateTimeOffset ExpiresAt)
{
    /// <summary>
    /// The run's capital budget: a USD ceiling on its gross exposure (holdings at mark plus working
    /// opening orders) that each opening order must fit within. Reductions are always allowed. Null
    /// on grants made without one, including every grant retained before the budget existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxGrossExposure { get; init; }

    /// <summary>
    /// The run's loss limit: a USD amount its own book may lose, realized plus marked and net of
    /// its commissions and financing, before opening orders are refused. Reductions are always
    /// allowed. Null on grants made without one, including every grant retained before it existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxRunLoss { get; init; }
}

/// <summary>Refusal codes of the live strategy authorization's run loss limit.</summary>
public static class StrategyRunLossLimitCodes
{
    /// <summary>The run's own loss has reached its limit, so the order may only reduce what it holds.</summary>
    public const string Reached = "RUN_LOSS_LIMIT_REACHED";

    /// <summary>The run's own result could not be measured, so an opening order cannot be checked.</summary>
    public const string Unmeasurable = "RUN_LOSS_LIMIT_UNMEASURABLE";
}

/// <summary>Refusal codes of the live strategy authorization's run capital budget.</summary>
public static class StrategyRunCapitalBudgetCodes
{
    /// <summary>The order's opening notional would take the run's gross exposure above its budget.</summary>
    public const string Exceeded = "RUN_CAPITAL_BUDGET_EXCEEDED";

    /// <summary>The run's own exposure could not be measured, so an opening order cannot be checked.</summary>
    public const string Unmeasurable = "RUN_CAPITAL_BUDGET_UNMEASURABLE";
}

public sealed record StrategyLiveAuthorizationRevocation(
    string AuthorizationId, string Actor, string Reason, DateTimeOffset RevokedAt);

public sealed record StrategyLiveAuthorizationStatus(string State, string? Reason);

[JsonSerializable(typeof(StrategyLiveAuthorizationRevocation))]
internal sealed partial class StrategyLiveAuthorizationJsonContext : JsonSerializerContext;
