using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed partial class StatementRunWorkflowService
{
    /// <summary>
    /// A changed journal or bank payment needs another comparison, never another delivery.
    /// Reuse the verified source bytes and canonical rows, with a distinct immutable run and
    /// casework authority. The caller holds the authorized statement report workflow lease.
    /// </summary>
    public async Task<StatementImportCommitResultDto?> RenewBankComparisonAsync(
        StatementImportCommitResultDto prior, StatementAccountingScope scope, string workflowId, CancellationToken ct = default)
    {
        if (prior.StatementPublication is not
            {
                Status: StatementPublicationStatus.Published,
                ReceiptId: Guid receipt, BatchId: Guid batch
            } published)
            return null;
        var original = await importStore.GetImportAsync(prior.RunId, ct).ConfigureAwait(false);
        var checkpoint = await _recoveryRepository.GetAsync(prior.RunId, ct).ConfigureAwait(false);
        if (original is null || checkpoint is not
            {
                Stage: StatementRunRecoveryStage.Completed,
                Status: StatementRunRecoveryStatus.Completed
            })
            return null;
        var import = original.Import;
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        if (import.BankReportWorkflowId is { } owner && owner != workflowId)
            throw new InvalidDataException("A different report workflow owns this bank statement comparison.");
        if (checkpoint.SchemaVersion != StatementRunRecoveryCheckpoint.CurrentSchemaVersion ||
            checkpoint.ImportId != prior.RunId || checkpoint.RunId != prior.RunId || import.ImportId != prior.RunId ||
            import.AccountingScope != scope || !Guid.TryParse(import.FundAccountId, out var accountId) ||
            accountId != published.AccountId || !Sha256Digest.FixedEquals(import.SourceFileHash, published.SourceDigest) ||
            (import.ExpectedBankStatementReceiptId is { } expected && expected != receipt))
            throw new InvalidDataException("The bank statement, retained comparison and authorized accounting scope disagree.");
        VerifyStageArtifact(checkpoint.ImportArtifact, HashImportArtifact(original), original.Rows.Count, "import");
        var verified = await LoadVerifiedMatchArtifactAsync(checkpoint, import, ct).ConfigureAwait(false);
        if (verified.BankStatementReceiptId is { } previous && previous != receipt)
            throw new InvalidDataException("The prior comparison is bound to a different bank receipt.");

        // Each scoped predecessor has exactly one create-once successor slot. Evidence
        // changes during an interrupted handoff cannot redirect its cases to another run.
        var bound = import with { ExpectedBankStatementReceiptId = receipt, BankReportWorkflowId = workflowId };
        var runId = SuccessorId(prior.RunId, receipt);
        var requestId = Sha256Digest.ComputeUtf8(
            $"bank-comparison-v1|{checkpoint.RequestFingerprintSha256}|{checkpoint.MatchArtifact!.Sha256}|{runId}");
        var gate = RunGates.GetOrAdd(runId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = await importStore.GetImportAsync(runId, ct).ConfigureAwait(false);
            var progress = await _recoveryRepository.GetAsync(runId, ct).ConfigureAwait(false);
            if (existing is null && progress is not null)
                throw new InvalidDataException("The retained bank comparison has lost its canonical source.");
            // Once a match is checkpointed, finish its exact evidence and obligations
            // first. Later changes are considered on the next authorized resume.
            InternalReconciliationPopulations? populations = null;
            if (progress is null || (progress.Stage < StatementRunRecoveryStage.Matched && progress.PendingBankMatch is null))
            {
                populations = await ReadPopulationsAsync(bound, ct).ConfigureAwait(false);
                if (populations.BankActivity is not { Current: true } bank || bank.ReceiptId != receipt ||
                    bank.BatchId != batch || bank.Revision != published.Revision || bank.Currency != published.Currency ||
                    bank.StatementDate != published.StatementDate ||
                    (bank.Movements.Count > 0 && populations.LedgerTransactions.Count == 0))
                    return null;
                if (existing is null && verified.BankEvidenceDigest is not null &&
                    Sha256Digest.FixedEquals(verified.BankEvidenceDigest, StatementRunComparisonEvidence.BankDigest(populations)))
                    return null;
            }
            var policy = await ResolveToleranceProfileAsync(import.ToleranceProfileId,
                PeriodEnd(import.StatementPeriodEnd, import.StatementDate), ct).ConfigureAwait(false);
            var comparison = bound with
            {
                ImportId = runId,
                DuplicateKey = runId,
                PriorBankRunId = prior.RunId,
                ImportedAtUtc = DateTimeOffset.UtcNow
            };
            var rows = original.Rows.Select(row => row with { ImportId = runId }).ToArray();
            if (existing is null)
            {
                var source = await importStore.ReadSourceEvidenceAsync(prior.RunId, ct).ConfigureAwait(false);
                await importStore.TrySaveImportWithSourceAsync(comparison, rows, source.Source, source.ParserInput, ct)
                    .ConfigureAwait(false);
            }
            var saved = existing ?? await importStore.GetImportAsync(runId, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("The new bank comparison did not retain its source.");
            var expectedImport = new BrokerStatementImportResult(
                comparison with { ImportedAtUtc = saved.Import.ImportedAtUtc }, rows);
            if (!StatementDurabilityHashing.FixedTimeEquals(HashImportArtifact(expectedImport), HashImportArtifact(saved)))
                throw new InvalidDataException("A conflicting comparison already exists for this bank evidence.");
            var renewed = await CompleteRetainedAsync(saved, policy, requestId, checkpoint.InputFingerprintSha256,
                populations, ct).ConfigureAwait(false);
            if (renewed.BankStatementReceiptId != receipt || renewed.BankEvidenceDigest is null ||
                (populations is not null && !Sha256Digest.FixedEquals(renewed.BankEvidenceDigest,
                    StatementRunComparisonEvidence.BankDigest(populations))))
                throw new InvalidDataException("The completed comparison no longer identifies the captured bank evidence.");
            return ForRenewedRun(prior, renewed);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await RetainFailureAsync(runId, requestId, checkpoint.InputFingerprintSha256, error, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private static string SuccessorId(string priorRunId, Guid receipt) =>
        Sha256Digest.ComputeUtf8($"bank-comparison-v1|{priorRunId}|{receipt:D}").ToUpperInvariant();

    private static StatementImportCommitResultDto ForRenewedRun(StatementImportCommitResultDto prior,
        StatementRunWorkflowResult result)
    {
        var links = StatementImportService.BuildReconciliationCaseLinks(result.Import.ImportId, result.Cases);
        return new(result.Import.ImportId, false, prior.RecordCount, prior.KindSummaries,
            result.Breaks.Count, result.Cases.Count, prior.RetainedSourcePath, prior.RetainedCanonicalPath,
            "Imported", "Review the current bank comparison and complete the linked casework.")
        {
            StatementPublication = prior.StatementPublication,
            RetainedCanonicalEvidencePath = prior.RetainedCanonicalEvidencePath,
            BreakIds = result.Breaks.Select(item => item.BreakId).Order(StringComparer.Ordinal).ToArray(),
            CaseIds = links.Select(item => item.CaseId).ToArray(),
            ReconciliationCaseRoutes = links.Select(item => item.Route).ToArray(),
            ReconciliationCaseLinks = links,
            ReviewId = prior.ReviewId,
            RowOutcomes = prior.RowOutcomes,
            OutcomesRoute = prior.OutcomesRoute,
            TotalRows = prior.TotalRows
        };
    }
}
