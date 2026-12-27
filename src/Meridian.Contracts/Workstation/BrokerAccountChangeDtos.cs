using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>What kind of difference there is between two consecutive broker account reports.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrokerAccountChangeKindDto>))]
public enum BrokerAccountChangeKindDto
{
    /// <summary>The broker reported a different value and the direction is not judged here.</summary>
    Changed = 0,
    /// <summary>The broker now reports less permission: a block, a lower level or a new restriction.</summary>
    Narrowed = 1,
    /// <summary>The broker now reports more permission: a block lifted, a higher level or a restriction gone.</summary>
    Widened = 2,
    /// <summary>The earlier report carried the value and the later one does not. Not the same as "no" or zero.</summary>
    StoppedReporting = 3,
    /// <summary>The later report carries a value the earlier one did not.</summary>
    StartedReporting = 4,
    /// <summary>Reported figures put the account below its maintenance requirement now, and did not in the earlier report or gave no comparable figure.</summary>
    FellBelowMaintenance = 5,
    /// <summary>Reported figures put the account below its maintenance requirement before and at or above it now.</summary>
    RecoveredAboveMaintenance = 6,
    /// <summary>The broker's figures showed no loan before and show one now.</summary>
    BorrowingStarted = 7,
    /// <summary>The broker's figures showed a loan before and show none now.</summary>
    BorrowingEnded = 8
}

/// <summary>One difference between two consecutive broker account reports.</summary>
/// <param name="Subject">What changed, in the broker report's own terms (for example "Trading block").</param>
/// <param name="Previous">The earlier value as text. Null when the earlier report did not carry it.</param>
/// <param name="Current">The later value as text. Null when the later report does not carry it.</param>
/// <param name="NeedsAttention">
/// True when the later report is more restrictive, loses a figure, shows a new loan or a maintenance
/// shortfall, or changes something whose direction cannot be judged. It flags the row for reading;
/// it blocks nothing.
/// </param>
public sealed record BrokerAccountChangeDto(
    string Subject,
    BrokerAccountChangeKindDto Kind,
    string? Previous,
    string? Current,
    bool NeedsAttention,
    string Summary);

/// <summary>
/// What differed between two consecutive retained reports for one linked broker account.
/// </summary>
/// <remarks>
/// Both ends are the broker's own statements at their own times. The change happened at the broker
/// at some point after <see cref="PreviousConfirmedAt"/> and no later than <see cref="ReportedAt"/>;
/// Meridian did not observe the moment. A value that changed and changed back between two syncs was
/// never seen and is not here.
/// </remarks>
/// <param name="PreviousReportedAt">When the earlier condition was first reported.</param>
/// <param name="PreviousConfirmedAt">The last report that still showed the earlier condition.</param>
/// <param name="ReportedAt">The first report that showed the later condition.</param>
/// <param name="CurrentReadComplete">
/// Whether the broker certified the later read complete. A "not blocked" value in a read that was
/// not certified complete may have been filled by the adapter and is not relied on.
/// </param>
public sealed record BrokerAccountStateTransitionDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string? ConnectionId,
    string Environment,
    string? Currency,
    DateTimeOffset PreviousReportedAt,
    DateTimeOffset PreviousConfirmedAt,
    DateTimeOffset ReportedAt,
    bool CurrentReadComplete,
    bool NeedsAttention,
    IReadOnlyList<BrokerAccountChangeDto> Changes);

/// <summary>How much report history is retained for one linked broker account.</summary>
/// <param name="RetainedConditionCount">
/// Distinct conditions retained for the account's current link. One means a report is retained and
/// nothing has differed since. Zero means no answered report is retained yet.
/// </param>
/// <param name="EarliestReportedAt">The first retained report. Changes before it are not known.</param>
/// <param name="LatestConfirmedAt">The last report compared. Changes after it are not known.</param>
/// <param name="HistoryReadable">False when the retained history exists and could not be read. Its changes are unknown, not absent.</param>
/// <param name="EarlierHistoryDropped">True when older conditions were dropped to keep the history within its limit.</param>
public sealed record BrokerAccountChangeCoverageDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string Environment,
    int RetainedConditionCount,
    DateTimeOffset? EarliestReportedAt,
    DateTimeOffset? LatestConfirmedAt,
    bool HistoryReadable,
    bool EarlierHistoryDropped);

/// <summary>
/// What changed in each linked broker account's reported permissions, restrictions and margin
/// condition between retained syncs, newest first, with how far back each account's history goes.
/// </summary>
/// <remarks>
/// Read from retained sync evidence. No broker is contacted. It authorizes nothing and no control
/// reads it: order admission and the risk rules apply their own checks.
/// </remarks>
/// <param name="AttentionCount">Transitions in <see cref="Transitions"/> flagged for reading.</param>
/// <param name="AccountsWithUnreadableHistory">Accounts whose retained history could not be read.</param>
/// <param name="TotalTransitionCount">Transitions retained. Greater than the number in <see cref="Transitions"/> when only the newest are returned.</param>
public sealed record BrokerAccountChangeLogDto(
    DateTimeOffset GeneratedAt,
    int RetainedConditionLimit,
    int AttentionCount,
    int AccountsWithUnreadableHistory,
    int TotalTransitionCount,
    IReadOnlyList<BrokerAccountStateTransitionDto> Transitions,
    IReadOnlyList<BrokerAccountChangeCoverageDto> Accounts,
    IReadOnlyList<string> Notes);
