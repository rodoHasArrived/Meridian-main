using System.Globalization;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Microsoft.Extensions.Logging;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

public sealed record StatementFetchAuthorizationCommand(
    string TenantId,
    string CompanyId,
    string FundAccountId,
    string ExternalAccountId,
    string SourceInstitution,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    StatementAccountingScope AccountingScope);

public sealed record StatementFetchIngestionCommand(
    StatementSourceDocument Document,
    string ConnectorId,
    string SourceKind,
    string SourceInstitution,
    string FundAccountId,
    string ExternalAccountId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string? ToleranceProfileId,
    string ImportedBy,
    string TenantId,
    string CompanyId,
    StatementAccountingScope AccountingScope)
{
    public StatementFetchAuthorizationCommand ToAuthorizationCommand()
        => new(
            TenantId,
            CompanyId,
            FundAccountId,
            ExternalAccountId,
            SourceInstitution,
            PeriodStart,
            PeriodEnd,
            AccountingScope);
}

/// <summary>
/// Compatibility seam used by the connector scheduler to reauthorize retained account ownership
/// before provider access and then enter the existing statement reconciliation report workflow.
/// Implementations must not commit through a parallel import path.
/// </summary>
public interface IStatementFetchIngestionAuthority
{
    /// <summary>
    /// The first open ledger period after <paramref name="command"/>'s, for the same authorized account
    /// and book, and the closed ones passed on the way. Each starts the day after the one before it ends.
    /// Names no open period when there is none, or the authority cannot look one up.
    /// </summary>
    Task<StatementPeriodSearch> FindNextPeriodAsync(StatementFetchAuthorizationCommand command, CancellationToken ct = default)
        => Task.FromResult(new StatementPeriodSearch(null, []));

    /// <summary>
    /// Whether <paramref name="command"/>'s own ledger period no longer accepts statements because it is
    /// closed. False when it is open, or the authority cannot tell.
    /// </summary>
    Task<bool> IsPeriodClosedAsync(StatementFetchAuthorizationCommand command, CancellationToken ct = default)
        => Task.FromResult(false);

    Task<StatementAccountingScope> AuthorizeAsync(
        StatementFetchAuthorizationCommand command,
        CancellationToken ct = default);

    /// <summary>Authorize retained evidence inspection only, including history after period close.</summary>
    Task<StatementAccountingScope> AuthorizeRetainedAsync(
        StatementFetchAuthorizationCommand command, CancellationToken ct = default)
        => AuthorizeAsync(command, ct);

    Task<StatementImportCommitResultDto> IngestAsync(
        StatementFetchIngestionCommand command,
        CancellationToken ct = default);
}

