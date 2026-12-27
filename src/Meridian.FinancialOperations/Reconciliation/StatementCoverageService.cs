using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Resolves the accounting scope that owns an expected statement source. Returns <see langword="null"/>
/// when statement intake authority refuses the binding. <paramref name="retainedWorkflow"/> allows an
/// already-retained source to revalidate after the period closes.
/// </summary>
public delegate Task<StatementAccountingScope?> CoverageSourceScopeAuthorization(
    CoveragePeriod period, ExpectedSource source, bool retainedWorkflow, CancellationToken ct);

public sealed class StatementCoverageService(
    SourceCoverageStore store,
    CoverageSourceScopeAuthorization authorizeScope,
    IStatementRunWorkflowService runs,
    ICanonicalStatementStore canonical,
    IStatementRunMatchArtifactStore matches,
    IStatementRunRecoveryRepository recovery,
    StatementCanonicalEvidenceReader evidence,
    IStatementFetchScheduleStore schedules,
    FinancialImportReader? batchReader = null) : ISourceCoverageReader
{
    public async Task DeclareAsync(CoveragePeriod period, ExpectedSource source, string actor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (source.Dataset is not ("Activity" or "Positions" or "Cash") ||
            source.AccountId == Guid.Empty || string.IsNullOrWhiteSpace(source.ExternalAccountId)
            || string.IsNullOrWhiteSpace(source.Institution) || source.Start > source.End
            || source.DeadlineUtc == default || source.Start < period.PeriodStart || source.End > period.Scope.AsOfDate
            || (source.MappingFingerprint != null && !Sha256Digest.IsWellFormed(source.MappingFingerprint)))
            throw new ArgumentException("Invalid statement source, window, mapping or deadline.");
        if (await AuthorizeAsync(period, source, false, ct) != period.Scope)
            throw new InvalidOperationException("The selected period does not own this source.");
        var schedule = await ScheduleAsync(period, source, ct);
        if (source.ScheduleId != null && (schedule == null || source.Dataset != "Activity"))
            throw new InvalidOperationException("Select an activity schedule for the exact accounting scope.");
        await store.DeclareAsync(new(period, source, actor, DateTimeOffset.UtcNow, schedule?.ConnectorId,
            schedule?.MappingProfileId), ct);
    }

    private static bool Same(string left, string right) => string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private Task<StatementAccountingScope?> AuthorizeAsync(CoveragePeriod period, ExpectedSource source, bool retained, CancellationToken ct)
        => authorizeScope(period, source, retained, ct);

    // A rolling schedule leaves each period once it has settled, so it still stands for the periods
    // before the one it now holds, whether or not it still rolls. It is returned as it was for the coverage period, which makes a
    // backfill fetch that period.
    private async Task<StatementFetchSchedule?> ScheduleAsync(CoveragePeriod period, ExpectedSource source, CancellationToken ct)
    {
        if (source.ScheduleId == null)
            return null;
        var schedule = (await schedules.ListAsync(ct)).SingleOrDefault(s =>
            s.ScheduleId == source.ScheduleId && s.TenantId == period.TenantId && s.CompanyId == period.CompanyId
            && Guid.TryParse(s.FundAccountId, out var id) && id == source.AccountId
            && Same(s.ExternalAccountId, source.ExternalAccountId) && Same(s.SourceInstitution, source.Institution)
            && ((s.AccountingScope == period.Scope && s.PeriodStart == period.PeriodStart && s.PeriodEnd == period.Scope.AsOfDate)
                || HasRolledPast(s, period)));
        return schedule is null ? null : schedule with
        {
            PeriodStart = period.PeriodStart,
            PeriodEnd = period.Scope.AsOfDate,
            AccountingScope = period.Scope
        };
    }

    private static bool HasRolledPast(StatementFetchSchedule schedule, CoveragePeriod period)
        => schedule.RolledFrom <= period.PeriodStart && schedule.PeriodStart > period.Scope.AsOfDate
            && schedule.AccountingScope is { } scope && scope.FundProfileId == period.Scope.FundProfileId
            && scope.LedgerBookId == period.Scope.LedgerBookId;

    public async Task<CoverageSnapshot?> ReadAsync(CloseReadinessScopeDto scope, string? tenant, string? company, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(company)
            || !Guid.TryParse(scope.PeriodId, out var periodId) || scope.FundAccountId is not Guid account)
            return null;
        var register = await store.LoadAsync(ct);
        var expected = register.Expectations.Where(e => e.Period.TenantId == tenant && e.Period.CompanyId == company
            && e.Period.Scope.FundProfileId == scope.FundProfileId && e.Period.Scope.LedgerBookId == scope.LedgerBookId
            && e.Period.Scope.AccountingPeriodId == periodId).ToArray();
        if (expected.Length == 0)
            return null;
        var period = expected.Select(e => e.Period).Distinct().Single();
        var imports = await runs.ListImportsAsync(ct);
        var rows = new List<CoverageRow>();
        var now = DateTimeOffset.UtcNow;
        foreach (var item in expected)
        {
            var source = item.Source;
            var schedule = await ScheduleAsync(period, source, ct);
            var bound = await AuthorizeAsync(period, source, true, ct) == period.Scope &&
                (source.ScheduleId == null || (schedule != null && schedule.ConnectorId == item.ConnectorId
                    && schedule.MappingProfileId == item.MappingProfileId));
            var deliveries = new List<CoverageDelivery>();
            foreach (var import in imports.Where(i => i.AccountingScope == period.Scope &&
                Guid.TryParse(i.FundAccountId, out var id) && id == source.AccountId &&
                Same(i.ExternalAccountId, source.ExternalAccountId) && Same(i.SourceInstitution, source.Institution)))
            {
                var delivery = await DeliveryAsync(item, import, ct);
                if (delivery != null)
                    deliveries.Add(delivery);
            }
            rows.Add(SourceCoverage.Evaluate(item, deliveries, bound, now, register.Dispositions));
        }
        var snapshot = SourceCoverage.Snapshot(period, account, rows);
        if (!register.Snapshots.Any(s => s.Id == snapshot.Id))
            await store.RetainAsync(snapshot, ct);
        return snapshot;
    }

    private async Task<CoverageDelivery?> DeliveryAsync(CoverageExpectation item, CanonicalStatementImport import, CancellationToken ct)
    {
        var artifact = await evidence.ReadImportAsync(import, ct);
        if (artifact == null || (item.ConnectorId != null && artifact.ConnectorId != item.ConnectorId))
            return null;
        FinancialImportBatch? batch = null;
        if (artifact.ConnectorId == FinancialImportBatchService.ConnectorId)
        {
            if (batchReader == null)
                return null;
            batch = await batchReader.ActiveRunAsync(item, import.ImportId, ct).ConfigureAwait(false);
            if (batch == null)
                return null;
        }
        var records = artifact.Records.Where(r => r.Kind switch
        {
            StatementRecordKind.Position => item.Source.Dataset == "Positions",
            StatementRecordKind.CashBalance => item.Source.Dataset == "Cash",
            _ => item.Source.Dataset == "Activity"
        }).ToArray();
        var noActivity = item.Source.Dataset == "Activity" && batch?.Assessment is { Totals.Length: > 0 } controls
            && controls.Totals.All(t => t.Count == 0 && t.ReportedClosing.HasValue);
        if (records.Length == 0 && !noActivity)
            return null;
        var retained = await canonical.GetImportAsync(import.ImportId, ct);
        var match = await matches.GetAsync(import.ImportId, ct);
        var checkpoint = await recovery.GetAsync(import.ImportId, ct);
        var complete = retained?.Import == import && match != null && checkpoint != null
            && checkpoint.VerifiesCompletion(retained, match);
        if (item.ConnectorId != null)
        {
            complete &= import.ImportedBy is "statement-fetch-scheduler" or "statement-coverage-backfill";
            if (item.ConnectorId is "ib-flex" or "alpaca-activity")
                complete &= artifact.ReportedStart != null && artifact.ReportedEnd != null;
        }
        var cursors = artifact.ActivityCursors;
        if (item.Source.Dataset == "Activity")
            complete &= (item.ConnectorId == null || cursors.Count > 0)
                && cursors.All(c => c.IsComplete && c.PageCount > 0 && c.SourceRecordCount >= 0);
        if (artifact.ConnectorId == "alpaca-activity" && item.Source.Dataset == "Activity")
            complete &= cursors.Count == 1 && cursors[0].SourceRecordCount >= records.Length;
        return new(import.ImportId, artifact.ReportedStart ?? import.StatementPeriodStart, artifact.ReportedEnd ?? import.StatementPeriodEnd, import.ImportedAtUtc,
            import.ExecutedMappingFingerprint, Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
            {
                import.SourceFileHash,
                import.CanonicalArtifactHash,
                checkpoint?.MatchArtifact,
                cursors
            })), complete, artifact.ConnectorId,
            records.Select(r => r.ExternalTransactionId).OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id)).ToArray(),
            cursors.Sum(c => c.PageCount), cursors.LastOrDefault()?.LastEventId);
    }

    public async Task<StatementFetchSchedule> BackfillTargetAsync(CoverageSnapshot snapshot, string exceptionId, CancellationToken ct)
    {
        var row = snapshot.Rows.SingleOrDefault(r => r.Exceptions.Any(e => e.Id == exceptionId &&
            e.Disposition == null && e.Kind is "MissingAccount" or "Gap" or "IncompletePages" or "StaleSource"));
        if (row == null || row.Exceptions.Any(e => e.Kind == "ChangedMapping"))
            throw new InvalidOperationException("Refresh coverage and resolve mapping changes before backfill.");
        var schedule = await ScheduleAsync(snapshot.Period, row.Expectation.Source, ct);
        if (schedule == null || schedule.ConnectorId != row.Expectation.ConnectorId ||
            schedule.MappingProfileId != row.Expectation.MappingProfileId)
            throw new InvalidOperationException("A matching retained provider schedule is required.");
        return schedule;
    }
}
