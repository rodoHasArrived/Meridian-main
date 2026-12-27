using Meridian.Contracts.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed partial class StatementRunWorkflowService
{
    private static BankReconciliationReview? MissingBankReview(CanonicalStatementImport import) =>
        import.ExpectedBankStatementReceiptId is { } receipt ? new(receipt, null, false, 0, 0, 0, 0) : null;

    public async Task<BankReconciliationReview?> GetBankReviewAsync(CanonicalStatementImport import, CancellationToken ct = default)
    {
        if (import.AccountingScope is null)
            return null;
        // Run lists only need the bank comparison, never a scan of all cases for each import.
        var artifact = await _matchArtifactStore.GetAsync(import.ImportId, ct).ConfigureAwait(false);
        if (artifact?.BankEvidenceDigest is null)
            return MissingBankReview(import);
        var checkpoint = await _recoveryRepository.GetAsync(import.ImportId, ct).ConfigureAwait(false);
        if (checkpoint is not { Stage: StatementRunRecoveryStage.Completed, Status: StatementRunRecoveryStatus.Completed })
            return MissingBankReview(import);
        var canonical = await importStore.GetImportAsync(import.ImportId, ct).ConfigureAwait(false);
        if (checkpoint.SchemaVersion != StatementRunRecoveryCheckpoint.CurrentSchemaVersion
            || checkpoint.RunId != import.ImportId || checkpoint.ImportId != import.ImportId
            || artifact.RunId != import.ImportId || artifact.ImportId != import.ImportId
            || canonical is null || canonical.Import != import)
            throw new InvalidDataException("The bank comparison has no verified completed statement run.");
        VerifyStageArtifact(checkpoint.ImportArtifact, HashImportArtifact(canonical), canonical.Rows.Count, "import");
        await LoadVerifiedMatchArtifactAsync(checkpoint, canonical.Import, ct, artifact).ConfigureAwait(false);
        return await ReadBankReviewAsync(artifact, canonical.Import, ct).ConfigureAwait(false);
    }

    private async Task<BankReconciliationReview?> ReadBankReviewAsync(StatementRunMatchArtifact? artifact,
        CanonicalStatementImport import, CancellationToken ct)
    {
        var review = await StatementRunComparisonEvidence.ReviewBankActivityAsync(artifact,
            () => ReadPopulationsAsync(import, ct), import.BankReportWorkflowId).ConfigureAwait(false);
        if (review is null)
            return MissingBankReview(import);
        // Reverting a correction must not reactivate an older comparison or allow
        // manual allocation against it once its successor has been checkpointed.
        return review.Current && await _recoveryRepository.GetAsync(
            SuccessorId(import.ImportId, review.ReceiptId), ct).ConfigureAwait(false) is not null
            ? review with { Current = false }
            : review;
    }
}
