using System.Text.Json;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed partial class FinancialImportBatchService
{
    internal static FinancialImportBatch ApplyDecisions(FinancialImportBatch batch,
        FinancialRowDecision[] decisions, string actor)
    {
        var pending = batch.Assessment?.Findings.Where(f => f.CandidateId is not null)
            .ToDictionary(f => f.CandidateId!, StringComparer.Ordinal) ?? [];
        var reviews = batch.Reviews.ToList();
        foreach (var decision in decisions)
        {
            if (decision == null || string.IsNullOrWhiteSpace(decision.CandidateId)
                || !pending.Remove(decision.CandidateId, out var finding))
                throw new InvalidOperationException("This review does not match a current candidate. Refresh the batch.");
            var permitted = finding.Code switch
            {
                "PossibleDuplicate" => decision.Decision is "KeepBoth" or "Duplicate",
                "Conflict" => decision.Decision is "KeepFirst" or "UseIncoming",
                "Correction" => decision.Decision == "UseIncoming",
                _ => false
            };
            if (!permitted || string.IsNullOrWhiteSpace(decision.Rationale) || decision.Rationale.Length > 1000)
                throw new ArgumentException("Select a valid resolution and record the reason for the decision.");
            reviews.Add(new(decision.CandidateId, decision.Decision, decision.Rationale.Trim(), actor, DateTimeOffset.UtcNow));
        }
        return batch with { Reviews = reviews.ToArray() };
    }

    private async Task<FinancialPriorActivity[]> PriorAsync(FinancialImportJournal journal, FinancialImportBatch batch,
        CancellationToken ct)
    {
        var owner = batch.Subject;
        var prior = await imports.PriorActivitiesAsync(owner, ct).ConfigureAwait(false);
        foreach (var accepted in journal.Batches.Where(b =>
                     b.Status == FinancialBatchStatus.Accepted && b.Subject.Scope.LedgerBookId == owner.Scope.LedgerBookId
                     && string.Equals(b.Subject.Institution, owner.Institution, StringComparison.OrdinalIgnoreCase)
                     && string.Equals(b.Subject.ExternalAccountId, owner.ExternalAccountId, StringComparison.OrdinalIgnoreCase)))
        {
            var population = await ReadSelectionAsync(store, accepted, ct).ConfigureAwait(false);
            foreach (var item in population.Rows.Where(r => StatementTransactionLineage.IsActivity(r.Record.Kind)))
                prior.Add(new(item.EconomicId, FinancialEventIdentity.Revision(item.Record), item.Record,
                    accepted.Subject.Scope == owner.Scope, accepted.BatchId == batch.Supersedes,
                    ReconciledImports: item.ReconciledImports));
        }
        return prior.ToArray();
    }

    internal static async Task<FinancialPopulation> ReadSelectionAsync(IFinancialImportStore store,
        FinancialImportBatch batch, CancellationToken ct)
    {
        var assessment = batch.Assessment ?? throw new InvalidDataException("The validated population is missing.");
        var check = batch.History.LastOrDefault(h => h.Action == "Assess")?.Evidence;
        if (check is null || FinancialImportJournal.Hash(new FinancialAssessmentEvidence(assessment, batch.Reviews)) != check)
            throw new InvalidDataException("The batch review and control history no longer match.");
        await store.EvidenceAsync(batch.Subject.AccountKey, check, ct).ConfigureAwait(false);
        var bytes = await store.EvidenceAsync(batch.Subject.AccountKey, assessment.SelectionDigest, ct).ConfigureAwait(false);
        var selection = JsonSerializer.Deserialize<FinancialPopulation>(bytes);
        if (selection == null || selection.Rows.Length != assessment.Included
            || selection.Exclusions.Length != assessment.Excluded || selection.Identity() != assessment.PopulationId
            || selection.Rows.Length + selection.Exclusions.Length != batch.Segments.Where(s => s.ReplacedBy == null).Sum(s => s.Records))
            throw new InvalidDataException("The financial import selection no longer matches its evidence.");
        return selection;
    }
}
