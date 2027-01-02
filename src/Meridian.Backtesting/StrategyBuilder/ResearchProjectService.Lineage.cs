using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Lifecycle;
using Meridian.Strategies.Artifacts;

namespace Meridian.Backtesting.StrategyBuilder;

public sealed partial class ResearchProjectService
{
    public async Task<ResearchPage<ResearchAttempt>> ListAttemptsAsync(ResearchScope scope, string projectId,
        string experimentId, int offset = 0, int limit = 25, CancellationToken ct = default)
    {
        await GetExperimentAsync(scope, projectId, experimentId, ct).ConfigureAwait(false);
        return await Store.ListAttemptsAsync(scope, projectId, experimentId, offset, limit, ct).ConfigureAwait(false);
    }

    public async Task<ResearchAttempt> GetAttemptAsync(ResearchScope scope, string projectId, string experimentId,
        string attemptId, CancellationToken ct = default) =>
        (await Store.RequireJobAsync(scope, projectId, experimentId, attemptId, ct).ConfigureAwait(false)).Attempt;

    public async Task<ResearchHistoricalResult> GetResultAsync(ResearchScope scope, string projectId, string experimentId,
        string attemptId, CancellationToken ct = default)
    {
        var job = await Store.RequireJobAsync(scope, projectId, experimentId, attemptId, ct).ConfigureAwait(false);
        if (job.Attempt.Status != StrategyBuilderStudyRunStatus.Completed)
            throw new ResearchException(ResearchErrorCode.ResultUnavailable, $"This attempt is {job.Attempt.Status} and has no result.");
        return (await Store.ResultAsync(job, ct).ConfigureAwait(false))?.Result ?? throw ResearchException.Damaged();
    }

    /// <summary>With no selected attempt, return only the configuration's own links.</summary>
    public async Task<ResearchLineage> GetLineageAsync(ResearchScope scope, string projectId, string experimentId,
        string? attemptId = null, CancellationToken ct = default)
    {
        var experiment = await GetExperimentAsync(scope, projectId, experimentId, ct).ConfigureAwait(false);
        var attempt = attemptId is null ? null
            : await GetAttemptAsync(scope, projectId, experimentId, attemptId, ct).ConfigureAwait(false);
        var limitations = new List<string>();
        // A replay is never the source publication. Keep the two sides of that relationship
        // distinct, including when a rerun fails before it can produce any observations.
        var sourceEvidenceId = attempt?.SourceEvidenceId ?? experiment.SourceEvidenceId;
        var evidenceId = attempt?.EvidenceId ?? sourceEvidenceId;
        var reproduction = attempt?.Reproduction ?? ResearchReproductionStatus.NotAttempted;
        var checkId = attempt?.ReproductionCheckId;
        var artifactId = experiment.StrategyArtifactId;
        string? published = null;
        if (experiment.EngineVersion is null)
            limitations.Add("The retained record did not state the original engine version, calendar or currency.");

        if (evidenceId is not null)
        {
            try
            {
                var record = await RequireEvidenceAsync(scope, experiment.DefinitionId, evidenceId, ct).ConfigureAwait(false);
                VerifyEvidence(experiment, record);
                if (attempt is { Kind: ResearchAttemptKind.RecordBacktest, ResultId: not null })
                {
                    var result = await GetResultAsync(scope, projectId, experimentId, attempt.AttemptId, ct).ConfigureAwait(false);
                    if (!SameEvidence(result.Backtest, record.Backtest!))
                        throw ResearchException.Damaged();
                }
                if (runs is not null)
                {
                    var publication = await StrategyBuilderRunPublisher.PublishedRunAsync(
                        runs, scope.TenantId, scope.CompanyId, record, ct).ConfigureAwait(false);
                    published = publication?.RunId;
                    artifactId ??= publication?.StrategyArtifactId;
                }
                else
                    limitations.Add("Strategy history is unavailable on this host.");

                if (attempt?.Kind != ResearchAttemptKind.Reproduce || checkId is not null)
                {
                    var records = await evidence.ReadAsync(scope.TenantId, scope.CompanyId, experiment.DefinitionId, ct).ConfigureAwait(false);
                    var check = records.Checks.FirstOrDefault(item => item.EvidenceId == evidenceId
                        && (checkId is null || item.CheckId == checkId));
                    if (check is not null && await evidence.VerifiesCheckAsync(scope, record, check, ct).ConfigureAwait(false))
                    {
                        if (attempt?.Kind != ResearchAttemptKind.Reproduce)
                        {
                            reproduction = ReproductionOf(check);
                            limitations.Add("This check compares the retained Builder outcome. Open a reproduction attempt to inspect changes in observed inputs.");
                        }
                        checkId = check.CheckId;
                    }
                    else if (check is not null || checkId is not null || records.Unreadable > 0)
                    {
                        limitations.Add("The reproduction check is missing or incomplete.");
                        reproduction = ResearchReproductionStatus.Unavailable;
                        checkId = null;
                    }
                }
            }
            catch (ResearchException ex) when (ex.Error.Code is ResearchErrorCode.IntegrityFailure or ResearchErrorCode.NotFound)
            {
                limitations.Add("The referenced evidence is missing or changed. Its history link cannot be verified.");
                reproduction = ResearchReproductionStatus.Unavailable;
                checkId = null;
            }
        }

        if (artifactId is null)
            limitations.Add("No research artifact was recorded for this configuration.");
        else if (await artifacts.GetAsync(artifactId, ct).ConfigureAwait(false) is null)
            limitations.Add("The research artifact is no longer available.");

        var current = await CurrentDatasetAsync(experiment, ct).ConfigureAwait(false);
        if (current.Status == ResearchDatasetStatus.Mutable)
            limitations.Add("Stored inputs may change. A matching run proves agreement only when it was checked.");
        if (!current.ReplayPermitted)
        {
            limitations.Add("The original data cannot currently be replayed.");
            // Do not erase an observed comparison just because the data was later retired.
            if (reproduction == ResearchReproductionStatus.NotAttempted && (attempt?.ResultId is not null || evidenceId is not null))
                reproduction = ResearchReproductionStatus.Unavailable;
        }
        return new(projectId, experiment.ProjectRevision, experiment.DefinitionId, experiment.DefinitionRevision, experimentId,
            experiment.ParentExperimentId, attemptId, attempt?.SourceAttemptId, attempt?.ResultId, attempt?.EvidenceId, checkId,
            sourceEvidenceId is null ? published : null, artifactId, null, null, null, experiment.Dataset, current,
            reproduction, limitations, sourceEvidenceId, sourceEvidenceId is null ? null : published);
    }

