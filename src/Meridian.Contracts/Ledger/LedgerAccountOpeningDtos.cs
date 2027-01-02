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
/// <param name="LedgerBookId">Book used for this review and the resulting journals.</param>
/// <param name="BookName">Display name of the selected book.</param>
/// <param name="Currency">Book currency for every amount in the review.</param>
/// <param name="Accounts">Accounts that belong to the owner of the book.</param>
/// <param name="AccountId">Selected account, if any.</param>
/// <param name="StatementDate">Last day already covered by the opening, once selected.</param>
/// <param name="LotFileId">The retained stage used for this preview. A receipt comes from journals alone.</param>
/// <param name="StatementDates">Dates with an accepted statement for the chosen account, newest first.</param>
/// <param name="LotFiles">Recent ready files for the date, including an older selected file once verified.</param>
/// <param name="Review">Preview or posted receipt, absent while selecting the required inputs.</param>
/// <param name="CanPost">Whether this caller may post. Set by the host after authorization.</param>
/// <param name="LotFileListIncomplete">Older or unreadable files may be absent. Omitted when no list was read.</param>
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
    bool CanPost = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? LotFileListIncomplete = null);

public sealed record LedgerAccountOpeningAccountDto(Guid AccountId, string DisplayName, string? Institution);

public sealed record LedgerAccountOpeningLotFileDto(
    string LotFileId, string FileName, string? ExternalAccount, DateTimeOffset StagedAtUtc, string StagedBy);

/// <param name="Status">Only a ready review may be submitted. A posted review is a receipt.</param>
/// <param name="OpeningDate">Effective date in the book, the day after the statement.</param>
/// <param name="Cash">Cash in book currency, absent if the balance is unknown.</param>
/// <param name="SecuritiesCost">Cost of the lots in this review. When blocked, this may be a partial subtotal.</param>
/// <param name="Total">Cash plus the reviewed lot costs, when cash is known. A blocked review has no confirmed opening total.</param>
/// <param name="Positions">Checks against the statement in a preview, original journal quantities in a receipt.</param>
/// <param name="Lots">Parts to post or parts actually posted, with original dates and costs.</param>
/// <param name="Blockers">Reasons the review cannot post, empty unless it is blocked.</param>
/// <param name="Notes">Additional context, including when a repeated request returns an existing opening.</param>
/// <param name="SelfAttested">The person posting also prepared a source. A blocked review has no posting attestation.</param>
/// <param name="Attestation">A preview until the opening posts. A posted review reports the retained attestation.</param>
/// <param name="ReviewToken">Identifies exactly what was reviewed; present only when it can post.</param>
/// <param name="Posted">Original opening journal and posting information, only in a receipt.</param>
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

/// <param name="Symbol">Holding label from the review or acquisition journal.</param>
/// <param name="Name">Statement description, when available.</param>
/// <param name="StatementQuantity">Null in a posted receipt or when a statement does not list the holding.</param>
/// <param name="LotQuantity">Null when no lot is stated for the holding.</param>
/// <param name="Cost">Available lot cost in book currency. It may be incomplete in a blocked review.</param>
/// <param name="Lots">Source lots in a preview, posted acquisition parts in a receipt.</param>
/// <param name="Matches">In a receipt this denotes original acceptance. The journals cannot supply a fresh comparison.</param>
public sealed record LedgerAccountOpeningPositionDto(
    string Symbol, string? Name, string? StatementQuantity, string? LotQuantity, string? Cost, int Lots, bool Matches);

/// <summary>
/// One lot as it is posted. A lot whose cost does not divide evenly is posted in parts.
/// A posted part links to its acquisition journal in the receipt's period. A preview has no journal.
/// </summary>
public sealed record LedgerAccountOpeningLotDto(
    string Symbol, string LotId, DateOnly AcquiredDate, DateOnly HoldingPeriodStart, string Quantity, string Cost,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? JournalEntryId = null);

public sealed record LedgerAccountOpeningPostedDto(
    Guid JournalEntryId, Guid PeriodId, DateTimeOffset PostedAtUtc, string? PostedBy, int Journals);

/// <summary>Posts exactly the opening the operator reviewed.</summary>
public sealed record PostLedgerAccountOpeningRequest(
    Guid AccountId, DateOnly StatementDate, string? LotFileId, string ReviewToken);
