using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Reporting;
using Meridian.Storage.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Work always starts with the authenticated subject. No command accepts an arbitrary
/// file path, persisted canonical rows or caller-supplied financial status.
/// </summary>
public sealed partial class FinancialImportBatchService(
    IFinancialImportStore store,
    IStatementFetchIngestionAuthority intake,
    ICloseReadinessSubjectSource subjects,
    StatementImportService imports,
    IStatementFetchScheduleStore? schedules = null,
    StatementFetchCheckpointService? checkpoints = null,
    IReportingReleaseConsistencyGate? releaseGate = null)
{
    public const string ConnectorId = "financial-batch-v1";

    public async Task<FinancialImportBatch> CreateAsync(FinancialImportSubject subject, Guid batchId,
        Guid? supersedes, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (batchId == Guid.Empty)
            throw new ArgumentException("Batch identity is required.", nameof(batchId));
        subject = await AuthorizeAsync(subject, ct).ConfigureAwait(false);
        var journal = await ReadAsync(store, subject.AccountKey, ct).ConfigureAwait(false);
        var existing = journal.Batches.SingleOrDefault(b => b.BatchId == batchId);
        if (existing != null)
        {
            if (existing.Subject != subject || existing.Supersedes != supersedes)
                throw new InvalidOperationException("This batch identity already belongs to another delivery.");
            return existing;
        }

        var prior = journal.Batches.Where(b => b.Subject.SameSource(subject) && b.Status is not
            (FinancialBatchStatus.Superseded or FinancialBatchStatus.Cancelled)).ToArray();
        if (prior.Any(b => b.Status != FinancialBatchStatus.Accepted)
            || prior.SingleOrDefault()?.BatchId != supersedes)
            throw new InvalidOperationException("Resume the pending delivery or name the current accepted batch to replace it.");

        var batch = FinancialImportBatch.Create(batchId, subject, supersedes, actor);
        return await SaveAsync(journal, batch, ct).ConfigureAwait(false);
    }

    public async Task<FinancialImportBatch> CancelAsync(FinancialImportSubject subject, Guid id, long version,
        string actor, CancellationToken ct = default)
    {
        var (journal, batch) = await LoadAsync(subject, id, version, ct).ConfigureAwait(false);
        return await SaveAsync(journal, batch.Next(FinancialBatchStatus.Cancelled, actor, "Cancel"), ct).ConfigureAwait(false);
    }

    private async Task<FinancialImportSubject> AuthorizeAsync(FinancialImportSubject subject, CancellationToken ct, bool retained = false)
    {
        var normalized = subject.Normalize();
        var command = normalized.Authorization();
        var current = retained
            ? await intake.AuthorizeRetainedAsync(command, ct).ConfigureAwait(false)
            : await intake.AuthorizeAsync(command, ct).ConfigureAwait(false);
        var account = await subjects.GetSubjectAsync(normalized.Scope, ct).ConfigureAwait(false);
        if (current != command.AccountingScope || account?.Status != "Ready" || account.Scope != normalized.Scope)
            throw new UnauthorizedAccessException("Financial import account, entity or period authority changed.");
        return normalized;
    }

    private async Task<(FinancialImportJournal Journal, FinancialImportBatch Batch)> LoadAsync(
        FinancialImportSubject subject, Guid id, long version, CancellationToken ct, bool retained = false)
    {
        subject = await AuthorizeAsync(subject, ct, retained).ConfigureAwait(false);
        var journal = await ReadAsync(store, subject.AccountKey, ct).ConfigureAwait(false);
        return (journal, journal.Get(subject, id, version));
    }

    internal static async Task<FinancialImportJournal> ReadAsync(IFinancialImportStore source, string key, CancellationToken ct)
    {
        var head = await source.ReadAsync(key, ct).ConfigureAwait(false);
        if (head is null)
            return new(0, []);
        var result = JsonSerializer.Deserialize<FinancialImportJournal>(head.Journal);
        if (result?.Revision != head.Revision || result.Batches is null ||
            result.Batches.Any(b => b.Subject.AccountKey != key || b.Version != b.History.LastOrDefault()?.Version
                || b.History[^1].Status != b.Status))
            throw new InvalidDataException("Financial import history is incomplete or does not match the selected account.");
        return result;
    }

    private async Task<FinancialImportBatch> SaveAsync(FinancialImportJournal journal, FinancialImportBatch batch,
        CancellationToken ct, FinancialImportBatch? replaced = null)
    {
        var batches = journal.Batches.Where(b => b.BatchId != batch.BatchId && b.BatchId != replaced?.BatchId).Append(batch);
        if (replaced != null)
            batches = batches.Append(replaced);
        var next = new FinancialImportJournal(checked(journal.Revision + 1), batches.ToArray());
        var payload = JsonSerializer.SerializeToUtf8Bytes(next);

        // Match the outermost close/reopen gate. No provider call, report workflow or queue
        // lease runs here. Recheck after waiting, before the store takes its account write lock.
        var period = batch.Subject.Authorization().AccountingScope.AccountingPeriodId;
        await using var lease = releaseGate == null ? null
            : await releaseGate.AcquireAsync(period.ToString("D"), ct).ConfigureAwait(false);
        await AuthorizeAsync(batch.Subject, ct).ConfigureAwait(false);
        if (!await store.PublishAsync(batch.Subject.AccountKey, journal.Revision, payload, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException("The financial account changed. Refresh the batch before continuing.");
        return batch;
    }
}
