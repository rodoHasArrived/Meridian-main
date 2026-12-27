using System.Text.Json.Serialization;

namespace Meridian.Contracts.Reconciliation;

/// <summary>Signed, native cash observations. A missing leg is never a zero.</summary>
public sealed record BrokerStatementCashLegDto(
    string? TransactionId,
    string ActivityType,
    string Currency,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Amount,
    DateOnly Date,
    string? Symbol = null,
    int? SourceRow = null,
    DateOnly? SettlementDate = null,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? FeesCommission = null,
    DateTimeOffset? PostedAt = null);

public sealed record BrokerStatementCashRowDto(
    string RowId,
    string Classification,
    string MatchBasis,
    BrokerStatementCashLegDto? Statement,
    BrokerStatementCashLegDto? Broker,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? BrokerMinusStatement,
    string NextAction,
    string? Investigator = null,
    DateTimeOffset? ClaimedAtUtc = null);

public sealed record BrokerStatementCashReviewSummaryDto(
    string ReviewId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset BrokerRetrievedAt,
    int MatchedCount,
    int OpenCount);

public sealed record BrokerStatementCashReviewDto(
    BrokerStatementCashReviewSummaryDto Summary,
    string ProviderId,
    Guid LinkId,
    string StatementHash,
    string BrokerHash,
    DateTimeOffset BrokerCapturedAt,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<BrokerStatementCashRowDto> Rows);

/// <summary>Review snapshots stay separate from statement-to-book casework and journal authority.</summary>
public sealed record BrokerStatementCashQueueDto(
    string RunId,
    Guid FundAccountId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    IReadOnlyList<BrokerStatementCashReviewSummaryDto> Reviews,
    BrokerStatementCashReviewDto? Selected,
    bool CanInvestigate);

public sealed record BrokerStatementCashInvestigationDto(string ReviewId, string RowId);
