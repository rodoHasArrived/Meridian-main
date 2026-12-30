using System.Text.Json.Serialization;

namespace Meridian.Contracts.Reconciliation;

/// <summary>Where one imported statement stands on its way into the account balance.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StatementHoldingPromotionStatus>))]
public enum StatementHoldingPromotionStatus
{
    /// <summary>The statement can be accepted.</summary>
    Ready,

    /// <summary>The statement cannot establish a balance; the refusals say why.</summary>
    Refused,

    /// <summary>The positions were retained but the balance was not. Accepting again completes the pair.</summary>
    Unfinished,

    /// <summary>The statement's balance and positions are retained.</summary>
    Accepted
}

public sealed record StatementHoldingPositionDto(
    string Symbol,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal MarketValue,
    string? Name = null,
    string? AssetClass = null,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? ContractMultiplier = null,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? AccruedInterest = null);

/// <summary>The balance the account shows now.</summary>
public sealed record StatementHoldingCurrentBalanceDto(
    DateOnly AsOfDate,
    string Source,
    string Currency,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Total);

/// <summary>
/// What one imported statement would do to its account. Amounts are null when the statement does not
/// establish them; null is never a zero.
/// </summary>
public sealed record StatementHoldingPromotionDto(
    string RunId,
    Guid FundAccountId,
    string AccountName,
    StatementHoldingPromotionStatus Status,
    string Currency,
    DateOnly? AsOfDate,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Cash,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Securities,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Total,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? StatedEquity,
    IReadOnlyList<StatementHoldingPositionDto> Positions,
    IReadOnlyList<string> Refusals,
    IReadOnlyList<string> Cautions,
    StatementHoldingCurrentBalanceDto? Current,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Change,
    bool BecomesCurrent,
    string Attestation,
    string? ReviewToken,
    string? AcceptedBy = null,
    DateTimeOffset? AcceptedAtUtc = null)
{
    /// <summary>Interest earned but not yet paid, part of the total and not of <see cref="Securities"/>. Null when not stated.</summary>
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public decimal? AccruedInterest { get; init; }

    /// <summary>Whether this caller may accept. Set by the host after authorization.</summary>
    public bool CanAccept { get; init; }
}

/// <summary>Accepts exactly the statement and balance the operator reviewed.</summary>
public sealed record AcceptStatementHoldingsRequest(string ReviewToken);
