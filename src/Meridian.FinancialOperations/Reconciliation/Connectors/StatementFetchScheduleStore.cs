using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Domain.Reconciliation;
using Meridian.Storage.Store;
using Microsoft.Extensions.Logging;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>A persisted scheduled-fetch configuration for a fetch-capable statement connector.</summary>
public sealed record StatementFetchSchedule(
    string ScheduleId,
    string ConnectorId,
    string ExternalAccountId,
    string FundAccountId,
    string SourceInstitution,
    string? MappingProfileId,
    string ToleranceProfileId,
    int CadenceHours,
    bool Enabled,
    DateTimeOffset? LastRunAtUtc = null,
    string? LastRunStatus = null,
    string SourceKind = "broker",
    DateTimeOffset? LastAttemptAtUtc = null,
    string? TenantId = null,
    string? CompanyId = null,
    DateOnly? PeriodStart = null,
    DateOnly? PeriodEnd = null,
    StatementAccountingScope? AccountingScope = null,
    bool RollForward = false,
    // Last day of each period this schedule left or passed without a settled fetch, oldest first. Null when
    // there is none.
    IReadOnlyList<DateOnly>? UnfetchedPeriodEnds = null,
    // How many more there were before the ones listed, which are bounded.
    int EarlierUnfetchedPeriods = 0,
    // First day of the earliest period this schedule has moved on from; null until it moves. It outlives
    // the RollForward setting, because the periods already left stay bound to this schedule.
    DateOnly? RolledFrom = null)
{
    /// <summary>
    /// Days after a period ends before a rolling schedule leaves it, so late and corrected activity
    /// for the period is still fetched into it.
    /// </summary>
    public const int RollForwardAfterDays = 3;

    /// <summary>How many periods without a settled fetch are named; earlier ones are counted.</summary>
    public const int NamedUnfetchedPeriods = 12;

    /// <summary>
    /// True when this schedule follows the ledger into its next period and has already fetched the
    /// current one successfully after it settled.
    /// </summary>
    public bool ReadyToRollForward =>
        RollForward && PeriodEnd is { } end && end < DateOnly.MaxValue.AddDays(-RollForwardAfterDays)
        && LastRunAtUtc is { } ran && DateOnly.FromDateTime(ran.UtcDateTime) >= end.AddDays(RollForwardAfterDays);

    /// <summary>
    /// What moves to new periods left unsettled. It stays through later runs and moves until a settled
    /// fetch of that period succeeds or an operator saves the schedule.
    /// </summary>
    [JsonIgnore]
    public string? RollForwardNote => DescribeUnfetched(UnfetchedPeriodEnds ?? [], EarlierUnfetchedPeriods);

    internal static string? DescribeUnfetched(IReadOnlyList<DateOnly> periodEnds, int earlier = 0)
    {
        earlier += Math.Max(0, periodEnds.Count - NamedUnfetchedPeriods);
        var named = string.Join(", ", periodEnds.TakeLast(NamedUnfetchedPeriods).Select(StatementFetchScheduleRunner.Day));
        return (periodEnds.Count, earlier) switch
        {
            (0, 0) => null,
            (1, 0) => $"The period ending {named} closed before a settled fetch; review its statement coverage.",
            (0, _) => $"{Count(earlier)} earlier period(s) closed before a settled fetch; review their statement coverage.",
            (_, 0) => $"The periods ending {named} closed before a settled fetch; review their statement coverage.",
            _ => $"The periods ending {named} and {Count(earlier)} earlier period(s) closed before a settled fetch; review their statement coverage."
        };

        static string Count(int count) => count.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The last outcome, and <see cref="RollForwardNote"/>.</summary>
    [JsonIgnore]
    public string? VisibleStatus => RollForwardNote is null ? LastRunStatus : $"{LastRunStatus} {RollForwardNote}".Trim();

    public DateTimeOffset? NextDueAtUtc =>
        !Enabled ? null : (LastAttemptAtUtc ?? LastRunAtUtc)?.AddHours(Math.Max(1, CadenceHours));

    public bool IsDue(DateTimeOffset nowUtc) =>
        Enabled && (NextDueAtUtc is null || NextDueAtUtc is { } due && due <= nowUtc);
}

public sealed record StatementFetchScheduleSnapshot(
    int Version,
    IReadOnlyList<StatementFetchSchedule> Schedules);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(StatementFetchScheduleSnapshot))]
internal sealed partial class StatementFetchScheduleJsonContext : JsonSerializerContext;