    private async Task<StrategyBuilderEvidenceRecord> RequireEvidenceAsync(
        ResearchScope scope, string definitionId, string evidenceId, CancellationToken ct)
    {
        var record = await research.GetEvidenceAsync(scope.TenantId, scope.CompanyId, definitionId, evidenceId, ct)
            .ConfigureAwait(false) ?? throw ResearchException.Missing();
        if (record is not { Kind: StrategyBuilderEvidenceKind.Backtest, Backtest: not null, Definition: not null })
            throw ResearchException.Invalid("Select a retained historical backtest.");
        if (await evidence.IsUnchangedAsync(scope.TenantId, scope.CompanyId, record, ct).ConfigureAwait(false) is false
            || (record.StrategyArtifactId is { } id
                && id != StrategyArtifact.FromComposedResearch(scope.TenantId, scope.CompanyId, definitionId, record.Definition).ComputeId()))
            throw ResearchException.Damaged();
        return record;
    }

    internal static void VerifyEvidence(ResearchExperiment experiment, StrategyBuilderEvidenceRecord record)
    {
        if (record.DefinitionId != experiment.DefinitionId || record.DefinitionRevision != experiment.DefinitionRevision
            || record.Backtest is null || record.Backtest.DatasetIdentity != experiment.Dataset.DatasetIdentity
            || (experiment.SourceOutcomeFingerprint is { } source && record.Backtest.OutcomeFingerprint != source)
            || !JsonSerializer.SerializeToUtf8Bytes(record.Assumptions, Wire.StrategyBuilderBacktestRequest).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(experiment.Assumptions, Wire.StrategyBuilderBacktestRequest)))
            throw ResearchException.Damaged();
    }

    private static ResearchReproductionStatus ReproductionOf(StrategyBuilderReproductionCheck? check) => check?.Outcome switch
    {
        null => ResearchReproductionStatus.NotAttempted,
        StrategyBuilderReproductionOutcome.Reproduced => ResearchReproductionStatus.Reproduced,
        StrategyBuilderReproductionOutcome.Diverged => ResearchReproductionStatus.Diverged,
        _ => ResearchReproductionStatus.Unavailable
    };

    private static ResearchDataset HistoricalDataset(StrategyBuilderEvidenceRecord record) =>
        new(ResearchDatasetStatus.Unavailable, record.Assumptions.WorkingSetId, record.Backtest!.DatasetIdentity,
            null, ["The original partition verification and coverage report were not retained."], false);

    private Task<ResearchDataset> CurrentDatasetAsync(ResearchExperiment experiment, CancellationToken ct) =>
        experiment.Status == ResearchExperimentStatus.Historical
        && (!Sha256Digest.IsCanonical(experiment.SourceOutcomeFingerprint)
            || (experiment.Assumptions.WorkingSetId is not null && !Sha256Digest.IsCanonical(experiment.Dataset.DatasetIdentity)))
            ? Task.FromResult(experiment.Dataset with { Findings = ["The historical outcome or working set identity was not recorded."] })
            : InspectDatasetAsync(experiment.Assumptions, experiment.Universe, experiment.Dataset.DatasetIdentity, ct);

    private async Task<ResearchDataset> InspectDatasetAsync(StrategyBuilderBacktestRequest request,
        IReadOnlyList<string> symbols, string? expectedIdentity, CancellationToken ct)
    {
        if (request.WorkingSetId is not { } id)
            return expectedIdentity is null
                ? new(ResearchDatasetStatus.Mutable, null, null, null, [], true)
                : new(ResearchDatasetStatus.Unavailable, null, expectedIdentity, null, ["No working set was identified."], false);

        Task<ResearchWorkingSetReplayDecision> CheckAsync(DateOnly from) =>
            FileResearchWorkingSetStore.CheckReplayAsync(evidence.StorageRoot, id, symbols, from, request.To, _clock, ct);

        var decision = await CheckAsync(request.WarmupFrom ?? request.From).ConfigureAwait(false);
        if (!decision.Permitted && decision.Manifest is { } sealedSet && request.WarmupFrom < sealedSet.From
            && sealedSet.From <= request.From)
            decision = await CheckAsync(sealedSet.From).ConfigureAwait(false);

        if (decision.Manifest is not { } manifest)
            return new(ResearchDatasetStatus.Missing, id, null, null, ["The sealed manifest is missing or unreadable."], false);
        var identity = manifest.DatasetIdentity;
        var verifiedAt = decision.Verification?.VerifiedAtUtc;
        if (expectedIdentity is not null && identity != expectedIdentity
            || decision.Verification is { Integrity: ResearchWorkingSetIntegrity.Changed })
            return new(ResearchDatasetStatus.Changed, id, identity, verifiedAt, ["The selected dataset or its sealed files changed."], false);
        if (!manifest.IsActive)
            return new(ResearchDatasetStatus.Unavailable, id, identity, verifiedAt, ["The working set was retired."], false);
        if (!decision.Permitted || decision.Verification is null)
            return new(ResearchDatasetStatus.Incomplete, id, identity, verifiedAt, ["The sealed data does not cover the requested replay."], false);

        var findings = decision.CoverageGaps.ToList();
        if (request.BenchmarkSymbol is { } benchmark && !symbols.Contains(benchmark, StringComparer.OrdinalIgnoreCase))
        {
            // The engine reads an outside benchmark separately over the trading window only.
            var reference = await FileResearchWorkingSetStore.CheckReplayAsync(evidence.StorageRoot, id,
                [benchmark], request.From, request.To, _clock, ct).ConfigureAwait(false);
            if (reference.Manifest is null)
                return new(ResearchDatasetStatus.Missing, id, null, null, ["The benchmark manifest is unavailable."], false);
            if (reference.Manifest.DatasetIdentity != identity || reference.Verification?.Integrity == ResearchWorkingSetIntegrity.Changed)
                return new(ResearchDatasetStatus.Changed, id, reference.Manifest.DatasetIdentity,
                    reference.Verification?.VerifiedAtUtc, ["The benchmark or its sealed files changed."], false);
            if (!reference.Permitted)
                findings.Add("The working set does not cover the benchmark. Relative metrics may be unavailable.");
            else
                findings.AddRange(reference.CoverageGaps);
        }
        return new(findings.Count == 0 ? ResearchDatasetStatus.VerifiedImmutable : ResearchDatasetStatus.Incomplete,
            id, identity, verifiedAt, findings, true);
    }
}
