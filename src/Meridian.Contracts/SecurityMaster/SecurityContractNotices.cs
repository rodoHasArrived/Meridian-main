using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>What a declared term date asks the holder to notice before it passes.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityNoticeDateRole>))]
public enum SecurityNoticeDateRole
{
    /// <summary>The first day a futures holder can be assigned delivery.</summary>
    FirstNotice,

    /// <summary>The last day the contract trades.</summary>
    LastTrade,

    /// <summary>The day the contract or guarantee expires.</summary>
    Expiry,

    /// <summary>An issuer call: the last day notice can be given, or the call date when no notice terms are recorded.</summary>
    Call,

    /// <summary>A holder put or mandatory tender: the last day to elect, or the put date when no notice terms are recorded.</summary>
    Put,

    /// <summary>The day a non-deliverable forward's settlement rate is observed.</summary>
    Fixing
}

/// <summary>One date that needs attention. It is a reading of recorded terms, never an instruction.</summary>
/// <param name="NoticeDate">The date to act by; the contract date itself once <paramref name="DeadlineElapsed"/> is true.</param>
/// <param name="ContractDate">The contractual event the notice concerns; equal to <paramref name="NoticeDate"/> when the terms state no separate notice.</param>
/// <param name="DeadlineElapsed">The last notice day has passed but the event itself has not. Such a notice stays listed until the event, even beyond the requested window.</param>
/// <param name="FieldPath">The recorded term the date came from.</param>
public sealed record SecurityContractNoticeDto(
    Guid SecurityId,
    string DisplayName,
    string AssetClass,
    string? PrimaryIdentifier,
    SecurityNoticeDateRole Kind,
    DateOnly NoticeDate,
    DateOnly ContractDate,
    int DaysAway,
    bool DeadlineElapsed,
    string FieldPath);

/// <summary>A security whose declared notice terms could not be turned into dates.</summary>
public sealed record SecurityContractNoticeGapDto(Guid SecurityId, string DisplayName, string AssetClass, string Reason);

/// <summary>
/// Notice dates falling from <paramref name="AsOf"/> through <paramref name="Through"/>, with an explicit
/// statement of which dates are covered and which are not, so an empty list is not read as "nothing due".
/// </summary>
/// <param name="AccountId">The account whose recorded positions limited the list; null when every active security was read.</param>
/// <param name="HoldingsAsOf">The date of the position statement used; null without one.</param>
/// <param name="UnidentifiedHoldings">Held positions with no Security Master identity, which this list cannot see.</param>
public sealed record SecurityContractNoticeListDto(
    DateOnly AsOf,
    DateOnly Through,
    int Days,
    Guid? AccountId,
    DateOnly? HoldingsAsOf,
    int UnidentifiedHoldings,
    int SecuritiesRead,
    IReadOnlyList<SecurityContractNoticeDto> Notices,
    IReadOnlyList<SecurityContractNoticeGapDto> Unresolved,
    IReadOnlyList<string> Covered,
    IReadOnlyList<string> NotCovered);

/// <summary>Reads the notice list. Read-only: it records no notice and exercises nothing.</summary>
public interface ISecurityContractNoticeService
{
    const int DefaultDays = 30;
    const int MaxDays = 180;

    /// <summary>
    /// The notices due from <paramref name="asOf"/>. With <paramref name="accountId"/>, only securities in
    /// that account's latest recorded position statement; null when the account has none.
    /// </summary>
    Task<SecurityContractNoticeListDto?> ListAsync(DateOnly asOf, int days = DefaultDays, Guid? accountId = null, CancellationToken ct = default);
}
