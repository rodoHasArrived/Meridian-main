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
    DateTimeOffset? ClaimedAtUtc = null)
{
    /// <summary>The reconciliation case opened from this finding. Read from the case queue, never kept with the review.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrokerStatementCashCaseDto? Case { get; init; }
}

/// <summary>The reconciliation case opened for one entry, and where it stands now.</summary>
/// <param name="FindingDiffers">True when the case was opened from another review's reading, so its amounts may not be the ones shown.</param>
public sealed record BrokerStatementCashCaseDto(string CaseId, string Status, bool FindingDiffers = false);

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

/// <summary>
/// Review snapshots stay separate from statement-to-book casework and journal authority. A finding joins
/// casework only when an operator opens a case from it.
/// </summary>
public sealed record BrokerStatementCashQueueDto(
    string RunId,
    Guid FundAccountId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    IReadOnlyList<BrokerStatementCashReviewSummaryDto> Reviews,
    BrokerStatementCashReviewDto? Selected,
    bool CanInvestigate)
{
    /// <summary>True when this caller may open a reconciliation case from a finding on this host.</summary>
    public bool CanCreateCase { get; init; }
}

public sealed record BrokerStatementCashInvestigationDto(string ReviewId, string RowId);

/// <summary>Opens a case from one finding. The host builds the case from its own retained review.</summary>
public sealed record BrokerStatementCashCaseRequestDto(string ReviewId, string RowId);
