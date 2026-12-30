using System.Text.Json.Serialization;

namespace Meridian.Contracts.Reconciliation;

/// <summary>Where one read-only observation stands on its way into the account balance.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ObservedBalanceReviewStatus>))]
public enum ObservedBalanceReviewStatus
{
    /// <summary>The observation can be accepted.</summary>
    Ready,

    /// <summary>The observation cannot establish a balance; the refusals say why.</summary>
    Refused,

    /// <summary>The account balance was recorded from this observation.</summary>
    Accepted
}

/// <param name="MarketValue">Null when the provider gave no value in the account's currency. Null is never a zero.</param>
public sealed record ObservedPositionDto(
    string Symbol,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? MarketValue);

/// <summary>What accepting the latest read-only observation would do to its account.</summary>
public sealed record ObservedBalanceReviewDto(
    Guid FundAccountId,
    string AccountName,
    string ProviderId,
    ObservedBalanceReviewStatus Status,
    string Currency,
    DateTimeOffset ObservedAtUtc,
    DateOnly AsOfDate,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Cash,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Securities,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Total,
    IReadOnlyList<ObservedPositionDto> Positions,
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
    /// <summary>Whether this caller may accept. Set by the host after authorization.</summary>
    public bool CanAccept { get; init; }
}

/// <summary>Accepts exactly the observation and balance the operator reviewed.</summary>
public sealed record AcceptObservedBalanceRequest(string ReviewToken);
