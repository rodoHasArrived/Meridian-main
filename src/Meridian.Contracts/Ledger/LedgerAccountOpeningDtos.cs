using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

[JsonConverter(typeof(JsonStringEnumConverter<LedgerAccountOpeningStatus>))]
public enum LedgerAccountOpeningStatus
{
    Ready,
    Blocked,
    Posted
}

/// <summary>
/// What can be opened in one ledger book and, once an account and statement are chosen, the opening
/// that would be posted. Amounts and quantities are plain decimal text.
/// </summary>
/// <param name="Accounts">Accounts that belong to the owner of the book.</param>
/// <param name="StatementDates">Dates with an accepted statement for the chosen account, newest first.</param>
/// <param name="LotFiles">Retained lot files stated for the chosen date.</param>
/// <param name="CanPost">Whether this caller may post. Set by the host after authorization.</param>
public sealed record LedgerAccountOpeningDto(
    Guid LedgerBookId,
    string BookName,
    string Currency,
    IReadOnlyList<LedgerAccountOpeningAccountDto> Accounts,
    Guid? AccountId,
    DateOnly? StatementDate,
    string? LotFileId,
    IReadOnlyList<DateOnly> StatementDates,
    IReadOnlyList<LedgerAccountOpeningLotFileDto> LotFiles,
    LedgerAccountOpeningReviewDto? Review,
    bool CanPost = false);

public sealed record LedgerAccountOpeningAccountDto(Guid AccountId, string DisplayName, string? Institution);

public sealed record LedgerAccountOpeningLotFileDto(
    string LotFileId, string FileName, string? ExternalAccount, DateTimeOffset StagedAtUtc, string StagedBy);

/// <param name="Blockers">Why the opening cannot post yet; empty unless it is blocked.</param>
/// <param name="Attestation">Who prepared and who posts, in words that stay with the journals.</param>
/// <param name="ReviewToken">Identifies exactly what was reviewed; present only when it can post.</param>
public sealed record LedgerAccountOpeningReviewDto(
    LedgerAccountOpeningStatus Status,
    DateOnly OpeningDate,
    string? Cash,
    string SecuritiesCost,
    string? Total,
    IReadOnlyList<LedgerAccountOpeningPositionDto> Positions,
    IReadOnlyList<LedgerAccountOpeningLotDto> Lots,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Notes,
    bool SelfAttested,
    string Attestation,
    string? ReviewToken,
    LedgerAccountOpeningPostedDto? Posted = null);

/// <param name="StatementQuantity">Null when the statement does not list the holding.</param>
/// <param name="LotQuantity">Null when no lot is stated for the holding.</param>
public sealed record LedgerAccountOpeningPositionDto(
    string Symbol, string? Name, string? StatementQuantity, string? LotQuantity, string? Cost, int Lots, bool Matches);

/// <summary>One lot as it is posted. A lot whose cost does not divide evenly is posted in parts.</summary>
public sealed record LedgerAccountOpeningLotDto(
    string Symbol, string LotId, DateOnly AcquiredDate, DateOnly HoldingPeriodStart, string Quantity, string Cost);

public sealed record LedgerAccountOpeningPostedDto(
    Guid JournalEntryId, Guid PeriodId, DateTimeOffset PostedAtUtc, string? PostedBy, int Journals);

/// <summary>Posts exactly the opening the operator reviewed.</summary>
public sealed record PostLedgerAccountOpeningRequest(
    Guid AccountId, DateOnly StatementDate, string? LotFileId, string ReviewToken);