/// <summary>
/// Maintains statement fetch schedules and records their run and failure outcomes.
/// </summary>
public interface IStatementFetchScheduleStore
{
    Task<IReadOnlyList<StatementFetchSchedule>> ListAsync(CancellationToken ct = default);
    Task<StatementFetchSchedule> UpsertAsync(StatementFetchSchedule schedule, CancellationToken ct = default);
    Task<bool> DeleteAsync(string scheduleId, CancellationToken ct = default);

    /// <summary>
    /// Moves a rolling schedule to <paramref name="next"/> and clears its run history. Only the period,
    /// the run history, the record of where it moved from and the periods without a settled fetch change;
    /// <paramref name="unfetched"/> is added to those. Returns null, and changes nothing, when the schedule
    /// was deleted, disabled, told to stop rolling or moved to another scope since it was read.
    /// </summary>
    Task<StatementFetchSchedule?> AdvancePeriodAsync(
        string scheduleId,
        StatementAccountingScope expectedScope,
        StatementAccountingPeriod next,
        IReadOnlyList<DateOnly>? unfetched = null,
        CancellationToken ct = default);

    /// <summary>
    /// Records a successful run of <paramref name="scope"/>. When the schedule now holds another scope, the
    /// outcome says nothing about that one: it only settles the run's own period, if that one was left
    /// without a settled fetch and has settled since.
    /// </summary>
    Task RecordRunAsync(
        string scheduleId,
        StatementAccountingScope? scope,
        DateTimeOffset ranAtUtc,
        string status,
        CancellationToken ct = default);

    /// <summary>Records a failed run of <paramref name="scope"/>, under the same rule as a successful one.</summary>
    Task RecordFailureAsync(
        string scheduleId,
        StatementAccountingScope? scope,
        DateTimeOffset attemptedAtUtc,
        string status,
        CancellationToken ct = default);
}