/// <summary>
/// Executes scheduled statement fetches: pulls the remote document through the connector,
/// delegates ingestion to the canonical statement reconciliation report workflow, and records the
/// run outcome on the schedule.
/// Downstream duplicate-key idempotency makes overlapping or repeated runs safe, so the
/// scheduler can be simple.
/// </summary>
public sealed class StatementFetchScheduleRunner(
    IStatementFetchScheduleStore scheduleStore,
    StatementImportService importService,
    IStatementFetchIngestionAuthority? ingestionAuthority = null,
    ILogger<StatementFetchScheduleRunner>? logger = null,
    StatementFetchCheckpointService? checkpoints = null)
{
    /// <summary>Runs every enabled, due schedule; failures are recorded per schedule, never thrown.</summary>
    public async Task<int> RunDueSchedulesAsync(DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        var schedules = await scheduleStore.ListAsync(ct).ConfigureAwait(false);
        var ran = 0;
        foreach (var schedule in schedules.Where(schedule => schedule.IsDue(nowUtc)))
        {
            ct.ThrowIfCancellationRequested();
            var (current, waiting) = await RollForwardAsync(schedule, nowUtc, ct).ConfigureAwait(false);
            if (current is null)
                continue;
            await RunScheduleCoreAsync(current, nowUtc, ct, waiting: waiting).ConfigureAwait(false);
            ran++;
        }

        return ran;
    }

    // Moves an opted-in schedule to the next open ledger period, past any that are already closed. Until
    // one exists, or when it cannot be read, the schedule keeps its current period; the run then
    // reauthorizes whichever it has. Null means nothing runs: the operator deleted or changed the schedule
    // since it was listed, or its period is closed and it is recorded as waiting for an open one. Waiting
    // says why a schedule that still runs could not move, when an operator has to resolve it.
    private async Task<(StatementFetchSchedule? Schedule, string? Waiting)> RollForwardAsync(StatementFetchSchedule schedule, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var ended = schedule.RollForward && schedule.PeriodEnd < DateOnly.FromDateTime(nowUtc.UtcDateTime);
        if (!ended || ingestionAuthority is null)
            return (schedule, null);
        try
        {
            EnsureAuthoritativeScope(schedule);
            using var tenantAuthority = FundScopeTenantAuthority.Enter(schedule.TenantId!, "statement-fetch-scheduler");
            var command = AuthorizationFor(schedule);
            // A closed period accepts no statement, so waiting for it to settle would never end.
            var closed = await ingestionAuthority.IsPeriodClosedAsync(command, ct).ConfigureAwait(false);
            if (!closed && !schedule.ReadyToRollForward)
                return (schedule, null);

            var next = await ingestionAuthority.FindNextPeriodAsync(command, ct).ConfigureAwait(false);
            IReadOnlyList<DateOnly> unfetched = schedule.ReadyToRollForward ? next.ClosedPeriodEnds : [command.PeriodEnd, .. next.ClosedPeriodEnds];
            if (next.Open is not null)
                return (await scheduleStore.AdvancePeriodAsync(schedule.ScheduleId, command.AccountingScope, next.Open, unfetched, ct).ConfigureAwait(false), null);
            var ambiguous = next.AmbiguousStart is { } start ? $"more than one ledger period starts on {Day(start)}" : null;
            if (!closed)
                return (schedule, ambiguous is null ? null : $"Waiting: {ambiguous}, so the schedule stays on the period ending {Day(command.PeriodEnd)}.");

            await scheduleStore.RecordFailureAsync(schedule.ScheduleId, command.AccountingScope, nowUtc,
                $"Waiting: the period ending {Day(command.PeriodEnd)} is closed and {ambiguous ?? "no open period follows it"}. {StatementFetchSchedule.DescribeUnfetched(unfetched)}".TrimEnd(), ct).ConfigureAwait(false);
            return (null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning("Statement fetch schedule {ScheduleId} could not move to its next period; failure type {FailureType}",
                schedule.ScheduleId, ex.GetType().Name);
            return (schedule, null);
        }
    }

    internal static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static StatementFetchAuthorizationCommand AuthorizationFor(StatementFetchSchedule schedule)
        => new(schedule.TenantId!, schedule.CompanyId!, schedule.FundAccountId, schedule.ExternalAccountId,
            schedule.SourceInstitution, schedule.PeriodStart!.Value, schedule.PeriodEnd!.Value, schedule.AccountingScope!);

    /// <summary>Runs one schedule immediately (operator "Run now"), due or not.</summary>
    public async Task<StatementImportCommitResultDto?> RunScheduleAsync(
        string scheduleId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var schedules = await scheduleStore.ListAsync(ct).ConfigureAwait(false);
        var schedule = schedules.FirstOrDefault(candidate =>
            string.Equals(candidate.ScheduleId, scheduleId?.Trim(), StringComparison.OrdinalIgnoreCase));
        return schedule is null
            ? null
            : (await RunScheduleCoreAsync(schedule, nowUtc, ct).ConfigureAwait(false)).Result;
    }

    /// <summary>
    /// Runs the exact tenant-scoped schedule already authorized by an endpoint or other caller.
    /// </summary>
    public async Task<StatementImportCommitResultDto?> RunScheduleAsync(
        StatementFetchSchedule schedule,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return (await RunScheduleCoreAsync(schedule, nowUtc, ct).ConfigureAwait(false)).Result;
    }

    /// <summary>
    /// Fetches the coverage period <paramref name="schedule"/> is scoped to. A refused backfill has no
    /// result and says why in words an operator can act on; the exception itself is only logged by type.
    /// </summary>
    public Task<(StatementImportCommitResultDto? Result, string? Refusal)> BackfillAsync(StatementFetchSchedule schedule, CancellationToken ct)
        => RunScheduleCoreAsync(schedule, DateTimeOffset.UtcNow, ct, backfill: true);

    private async Task<(StatementImportCommitResultDto? Result, string? Refusal)> RunScheduleCoreAsync(
        StatementFetchSchedule schedule, DateTimeOffset nowUtc, CancellationToken ct, bool backfill = false, string? waiting = null)
    {
        StatementFetchState? claim = null;
        string Outcome(string status) => waiting is null ? status : $"{status.TrimEnd('.')}. {waiting}";
        // Names the step in progress, so a failure can be explained without repeating its exception.
        var refusal = "The account, ledger book or period could not be authorized for a statement import. Check the account link and the ledger period.";
        try
        {
            EnsureAuthoritativeScope(schedule);

            // W9-GOV-008 criterion 2: this schedule retains and reauthorizes its tenant, but nothing
            // has ever made that tenant *ambient*, and the fund-scoped stores resolve the caller's
            // tenant from the ambient accessor — which is HTTP-backed and returns null out of request.
            // Once an unresolved tenant fails closed, every ledger read this run performs would be
            // refused despite the authority the schedule plainly holds. Declaring it here scopes those
            // reads to the same tenant the authorization below re-verifies, rather than exempting them.
            using var tenantAuthority = FundScopeTenantAuthority.Enter(
                schedule.TenantId!,
                "statement-fetch-scheduler");

            if (ingestionAuthority is null)
            {
                throw new InvalidOperationException(
                    "Statement reconciliation report ingestion authority is not registered.");
            }

            if (backfill && await ingestionAuthority.IsPeriodClosedAsync(AuthorizationFor(schedule), ct).ConfigureAwait(false))
                refusal = $"The period ending {Day(schedule.PeriodEnd!.Value)} is closed and accepts no new statement. Reopen it through accounting close, then backfill it.";

            var authorizedScope = await ingestionAuthority
                .AuthorizeAsync(AuthorizationFor(schedule), ct)
                .ConfigureAwait(false);
            if (!AccountingScopesEqual(authorizedScope, schedule.AccountingScope!))
            {
                throw new InvalidOperationException(
                    "Statement fetch schedule account authority changed before provider access.");
            }

            refusal = "The provider did not return a usable statement for this period. Check the provider connection and try again.";
            var periodStartUtc = new DateTimeOffset(
                schedule.PeriodStart!.Value,
                TimeOnly.MinValue,
                TimeSpan.Zero);
            var periodEndExclusiveUtc = new DateTimeOffset(
                schedule.PeriodEnd!.Value.AddDays(1),
                TimeOnly.MinValue,
                TimeSpan.Zero);
            var request = new StatementFetchRequest(schedule.ConnectorId, schedule.ExternalAccountId,
                Since: periodStartUtc, MappingProfileId: schedule.MappingProfileId,
                Datasets: StatementFetchDatasets.Activity, UntilExclusive: periodEndExclusiveUtc);
            StatementSourceDocument document;
            if (checkpoints == null)
                document = await importService.FetchDocumentAsync(request, ct).ConfigureAwait(false);
            else
            {
                claim = await checkpoints.ClaimAsync(schedule, backfill, ct).ConfigureAwait(false);
                (claim, document) = await checkpoints.RetrieveAsync(schedule, claim, request, ct).ConfigureAwait(false);
            }

            refusal = "The provider's statement was fetched, but its import did not finish. Refresh the coverage, and check whether this activity was already imported for the account.";
            var result = await ingestionAuthority.IngestAsync(
                    new StatementFetchIngestionCommand(
                        document,
                        schedule.ConnectorId,
                        schedule.SourceKind,
                        schedule.SourceInstitution,
                        schedule.FundAccountId,
                        schedule.ExternalAccountId,
                        schedule.PeriodStart!.Value,
                        schedule.PeriodEnd!.Value,
                        schedule.ToleranceProfileId,
                        backfill ? StatementImportService.BackfillActor : "statement-fetch-scheduler",
                        schedule.TenantId!,
                        schedule.CompanyId!,
                        authorizedScope),
                    ct)
                .ConfigureAwait(false);

            if (claim != null)
            {
                await checkpoints!.ImportedAsync(claim, schedule, result, ct).ConfigureAwait(false);
                claim = null;
            }
            var status = result.Duplicate
                ? "Duplicate: statement already imported for this period."
                : $"Imported run {result.RunId}: {result.RecordCount} record(s), {result.CaseCount} case(s).";
            await scheduleStore.RecordRunAsync(schedule.ScheduleId, schedule.AccountingScope, nowUtc, Outcome(status), ct).ConfigureAwait(false);
            return (result, null);
        }
        catch (StatementFetchInProgressException)
        {
            return (null, "Another fetch is in progress. Refresh the schedule before retrying.");
        }
        catch (OperationCanceledException)
        {
            if (claim != null)
                await checkpoints!.FailedAsync(claim, cancelled: true).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (claim != null)
                await checkpoints!.FailedAsync(claim, cancelled: false).ConfigureAwait(false);
            // ExternalAccountId can be an IBAN, bank id, or broker account number. Do not attach
            // either that value or a provider exception that may echo it to the application log.
            // The retained schedule id and stable exception type preserve correlation without
            // copying account data into diagnostics.
            logger?.LogWarning(
                "Scheduled statement fetch failed for schedule {ScheduleId} (connector {ConnectorId}); failure type {FailureType}",
                schedule.ScheduleId,
                schedule.ConnectorId,
                ex.GetType().Name);
            await scheduleStore.RecordFailureAsync(
                    schedule.ScheduleId,
                    schedule.AccountingScope,
                    nowUtc,
                    Outcome($"Failed: {ex.GetType().Name}"),
                    ct)
                .ConfigureAwait(false);
            // This message names no account and says what to do: the statement is retained and can be finished.
            return (null, ex is StatementSecurityMasterUnavailableException ? ex.Message : refusal);
        }
    }

    private static void EnsureAuthoritativeScope(StatementFetchSchedule schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule.TenantId)
            || string.IsNullOrWhiteSpace(schedule.CompanyId)
            || !schedule.PeriodStart.HasValue
            || !schedule.PeriodEnd.HasValue
            || schedule.PeriodEnd.Value < schedule.PeriodStart.Value
            || schedule.PeriodEnd.Value == DateOnly.MaxValue
            || schedule.AccountingScope is null
            || schedule.AccountingScope.AsOfDate != schedule.PeriodEnd.Value)
        {
            throw new InvalidOperationException(
                "Statement fetch schedule does not retain exact tenant, company, fund, book, and accounting-period authority. Edit and save the schedule before running it.");
        }
    }

    private static bool AccountingScopesEqual(
        StatementAccountingScope left,
        StatementAccountingScope right)
        => string.Equals(left.FundProfileId, right.FundProfileId, StringComparison.OrdinalIgnoreCase)
           && left.LedgerBookId == right.LedgerBookId
           && left.AccountingPeriodId == right.AccountingPeriodId
           && left.AsOfDate == right.AsOfDate;
}
