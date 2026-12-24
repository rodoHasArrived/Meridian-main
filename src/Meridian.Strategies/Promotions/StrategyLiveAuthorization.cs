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