/// <summary>
/// File-backed schedule store using the versioned-snapshot pattern with atomic writes.
/// Schedules drive the statement fetch scheduler; duplicate-key idempotency downstream
/// makes overlapping or repeated runs safe.
/// </summary>
public sealed class FileStatementFetchScheduleStore
    : JsonFileSnapshotStore<StatementFetchScheduleSnapshot>, IStatementFetchScheduleStore
{
    private const int SnapshotVersion = 1;

    private readonly ILogger<FileStatementFetchScheduleStore>? _logger;

    public FileStatementFetchScheduleStore(string dataRoot, ILogger<FileStatementFetchScheduleStore>? logger = null)
        : base(GetSnapshotPath(dataRoot), StatementFetchScheduleJsonContext.Default.StatementFetchScheduleSnapshot)
    {
        _logger = logger;
        Directory.CreateDirectory(Path.GetDirectoryName(SnapshotPath)!);
    }

    public Task<IReadOnlyList<StatementFetchSchedule>> ListAsync(CancellationToken ct = default)
        => ReadSnapshotAsync(static snapshot => snapshot.Schedules, ct);

    public async Task<StatementFetchSchedule> UpsertAsync(StatementFetchSchedule schedule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        Validate(schedule);
        var normalized = schedule with
        {
            ScheduleId = string.IsNullOrWhiteSpace(schedule.ScheduleId)
                ? Guid.NewGuid().ToString("N")
                : schedule.ScheduleId.Trim(),
            SourceKind = schedule.SourceKind.Trim().ToLowerInvariant(),
            TenantId = schedule.TenantId?.Trim(),
            CompanyId = schedule.CompanyId?.Trim(),
            LastRunAtUtc = null,
            LastRunStatus = null,
            LastAttemptAtUtc = null,
            UnfetchedPeriodEnds = null,
            EarlierUnfetchedPeriods = 0,
            RolledFrom = null
        };

        return await UpdateSnapshotAsync(snapshot =>
        {
            var existing = snapshot.Schedules.FirstOrDefault(candidate =>
                string.Equals(candidate.ScheduleId, normalized.ScheduleId, StringComparison.OrdinalIgnoreCase));
            var edited = existing is not null && KeepsPeriodsLeft(existing, normalized)
                ? normalized with { RolledFrom = existing.RolledFrom }
                : normalized;
            var retainedSchedule = existing is not null && HasSameRunAuthority(existing, normalized)
                ? edited with
                {
                    LastRunAtUtc = existing.LastRunAtUtc,
                    LastRunStatus = existing.LastRunStatus,
                    LastAttemptAtUtc = existing.LastAttemptAtUtc
                }
                : edited;

            var retained = snapshot.Schedules
                .Where(candidate => !string.Equals(candidate.ScheduleId, retainedSchedule.ScheduleId, StringComparison.OrdinalIgnoreCase))
                .Append(retainedSchedule)
                .OrderBy(static candidate => candidate.ScheduleId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return (new StatementFetchScheduleSnapshot(SnapshotVersion, retained), retainedSchedule);
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string scheduleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        return await UpdateSnapshotAsync(snapshot =>
        {
            var retained = snapshot.Schedules
                .Where(candidate => !string.Equals(candidate.ScheduleId, scheduleId.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return retained.Length == snapshot.Schedules.Count
                ? (snapshot, false)
                : (new StatementFetchScheduleSnapshot(SnapshotVersion, retained), true);
        }, ct).ConfigureAwait(false);
    }

    public Task<StatementFetchSchedule?> AdvancePeriodAsync(
        string scheduleId,
        StatementAccountingScope expectedScope,
        StatementAccountingPeriod next,
        IReadOnlyList<DateOnly>? unfetched = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expectedScope);
        ArgumentNullException.ThrowIfNull(next);
        return UpdateExistingAsync(
            scheduleId,
            existing => existing.Enabled && existing.RollForward && Equals(existing.AccountingScope, expectedScope),
            existing =>
            {
                var ends = (existing.UnfetchedPeriodEnds ?? []).Concat(unfetched ?? []).Distinct().Order().ToArray();
                var dropped = Math.Max(0, ends.Length - StatementFetchSchedule.NamedUnfetchedPeriods);
                var advanced = existing with
                {
                    PeriodStart = next.PeriodStart,
                    PeriodEnd = next.Scope.AsOfDate,
                    AccountingScope = next.Scope,
                    LastRunAtUtc = null,
                    LastRunStatus = null,
                    LastAttemptAtUtc = null,
                    UnfetchedPeriodEnds = ends.Length == 0 ? null : ends[dropped..],
                    EarlierUnfetchedPeriods = existing.EarlierUnfetchedPeriods + dropped,
                    RolledFrom = existing.RolledFrom ?? existing.PeriodStart
                };
                Validate(advanced);
                return advanced;
            },
            ct);
    }

    public Task RecordRunAsync(
        string scheduleId,
        StatementAccountingScope? scope,
        DateTimeOffset ranAtUtc,
        string status,
        CancellationToken ct = default)
        => UpdateExistingAsync(
            scheduleId,
            existing => Equals(existing.AccountingScope, scope) || SettlesPeriodLeft(existing, scope, ranAtUtc),
            existing => Equals(existing.AccountingScope, scope)
                ? existing with
                {
                    LastRunAtUtc = ranAtUtc,
                    LastAttemptAtUtc = ranAtUtc,
                    LastRunStatus = status
                }
                : existing with
                {
                    UnfetchedPeriodEnds = existing.UnfetchedPeriodEnds!.Where(end => end != scope!.AsOfDate).ToArray() is { Length: > 0 } left ? left : null
                },
            ct);

    // A fetch before the period settled can still miss late activity, so it does not settle the period.
    private static bool SettlesPeriodLeft(StatementFetchSchedule existing, StatementAccountingScope? scope, DateTimeOffset ranAtUtc)
        => scope is not null && existing.AccountingScope is { } current
            && current.FundProfileId == scope.FundProfileId && current.LedgerBookId == scope.LedgerBookId
            && existing.UnfetchedPeriodEnds?.Contains(scope.AsOfDate) == true
            && DateOnly.FromDateTime(ranAtUtc.UtcDateTime).DayNumber - scope.AsOfDate.DayNumber >= StatementFetchSchedule.RollForwardAfterDays;

    public Task RecordFailureAsync(
        string scheduleId,
        StatementAccountingScope? scope,
        DateTimeOffset attemptedAtUtc,
        string status,
        CancellationToken ct = default)
        => UpdateExistingAsync(
            scheduleId,
            existing => Equals(existing.AccountingScope, scope),
            existing => existing with
            {
                LastAttemptAtUtc = attemptedAtUtc,
                LastRunStatus = status
            },
            ct);

    // The check and the change happen under one snapshot update, so an operator's delete or edit in
    // between is never undone.
    private Task<StatementFetchSchedule?> UpdateExistingAsync(
        string scheduleId,
        Func<StatementFetchSchedule, bool> applies,
        Func<StatementFetchSchedule, StatementFetchSchedule> change,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        return UpdateSnapshotAsync<StatementFetchSchedule?>(snapshot =>
        {
            var existing = snapshot.Schedules.FirstOrDefault(candidate =>
                string.Equals(candidate.ScheduleId, scheduleId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing is null || !applies(existing))
            {
                return (snapshot, null);
            }

            var updated = change(existing);
            var retained = snapshot.Schedules
                .Select(candidate => ReferenceEquals(candidate, existing) ? updated : candidate)
                .ToArray();
            return (new StatementFetchScheduleSnapshot(SnapshotVersion, retained), updated);
        }, ct);
    }

    protected override StatementFetchScheduleSnapshot CreateEmptySnapshot() => new(SnapshotVersion, []);

    protected override StatementFetchScheduleSnapshot OnSnapshotLoaded(StatementFetchScheduleSnapshot snapshot)
    {
        if (snapshot.Version != SnapshotVersion)
        {
            throw new InvalidOperationException(
                $"Statement fetch schedule snapshot version {snapshot.Version} is not supported. Expected {SnapshotVersion}: {SnapshotPath}");
        }

        return snapshot;
    }

    protected override StatementFetchScheduleSnapshot HandleCorruptSnapshot(JsonException exception)
    {
        _logger?.LogWarning(exception, "Statement fetch schedule snapshot is not valid JSON: {Path}", SnapshotPath);
        throw new InvalidOperationException($"Statement fetch schedule snapshot is invalid: {SnapshotPath}", exception);
    }

    private static void Validate(StatementFetchSchedule schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule.ConnectorId)
            || string.IsNullOrWhiteSpace(schedule.ExternalAccountId)
            || string.IsNullOrWhiteSpace(schedule.FundAccountId)
            || string.IsNullOrWhiteSpace(schedule.SourceInstitution))
        {
            throw new InvalidDataException("Fetch schedules require a connector id, external account id, fund account id, and source institution.");
        }

        if (schedule.CadenceHours < 1)
        {
            throw new InvalidDataException("Fetch schedule cadence must be at least one hour.");
        }

        if (!string.Equals(schedule.SourceKind, "broker", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(schedule.SourceKind, "custodian", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Fetch schedule source kind must be broker or custodian.");
        }

        if (string.IsNullOrWhiteSpace(schedule.TenantId)
            || string.IsNullOrWhiteSpace(schedule.CompanyId)
            || !schedule.PeriodStart.HasValue
            || !schedule.PeriodEnd.HasValue
            || schedule.PeriodEnd.Value < schedule.PeriodStart.Value
            || schedule.PeriodEnd.Value == DateOnly.MaxValue
            || schedule.AccountingScope is null
            || schedule.AccountingScope.AsOfDate != schedule.PeriodEnd.Value)
        {
            throw new InvalidDataException(
                "Fetch schedules require tenant, company, an exact statement period, and resolved fund/book/period accounting scope.");
        }
    }

    // An edit keeps the periods already left while the schedule reads the same account into the same book
    // and is not moved back before them.
    private static bool KeepsPeriodsLeft(StatementFetchSchedule existing, StatementFetchSchedule updated)
        => HasSameSource(existing, updated)
           && updated.PeriodStart >= existing.RolledFrom
           && SameText(existing.AccountingScope?.FundProfileId, updated.AccountingScope?.FundProfileId)
           && existing.AccountingScope?.LedgerBookId == updated.AccountingScope?.LedgerBookId;

    private static bool HasSameSource(StatementFetchSchedule existing, StatementFetchSchedule updated)
        => SameText(existing.ExternalAccountId, updated.ExternalAccountId)
           && SameText(existing.FundAccountId, updated.FundAccountId)
           && SameText(existing.SourceInstitution, updated.SourceInstitution)
           && SameText(existing.TenantId, updated.TenantId)
           && SameText(existing.CompanyId, updated.CompanyId);

    private static bool HasSameRunAuthority(
        StatementFetchSchedule existing,
        StatementFetchSchedule updated)
        => HasSameSource(existing, updated)
           && SameText(existing.ConnectorId, updated.ConnectorId)
           && SameText(existing.MappingProfileId, updated.MappingProfileId)
           && SameText(existing.ToleranceProfileId, updated.ToleranceProfileId)
           && SameText(existing.SourceKind, updated.SourceKind)
           && existing.PeriodStart == updated.PeriodStart
           && existing.PeriodEnd == updated.PeriodEnd
           && Equals(existing.AccountingScope, updated.AccountingScope);

    private static bool SameText(string? left, string? right)
        => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string GetSnapshotPath(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        return Path.Combine(dataRoot, "reconciliation", "statement-fetch-schedules.json");
    }
}
