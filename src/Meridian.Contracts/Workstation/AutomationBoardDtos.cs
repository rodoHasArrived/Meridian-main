using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>What a schedule does. The workstation links each kind to the page that owns it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AutomationKindDto>))]
public enum AutomationKindDto
{
    Backfill,
    Report,
    StatementFetch,
    ArchiveMaintenance,
    AccrualJournal,
    FundFeeJournal,
    DepreciationJournal,
    RecurringJournal,
    MonthlyJournal,
    DailyValuation,
    BondRecheck,
    DiscoveryScreen,
    ProviderLedgerReconciliation
}

/// <summary>Where a schedule stands. <see cref="Unknown"/> is used when its records cannot say.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AutomationStateDto>))]
public enum AutomationStateDto
{
    Unknown,
    OnSchedule,
    Due,
    Running,
    Missed,
    Blocked,
    Failed,
    Paused,
    Ended
}

/// <summary>One schedule, read from the service that owns it.</summary>
/// <param name="LastSuccessUtc">Last run that succeeded, or null when none is recorded.</param>
/// <param name="LastResult">The last recorded result in words.</param>
/// <param name="NextRunUtc">When it is next due, or null when it is paused, ended or not yet known.</param>
/// <param name="Detail">Why it is blocked, missed, failed or unknown.</param>
public sealed record AutomationScheduleDto(
    string Id,
    string Name,
    AutomationKindDto Kind,
    AutomationStateDto State,
    DateTimeOffset? LastSuccessUtc,
    string LastResult,
    DateTimeOffset? NextRunUtc,
    string? Detail = null);

/// <summary>Whether one source of schedules could be read.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AutomationSourceStateDto>))]
public enum AutomationSourceStateDto
{
    Read,
    Unavailable,
    NotPermitted
}

/// <summary>One source of schedules. An unread source is named, because it is not the same as having no schedules.</summary>
/// <param name="ScheduleCount">Schedules read, or null when the source was not read.</param>
/// <param name="MissedRule">When a schedule from this source is marked missed.</param>
public sealed record AutomationSourceDto(
    string Id,
    string Name,
    AutomationSourceStateDto State,
    int? ScheduleCount,
    string MissedRule,
    string? Detail = null);

/// <summary>Every schedule the caller may see, and every source that could not be read.</summary>
/// <param name="NotIncluded">Background work Meridian runs that this board does not list.</param>
public sealed record AutomationBoardDto(
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<AutomationSourceDto> Sources,
    IReadOnlyList<AutomationScheduleDto> Schedules,
    IReadOnlyList<string> NotIncluded);
