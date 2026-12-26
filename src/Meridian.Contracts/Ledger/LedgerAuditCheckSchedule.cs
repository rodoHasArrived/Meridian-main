namespace Meridian.Contracts.Ledger;

/// <summary>What a schedule needs to decide whether a full ledger audit check is due.</summary>
/// <param name="Latest">The result that decides whether posting is blocked, or null before the first check.</param>
/// <param name="NewJournals">Journals posted after the ones <paramref name="Latest"/> covered.</param>
public sealed record LedgerAuditCheckProgress(LedgerAuditCheckResult? Latest, long NewJournals);

/// <summary>When full ledger audit checks run between period changes.</summary>
/// <param name="Interval">The longest time between two checks.</param>
/// <param name="NewJournals">Journals posted since the latest check that start another early. Zero turns this off.</param>
public sealed record LedgerAuditCheckSchedule(TimeSpan Interval, int NewJournals)
{
    public const int DefaultIntervalHours = 24;
    public const int DefaultNewJournals = 1000;

    // A check that is due starts within minutes. Later than this, something is stopping it.
    private static readonly TimeSpan OverdueAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// A schedule from configured values. Full checks cannot be turned off, so an interval of less
    /// than one hour means the default.
    /// </summary>
    public static LedgerAuditCheckSchedule Create(int intervalHours, int newJournals) => new(
        TimeSpan.FromHours(intervalHours >= 1 ? intervalHours : DefaultIntervalHours),
        newJournals >= 0 ? newJournals : DefaultNewJournals);

    /// <summary>What starts a check now, or null when none is due.</summary>
    public LedgerAuditCheckTrigger? GetDueTrigger(LedgerAuditCheckProgress progress, DateTimeOffset now)
    {
        if (progress.Latest is not { } latest || now - latest.StartedAtUtc >= Interval)
            return LedgerAuditCheckTrigger.Scheduled;
        // After a failure the journals past the break stay uncounted by any check, so counting them
        // would start one check after another.
        return NewJournals > 0 && latest.Succeeded && progress.NewJournals >= NewJournals
            ? LedgerAuditCheckTrigger.NewJournals
            : null;
    }

    /// <summary>Whether the latest check is older than this schedule allows, or there is none.</summary>
    public bool IsOverdue(LedgerAuditCheckResult? latest, DateTimeOffset now)
        => latest is null || now - latest.StartedAtUtc >= Interval + OverdueAfter;
}

/// <summary>The state of full ledger audit checks, for an operator.</summary>
/// <param name="IntervalHours">The longest time between two checks, in hours.</param>
/// <param name="NewJournalsLimit">New journals that start a check early; zero when that is off.</param>
/// <param name="NewJournals">Journals posted since the latest check.</param>
/// <param name="IsOverdue">Whether the latest check is older than the schedule allows.</param>
/// <param name="PostingBlocked">Whether the latest check failed, which blocks new postings.</param>
/// <param name="Latest">The latest result, or null before the first check.</param>
public sealed record LedgerAuditCheckStatusDto(
    double IntervalHours,
    int NewJournalsLimit,
    long NewJournals,
    bool IsOverdue,
    bool PostingBlocked,
    LedgerAuditCheckResultDto? Latest)
{
    public static LedgerAuditCheckStatusDto Create(
        LedgerAuditCheckSchedule schedule, LedgerAuditCheckProgress progress, DateTimeOffset now) => new(
        schedule.Interval.TotalHours,
        schedule.NewJournals,
        progress.NewJournals,
        schedule.IsOverdue(progress.Latest, now),
        progress.Latest is { Succeeded: false },
        progress.Latest is { } latest ? LedgerAuditCheckResultDto.Create(latest) : null);
}

/// <summary>One retained full check, for an operator.</summary>
/// <param name="CheckId">Identifies the result.</param>
/// <param name="Trigger">What started it: Scheduled, NewJournals, OnDemand or PeriodChange.</param>
/// <param name="RequestedBy">The user who asked for it, when there was one.</param>
/// <param name="StartedAtUtc">When it started.</param>
/// <param name="CompletedAtUtc">When its result was retained.</param>
/// <param name="Succeeded">Whether the whole ledger agreed with its audit chain.</param>
/// <param name="ChainedEvents">Audit events that verified, up to the break when there is one.</param>
/// <param name="FailureKind">The classification of a failure.</param>
/// <param name="FailedSequence">The audit event at which a failed check stopped, when known.</param>
/// <param name="Detail">What a failed check found.</param>
public sealed record LedgerAuditCheckResultDto(
    long CheckId,
    string Trigger,
    string? RequestedBy,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    bool Succeeded,
    long ChainedEvents,
    string? FailureKind,
    long? FailedSequence,
    string? Detail)
{
    public static LedgerAuditCheckResultDto Create(LedgerAuditCheckResult result) => new(
        result.CheckId, result.Trigger.ToString(), result.RequestedBy, result.StartedAtUtc, result.CompletedAtUtc,
        result.Succeeded, result.ChainedEvents, result.FailureKind, result.FailedSequence, result.Detail);
}
