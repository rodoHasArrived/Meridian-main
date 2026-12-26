using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed partial class FinancialImportBatchService
{
    /// <summary>
    /// Reserve the validated selection before calling the existing durable report workflow.
    /// A stopped process can repeat the identical command from Publishing or Interrupted.
    /// No batch row becomes current until both the reporting and Operations identities exist.
    /// </summary>
    public async Task<FinancialImportBatch> PublishAsync(FinancialImportSubject subject, Guid id, long version,
        string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        subject = await AuthorizeAsync(subject, ct).ConfigureAwait(false);
        var journal = await ReadAsync(store, subject.AccountKey, ct).ConfigureAwait(false);
        var priorAttempt = journal.Batches.SingleOrDefault(b => b.BatchId == id && b.Subject == subject);
        if (priorAttempt is { Status: FinancialBatchStatus.Accepted }
            && (priorAttempt.Version == version || priorAttempt.History.Any(h => h.Status == FinancialBatchStatus.Publishing && h.Version == version + 1)))
            return priorAttempt;
        var batch = journal.Get(subject, id, version);
        if (batch.Status is not (FinancialBatchStatus.Complete or FinancialBatchStatus.Interrupted or FinancialBatchStatus.Publishing)
            || batch.Assessment is not { Findings.Length: 0 })
            throw new InvalidOperationException("Resolve coverage, row decisions and control totals before publishing.");
        if (journal.Batches.Any(b => b.BatchId != id && b.Status is FinancialBatchStatus.Publishing or FinancialBatchStatus.Interrupted
                && string.Equals(b.Subject.Institution, subject.Institution, StringComparison.OrdinalIgnoreCase)
                && string.Equals(b.Subject.ExternalAccountId, subject.ExternalAccountId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Recover the earlier publication for this provider account first.");

        await ReadSelectionAsync(store, batch, ct).ConfigureAwait(false);
        if (batch.Status == FinancialBatchStatus.Complete)
        {
            var (assessment, _) = await AssessAsync(journal, batch, batch.Assessment.Controls, ct).ConfigureAwait(false);
            if (FinancialImportJournal.Hash(assessment) != FinancialImportJournal.Hash(batch.Assessment))
                throw new InvalidOperationException("The retained statement population changed. Validate this batch again.");
        }

        var pending = batch.Next(FinancialBatchStatus.Publishing, actor,
            batch.Status == FinancialBatchStatus.Complete ? "Publish" : "Recover", batch.Assessment.SelectionDigest);
        await SaveAsync(journal, pending, ct).ConfigureAwait(false);
        try
        {
            var old = journal.Batches.SingleOrDefault(b => b.BatchId == batch.Supersedes);
            var active = batch.Segments.Where(s => s.ReplacedBy == null).ToArray();
            var existing = active.Length == 1 && batch.Assessment.Excluded == 0
                ? active[0].Provider?.Receipt : null;
            var receipt = old is { Status: FinancialBatchStatus.Accepted } && old.Assessment?.PopulationId == batch.Assessment.PopulationId
                && old.Subject == subject
                ? old.Receipt!
                : existing ?? await IngestAsync(pending, ct).ConfigureAwait(false);
            return await FinishAsync(pending, receipt, actor, ct).ConfigureAwait(false);
        }
        catch
        {
            // The original error must reach the caller. If the store also failed, the durable
            // Publishing reservation is itself a valid recovery point.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await FinishAsync(pending, null, actor, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException
                or System.Data.Common.DbException or UnauthorizedAccessException)
            {
                // Recovery will recheck the immutable reservation and replay the same manifest.
            }
            throw;
        }
    }

    private async Task<FinancialImportReceipt> IngestAsync(FinancialImportBatch pending, CancellationToken ct)
    {
        var owner = pending.Subject;
        var authorization = owner.Authorization();
        var scope = authorization.AccountingScope;
        var command = new StatementFetchIngestionCommand(FinancialBatchManifest.Document(pending), ConnectorId,
            owner.SourceKind, owner.Institution, authorization.FundAccountId, owner.ExternalAccountId, owner.Start,
            owner.End, owner.ToleranceProfileId, FinancialBatchManifest.Publisher(pending), owner.TenantId, owner.CompanyId, scope);
        var result = await intake.IngestAsync(command, ct).ConfigureAwait(false);
        var expected = new StatementReconciliationAccountingScopeDto(scope.FundProfileId, scope.LedgerBookId,
            scope.AccountingPeriodId, scope.AsOfDate);
        if (result.AccountingScope != expected || result.OperationsWorkflowId is not Guid operations || operations == Guid.Empty
            || string.IsNullOrWhiteSpace(result.StatementReconciliationReportWorkflowId) || string.IsNullOrWhiteSpace(result.RunId)
            || result.RecordCount != pending.Assessment!.Included || result.QuarantinedRows.Count != 0)
            throw new InvalidDataException("The statement workflow did not confirm the full period selection and Operations receipt.");
        return new(result.RunId, operations, result.StatementReconciliationReportWorkflowId, result.ReconciliationRoute, DateTimeOffset.UtcNow, result.CloseHandoff);
    }

    private async Task<FinancialImportBatch> FinishAsync(FinancialImportBatch reservation,
        FinancialImportReceipt? receipt, string actor, CancellationToken ct)
    {
        var journal = await ReadAsync(store, reservation.Subject.AccountKey, ct).ConfigureAwait(false);
        var current = journal.Get(reservation.Subject, reservation.BatchId, reservation.Version);
        if (receipt is null)
            return await SaveAsync(journal, current.Next(FinancialBatchStatus.Interrupted, actor, "Retry required"), ct)
                .ConfigureAwait(false);

        var replaced = journal.Batches.SingleOrDefault(b => b.BatchId == reservation.Supersedes)
            ?.Next(FinancialBatchStatus.Superseded, actor, "Supersede", current.BatchId.ToString("D"));
        var accepted = current.Next(FinancialBatchStatus.Accepted, actor, "Accept", receipt.RunId) with { Receipt = receipt };
        return await SaveAsync(journal, accepted, ct, replaced).ConfigureAwait(false);
    }
}
