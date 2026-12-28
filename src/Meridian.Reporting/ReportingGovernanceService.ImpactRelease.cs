using System.Text.Json;
using Meridian.Contracts.Integrity;

namespace Meridian.Reporting;

public sealed partial class ReportingGovernanceService
{
    /// <summary>The serializable governance transaction protects this check and the release mutation together.</summary>
    private async ValueTask VerifyImpactReviewsAsync(IReportingGovernanceTransaction tx, GovernedReportingRun replacement,
        CancellationToken ct)
    {
        var revisions = await ImpactStore(tx).ReadImpactsAsync(replacement.Scope.TenantId, replacement.SeriesId, ct);
        foreach (var item in revisions.GroupBy(row => row.ImpactId).Select(group => group.MaxBy(row => row.Version)!))
        {
            if (item.Scope != replacement.Scope || item.Publication.Revision >= replacement.Revision)
                throw new ReportingGovernanceException("The correction register is inconsistent with the reporting series.");
            if (item.Publication.RunId != replacement.RestatementOfRunId)
            {
                if (item.Status is not ("Completed" or "Documented"))
                    throw new ReportingGovernanceException("An earlier publication still requires correction review.");
                continue;
            }
            if (item.Status == "Completed" && MatchesReviewedReplacement(item, replacement))
            {
                var source = await GetRequiredRunAsync(tx, item.Scope.TenantId, item.SimulationRunId, ct);
                var publication = await GetRequiredRunAsync(tx, item.Scope.TenantId, item.Publication.RunId, ct);
                await VerifyCorrectionAsync(item, source, publication, replacement, true, ct).ConfigureAwait(false);
                continue;
            }
            if (item is { Status: "Documented", Materiality: { } materiality }
                && materiality.CheckpointHash == replacement.Snapshot.SourceCheckpointHash)
            {
                var policy = await ImpactPolicyAsync(replacement, materiality.Currency, ct);
                if (PolicyHash(policy) == materiality.PolicyHash)
                    continue;
            }
            throw new ReportingGovernanceException("An affected report has an unresolved or stale correction review. Reassess it before release.");
        }
    }

    private async ValueTask<FinancialCorrectionProofDto> VerifyCorrectionAsync(FinancialImpactRevisionDto review,
        GovernedReportingRun source, GovernedReportingRun publication, GovernedReportingRun replacement,
        bool requireReviewedProof, CancellationToken ct)
    {
        if (_correctionProofs is null || publication.Release?.ManifestHash != review.Publication.ManifestHash ||
            publication.Snapshot.SnapshotHash != review.Publication.SnapshotHash || publication.Scope != review.Scope ||
            publication.SeriesId != replacement.SeriesId || publication.RunId != replacement.RestatementOfRunId ||
            source.Scope != (publication.Scope with { PeriodId = source.Scope.PeriodId }) ||
            publication.Snapshot.SnapshotHash == replacement.Snapshot.SnapshotHash)
            throw new ReportingGovernanceException("A verified posted correction for this publication is required before release.");

        var proof = await _correctionProofs.VerifyAsync(review, source, publication, replacement, ct).ConfigureAwait(false);
        if (proof is null || string.IsNullOrWhiteSpace(proof.Method) || proof.SimulationId != review.SimulationId ||
            proof.JournalEntryId != review.JournalEntryId || proof.PostedJournalIds.IsDefaultOrEmpty ||
            proof.PostedJournalIds.Contains(Guid.Empty) || proof.PostedJournalIds.Contains(review.JournalEntryId) ||
            proof.PostedJournalIds.Distinct().Count() != proof.PostedJournalIds.Length ||
            !Sha256Digest.IsCanonical(proof.PreviousPopulationHash) || !Sha256Digest.IsCanonical(proof.ReplacementPopulationHash) ||
            proof.PreviousPopulationHash == proof.ReplacementPopulationHash || !Sha256Digest.IsCanonical(proof.EffectHash))
            throw new ReportingGovernanceException("The replacement has no verified accounting correction for this journal.");
        if (requireReviewedProof && (review.CorrectionProof is null || review.CorrectionProof.ComputeHash() != review.EvidenceReference
                || proof.ComputeHash() != review.EvidenceReference))
            throw new ReportingGovernanceConcurrencyException("The posted correction proof changed. Reassess the impact and review the current replacement.");
        return proof;
    }

    private static bool MatchesReviewedReplacement(FinancialImpactRevisionDto review, GovernedReportingRun replacement)
        => review.ReplacementRunId == replacement.RunId && review.ReplacementSnapshotHash == replacement.Snapshot.SnapshotHash
            && review.ReplacementVersion == replacement.Version && review.Publication.Revision + 1 == replacement.Revision;

    private async ValueTask<FinancialImpactMaterialityDto> ReviewMaterialityAsync(
        GovernedReportingRun run, FinancialCorrectionSimulationDto simulation, CancellationToken ct)
    {
        if (simulation.Status != "Current" || simulation.Proposal.RunId != run.RunId
            || simulation.SnapshotHash != run.Snapshot.SnapshotHash
            || simulation.Authority.CheckpointHash is not { } hash || hash != run.Snapshot.SourceCheckpointHash
            || !simulation.Result.Issues.IsEmpty || simulation.Result.Effects.IsDefaultOrEmpty
            || simulation.Result.Effects.Any(row => row.Confidence != "Exact"))
            throw new ReportingGovernanceException("Materiality requires a current and complete preview of this exact publication.");
        var policy = await ImpactPolicyAsync(run, simulation.Currency, ct);
        var changed = simulation.Result.Effects.Where(item => item.Before != item.After).ToArray();
        if (changed.Length == 0)
            throw new ReportingGovernanceException("A zero net change alone cannot establish immateriality.");
        foreach (var effect in changed)
        {
            var threshold = policy.Metrics.SingleOrDefault(metric => metric.GridId == effect.Statement && metric.Column == effect.Label);
            if (threshold is null || threshold.AbsoluteVariance is null && threshold.RelativeVariancePercent is null
                || threshold.AbsoluteVariance is { } absolute && Math.Abs(effect.Change) > absolute
                || threshold.RelativeVariancePercent is { } relative
                    && (effect.Before == 0m || ReportingReviewMateriality.ExceedsRelative(effect.Change, effect.Before, relative)))
                throw new ReportingGovernanceException("Every changed financial measure needs an applicable threshold within tolerance. Remediate or reassess the correction.");
        }
        return new(policy.PolicyId, policy.Version, policy.Currency, PolicyHash(policy), "WithinTolerance", hash);
    }

    private async ValueTask<ReportingReviewMaterialityPolicy> ImpactPolicyAsync(
        GovernedReportingRun run, string currency, CancellationToken ct)
    {
        var policy = _impactPolicies is null ? null : await _impactPolicies.ResolveAsync(
            run.Scope, run.TemplateId, run.TemplateVersion, currency, ct);
        if (policy is null || policy.Scope != run.Scope || policy.TemplateId != run.TemplateId
            || policy.TemplateVersion != run.TemplateVersion || policy.Currency != currency)
            throw new ReportingGovernanceException("A scope, template and currency-specific materiality policy is required.");
        ReportingReviewMateriality.ValidatePolicy(policy);
        return policy;
    }

    private static string PolicyHash(ReportingReviewMaterialityPolicy policy) =>
        Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(policy, FinancialRestatementJsonContext.Default.ReportingReviewMaterialityPolicy));
}
