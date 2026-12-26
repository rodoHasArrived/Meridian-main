using System.Text.Json;

namespace Meridian.FinancialOperations.Reconciliation;

internal sealed record FinancialAssessmentEvidence(FinancialImportAssessment Assessment, FinancialRowReview[] Reviews);

public sealed partial class FinancialImportBatchService
{
    /// <summary>Validate or revalidate against today's active population without posting or publishing.</summary>
    public async Task<FinancialImportBatch> ValidateAsync(FinancialImportSubject subject, Guid id, long version,
        FinancialImportControl[] controls, FinancialRowDecision[] decisions, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(decisions);
        var (journal, batch) = await LoadAsync(subject, id, version, ct).ConfigureAwait(false);
        var validating = ApplyDecisions(batch, decisions, actor).Next(FinancialBatchStatus.Validating, actor, "Validate");
        var normalized = FinancialImportControls.Normalize(controls);
        var (assessment, _) = await AssessAsync(journal, validating, normalized, ct).ConfigureAwait(false);
        var audit = JsonSerializer.SerializeToUtf8Bytes(new FinancialAssessmentEvidence(assessment, validating.Reviews));
        var digest = await store.RetainAsync(batch.Subject.AccountKey, audit, ct).ConfigureAwait(false);
        var status = assessment.Findings.Length == 0 ? FinancialBatchStatus.Complete : FinancialBatchStatus.NeedsAttention;
        var next = validating.Next(status, actor, "Assess", digest) with { Assessment = assessment };
        return await SaveAsync(journal, next, ct).ConfigureAwait(false);
    }

    private async Task<(FinancialImportAssessment Assessment, FinancialPopulation Population)> AssessAsync(
        FinancialImportJournal journal, FinancialImportBatch batch, FinancialImportControl[] controls, CancellationToken ct)
    {
        var staged = await ReadSegmentsAsync(store, batch, ct).ConfigureAwait(false);
        var findings = ValidateCoverage(batch.Subject, staged).ToList();
        var prior = await PriorAsync(journal, batch, ct).ConfigureAwait(false);
        var population = FinancialTransactionResolver.Select(batch, staged, prior, findings, ct);
        var opening = staged.Where(s => s.Segment.Start == batch.Subject.Start).SelectMany(s => s.Evidence.OpeningBalances ?? []);
        FinancialImportControlResult[] totals;
        try
        {
            totals = FinancialImportControls.Compare(population, opening, controls, findings);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("The control total exceeds the precision supported by the ledger.", ex);
        }
        var digest = await store.RetainAsync(batch.Subject.AccountKey, JsonSerializer.SerializeToUtf8Bytes(population), ct)
            .ConfigureAwait(false);
        var assessment = new FinancialImportAssessment(digest, population.Identity(), population.Rows.Length,
            population.Exclusions.Count(e => e.Reason is "Repeat" or "ReviewedDuplicate"),
            population.Rows.Count(r => r.PriorRevision != null), population.Exclusions.Length,
            findings.Take(100).ToArray(), totals, controls);
        return (assessment, population);
    }
}
