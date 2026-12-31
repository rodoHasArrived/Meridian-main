using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;
using Meridian.Strategies.Artifacts;

namespace Meridian.Backtesting.StrategyBuilder;

public sealed partial class ResearchProjectService
{
    /// <summary>Prepare outside the queue gate, then recheck deduplication and archive state under the gate.</summary>
    internal async Task<ResearchJob> PrepareAsync(ResearchScope scope, string actor, string projectId, string experimentId,
        ResearchSubmission submission, CancellationToken ct)
    {
        RequireActor(actor);
        if (submission.SubmissionId == Guid.Empty || !Enum.IsDefined(submission.Kind))
            throw ResearchException.Invalid("Supply a nonempty submission identifier and a supported attempt kind.");
        if ((submission.SourceAttemptId is { } source && !StrategyBuilderStudyRunStore.IsRunId(source))
            || (submission.RetryOfAttemptId is { } retryOf && !StrategyBuilderStudyRunStore.IsRunId(retryOf)))
            throw ResearchException.Invalid("Select a valid source or retry attempt identifier.");
        await Store.GetProjectAsync(scope, projectId, ct).ConfigureAwait(false);
        var (experiment, configurationHash) = await Store.GetConfigurationAsync(scope, projectId, experimentId, ct).ConfigureAwait(false);
        var attemptId = ResearchProjectStore.AttemptId(scope, submission.SubmissionId);
        var fingerprint = Fingerprint(configurationHash, submission.Kind, submission.SourceAttemptId, submission.RetryOfAttemptId);
        var existing = await Store.FindJobAsync(scope, attemptId, ct).ConfigureAwait(false);
        if (existing is not null)
            return SameSubmission(existing, fingerprint);

        if (submission.RetryOfAttemptId is { } retryId)
        {
            var retry = await GetAttemptAsync(scope, projectId, experimentId, retryId, ct).ConfigureAwait(false);
            if (retry.Status is not (StrategyBuilderStudyRunStatus.Cancelled or StrategyBuilderStudyRunStatus.Interrupted
                or StrategyBuilderStudyRunStatus.Failed) || retry.Kind != submission.Kind || retry.SourceAttemptId != submission.SourceAttemptId)
                throw ResearchException.Invalid("Retry only a failed, cancelled or interrupted attempt with the same inputs.");
        }

        string? evidenceId = null;
        if (submission.Kind == ResearchAttemptKind.Reproduce)
        {
            if (submission.SourceAttemptId is { } sourceId)
            {
                var original = await GetAttemptAsync(scope, projectId, experimentId, sourceId, ct).ConfigureAwait(false);
                if (original.Status != StrategyBuilderStudyRunStatus.Completed || original.Kind == ResearchAttemptKind.Reproduce)
                    throw ResearchException.Invalid("Select a completed original backtest to reproduce.");
                evidenceId = original.EvidenceId;
            }
            else
                evidenceId = experiment.SourceEvidenceId ?? throw ResearchException.Invalid("Select the original attempt to reproduce.");
        }
        else
        {
            if (submission.SourceAttemptId is not null || experiment.SourceEvidenceId is not null)
                throw ResearchException.Invalid("A historical reference can only be reproduced. Branch it to run a new backtest.");
            if (submission.Kind == ResearchAttemptKind.RecordBacktest)
            {
                if (experiment.Assumptions.BenchmarkSymbol is not null)
                    throw ResearchException.Invalid("The retained evidence format omits benchmarks. Run a backtest or branch without a benchmark.");
                var saved = await SavedAsync(scope, experiment.DefinitionId, ct).ConfigureAwait(false);
                RequireRevision(experiment.DefinitionRevision, saved.Revision);
                if (StrategyDefinitionStore.ComputeRevision(Effective(saved.Definition, experiment.Parameters)) != saved.Revision)
                    throw ResearchException.Invalid("Save the changed parameters as a revision before recording evidence.");
            }
        }

        var attempt = new ResearchAttempt(attemptId, experimentId, projectId, submission.SubmissionId, fingerprint,
            submission.Kind, submission.SourceAttemptId, submission.RetryOfAttemptId, actor,
            _clock.GetUtcNow(), StrategyBuilderStudyRunStatus.Queued, SourceEvidenceId: evidenceId);
        return new(scope, attempt, configurationHash);
    }

    internal static ResearchJob SameSubmission(ResearchJob existing, string fingerprint) =>
        existing.Attempt.RequestFingerprint == fingerprint ? existing
            : throw new ResearchException(ResearchErrorCode.SubmissionConflict, "The submission identifier belongs to another request.");

    internal async Task EnqueueAsync(ResearchJob job, CancellationToken ct)
    {
        await using var lease = await Store.LockAsync(job.Scope, ct).ConfigureAwait(false);
        await RequireActiveAsync(job.Scope, job.Attempt.ProjectId, null, ct).ConfigureAwait(false);
        await Store.WriteActiveAsync(job, replace: false, ct).ConfigureAwait(false);
    }

    internal async Task<ResearchCompletion> RunAsync(ResearchJob job, Action<ResearchProgress> progress, CancellationToken ct)
    {
        var scope = job.Scope;
        var attempt = job.Attempt;
        progress(ResearchProgress.CheckingInputs);
        var experiment = await ConfigurationAsync(job, ct).ConfigureAwait(false);
        var dataset = await CurrentDatasetAsync(experiment, ct).ConfigureAwait(false);
        job = job with { Attempt = attempt with { DatasetStatus = dataset.Status } };
        if (!dataset.ReplayPermitted)
            return Failed(job, dataset.Findings.FirstOrDefault() ?? "The original dataset is unavailable.");

        var definitionId = experiment.DefinitionId;
        var actor = attempt.SubmittedBy;
        var isReproduction = attempt.Kind == ResearchAttemptKind.Reproduce;
        var original = attempt.SourceAttemptId is { } source
            ? await GetResultAsync(scope, attempt.ProjectId, attempt.ExperimentId, source, ct).ConfigureAwait(false)
            : null;
        progress(ResearchProgress.RunningBacktest);
        if (attempt.Kind == ResearchAttemptKind.RecordBacktest)
        {
            var capture = new ResearchCapture(job.ReservedRecordId!, experiment);
            var response = await research.RecordCoreAsync(scope.TenantId, scope.CompanyId, actor, definitionId,
                new(StrategyBuilderEvidenceKind.Backtest, experiment.DefinitionRevision, experiment.Assumptions), capture, ct).ConfigureAwait(false);
            if (response.Evidence is not { Backtest: { } backtest } record)
                return Failed(job, response.Error ?? "The evidence could not be recorded.");
            return Completed(job, dataset, backtest, record.Warnings, capture.Response, evidenceId: record.EvidenceId);
        }

        if (isReproduction && attempt.SourceEvidenceId is { } evidenceId)
        {
            var record = await RequireEvidenceAsync(scope, definitionId, evidenceId, ct).ConfigureAwait(false);
            VerifyEvidence(experiment, record);
            if (original is not null && !SameEvidence(original.Backtest, record.Backtest!))
                throw ResearchException.Damaged();
            var capture = new ResearchCapture(job.ReservedRecordId!, experiment);
            var (result, observed, warnings) = await research.RepeatAsync(scope.TenantId, scope.CompanyId, actor,
                definitionId, evidenceId, ct, capture).ConfigureAwait(false);
            if (result.Check is not { } check)
                return Failed(job, result.Error ?? "The retained backtest could not be checked.");
            if (observed is null)
                return Failed(job, check.Detail, check.CheckId);
            progress(ResearchProgress.Comparing);
            var differences = new List<string>();
            if (check.Outcome == StrategyBuilderReproductionOutcome.Diverged)
                differences.Add(check.Detail);
            return Compared(job, dataset, original, observed, warnings, capture.Response!, differences, check.CheckId);
        }

        // Ordinary backtests use the exact scoped artifact and overrides even after a later save.
        // They are counted as trials, but neither retained nor published without an explicit request.
        var definition = await ArtifactDefinitionAsync(experiment, ct).ConfigureAwait(false);
        var request = experiment.Assumptions with { Definition = definition, CaptureReplayBars = true };
        var replay = isReproduction ? null
            : await trials.BacktestAsync(scope.TenantId, scope.CompanyId, definitionId, request, ct).ConfigureAwait(false);
        replay ??= await backtests.RunAsync(request, ct).ConfigureAwait(false);
        if (replay.Summary is not { TradingDays: > 0 })
            return Failed(job, replay.Error ?? "The historical window produced no trading days.");
        if (replay.WorkingSet?.DatasetIdentity != experiment.Dataset.DatasetIdentity)
            return Failed(job, "The engine read a different dataset.");
        var measured = StrategyBuilderEvidenceService.BacktestEvidence(replay);
        if (original is null)
            return Completed(job, dataset, measured, replay.Warnings ?? [], replay);

        progress(ResearchProgress.Comparing);
        var figures = StrategyBuilderEvidenceService.DescribeFigureDifferences(original.Backtest, measured).ToList();
        if (original.Backtest.OutcomeFingerprint != measured.OutcomeFingerprint)
            figures.Add("The backtest outcome fingerprint changed.");
        return Compared(job, dataset, original, measured, replay.Warnings ?? [], replay, figures);
    }

    private static bool SameEvidence(StrategyBuilderBacktestEvidence result, StrategyBuilderBacktestEvidence evidence) =>
        result.OutcomeFingerprint == evidence.OutcomeFingerprint
        && StrategyBuilderEvidenceService.DescribeFigureDifferences(result, evidence).Count == 0;

    private ResearchCompletion Compared(ResearchJob job, ResearchDataset dataset, ResearchHistoricalResult? original,
        StrategyBuilderBacktestEvidence measured, IReadOnlyList<string> warnings, StrategyBuilderBacktestResponse replay,
        List<string> differences, string? checkId = null)
    {
        // Older retained evidence has no attempt, so the Builder comparison is the full extent
        // of what can be verified. For our own attempts compare observed inputs independently.
        if (original is not null)
        {
            var inputChanges = DescribeInputDifferences(original, replay);
            if (inputChanges.Count > 0)
            {
                dataset = dataset with { Status = ResearchDatasetStatus.Changed, Findings = [.. dataset.Findings, .. inputChanges] };
                differences.AddRange(inputChanges);
            }
            if (original.EngineVersion != EngineVersion.Value)
                differences.Add("The native engine revision changed.");
            if (!Equals(original.Benchmark, replay.Benchmark))
                differences.Add("The benchmark measurements changed.");
        }
        return Completed(job, dataset, measured, warnings, replay, checkId: checkId,
            reproduction: differences.Count == 0 ? ResearchReproductionStatus.Reproduced : ResearchReproductionStatus.Diverged,
            differences: differences);
    }

    internal static IReadOnlyList<string> DescribeInputDifferences(
        ResearchHistoricalResult original, StrategyBuilderBacktestResponse replay)
    {
        var inputChanges = new List<string>();
        if (original.ReplayBarsHash is { } bars && bars != replay.ReplayBarsHash)
            inputChanges.Add("The observed strategy, warm-up or benchmark bars changed.");
        if (original.SourceMixHash != replay.InputCoverage?.SourceMixHash
            || !(original.DataSources ?? []).SequenceEqual(replay.DataSources ?? []))
            inputChanges.Add("The observed bar sources or counts changed.");
        if (!Sorted(original.DataRevisions).SequenceEqual(Sorted(replay.InputCoverage?.Revisions)))
            inputChanges.Add("The recorded market data revisions changed.");
        if (original.InstrumentCoverage is { } coverage && (replay.InputCoverage?.Instruments is not { } current
            || coverage.Count != current.Count || coverage.Zip(current).Any(pair => !SameSessions(pair.First, pair.Second))))
            inputChanges.Add("The trading calendars or session coverage changed.");
        if (original.SecurityInputsHash != replay.InputCoverage?.SecurityInputsHash
            || !Terms(original.Backtest.SecurityTermInputs).SequenceEqual(Terms(replay.SecurityTermInputs)))
            inputChanges.Add("The replay's security inputs changed.");
        if (original.ObservedPriceBases is { } bases && (replay.ObservedPriceBases is not { } observed
            || bases.Count != observed.Count || bases.Any(pair => !observed.TryGetValue(pair.Key, out var value) || value != pair.Value)))
            inputChanges.Add("The observed price basis changed.");
        return inputChanges;

        // The engine returns instruments in ordinal order, with missing sessions in calendar order.
        static bool SameSessions(BacktestInstrumentCoverage saved, BacktestInstrumentCoverage now) =>
            saved.Instrument == now.Instrument && saved.Status == now.Status && saved.Calendar == now.Calendar
            && saved.ObservedSessions == now.ObservedSessions && saved.ExpectedSessions == now.ExpectedSessions
            && saved.MissingSessions.SequenceEqual(now.MissingSessions);

        static IEnumerable<StrategyBuilderSecurityTermInput> Terms(IReadOnlyList<StrategyBuilderSecurityTermInput>? rows) =>
            (rows ?? []).OrderBy(x => x.Alias, StringComparer.Ordinal).ThenBy(x => x.ReferenceField, StringComparer.Ordinal);

        static IEnumerable<BacktestDataRevision> Sorted(IReadOnlyList<BacktestDataRevision>? rows) =>
            (rows ?? []).OrderBy(x => x.RevisionId, StringComparer.Ordinal).ThenBy(x => x.Instrument, StringComparer.Ordinal)
                .ThenBy(x => x.Granularity, StringComparer.Ordinal).ThenBy(x => x.ServingProvider, StringComparer.Ordinal)
                .ThenBy(x => x.ContentHash, StringComparer.Ordinal);
    }

    private async Task<StrategyDefinition> ArtifactDefinitionAsync(ResearchExperiment experiment, CancellationToken ct)
    {
        var id = experiment.StrategyArtifactId ?? throw ResearchException.Missing();
        if (await artifacts.GetAsync(id, ct).ConfigureAwait(false) is not
            { Route: StrategyAuthoringRoute.ComposedResearch, ComposedDefinitionJson: { } json } artifact
            || artifact.SourceRevision != experiment.DefinitionRevision)
            throw ResearchException.Damaged();
        var definition = StrategyDefinitionJson.Parse(json);
        if (StrategyArtifact.FromComposedResearch(experiment.Scope.TenantId, experiment.Scope.CompanyId,
            experiment.DefinitionId, definition).ComputeId() != id)
            throw ResearchException.Damaged();
        return Effective(definition, experiment.Parameters);
    }

    private async Task<ResearchExperiment> ConfigurationAsync(ResearchJob job, CancellationToken ct)
    {
        var attempt = job.Attempt;
        await Store.GetProjectAsync(job.Scope, attempt.ProjectId, ct).ConfigureAwait(false);
        var (experiment, hash) = await Store.GetConfigurationAsync(job.Scope, attempt.ProjectId, attempt.ExperimentId, ct).ConfigureAwait(false);
        if (job.ConfigurationHash != hash
            || attempt.RequestFingerprint != Fingerprint(job.ConfigurationHash, attempt.Kind, attempt.SourceAttemptId, attempt.RetryOfAttemptId))
            throw ResearchException.Damaged();
        return experiment;
    }

    internal static string Fingerprint(string configuration, ResearchAttemptKind kind, string? source, string? retry) =>
        Sha256Digest.ComputeUtf8($"research-submission/v1|{configuration}|{kind}|{source}|{retry}");

    internal async Task<ResearchCompletion> RecoverAsync(ResearchJob job, CancellationToken ct)
    {
        // A result carries its final receipt. Older running records without a durable result
        // are never replayed automatically, and no guessed end time or measurement is assigned.
        if (await Store.ResultAsync(job, ct).ConfigureAwait(false) is { } committed)
            return committed;
        var attempt = job.Attempt with
        {
            Status = job.Attempt.CancelRequestedAt is null ? StrategyBuilderStudyRunStatus.Interrupted : StrategyBuilderStudyRunStatus.Cancelled,
            InterruptionNoticedAt = _clock.GetUtcNow(),
            Failure = "The host stopped before a result was committed.",
            Reproduction = job.Attempt.Kind == ResearchAttemptKind.Reproduce
                ? ResearchReproductionStatus.Unavailable : ResearchReproductionStatus.NotAttempted
        };
        if (job.ReservedRecordId is { } reserved)
        {
            var experiment = await ConfigurationAsync(job, ct).ConfigureAwait(false);
            var records = await evidence.ReadAsync(job.Scope.TenantId, job.Scope.CompanyId, experiment.DefinitionId, ct).ConfigureAwait(false);
            if (attempt.Kind == ResearchAttemptKind.RecordBacktest && records.Evidence.Any(item => item.EvidenceId == reserved))
            {
                var record = await RequireEvidenceAsync(job.Scope, experiment.DefinitionId, reserved, ct).ConfigureAwait(false);
                VerifyEvidence(experiment, record);
                attempt = attempt with { EvidenceId = reserved };
            }
            if (attempt.Kind == ResearchAttemptKind.Reproduce && attempt.SourceEvidenceId is { } source
                && records.Checks.FirstOrDefault(item => item.CheckId == reserved && item.EvidenceId == source) is { } check)
            {
                var record = await RequireEvidenceAsync(job.Scope, experiment.DefinitionId, source, ct).ConfigureAwait(false);
                VerifyEvidence(experiment, record);
                if (await evidence.VerifiesCheckAsync(job.Scope, record, check, ct).ConfigureAwait(false))
                {
                    // The Builder check covers recorded figures. Only a committed project
                    // result also attests to the comparison of observed inputs and engine.
                    attempt = attempt with { ReproductionCheckId = reserved };
                }
            }
        }
        return new(job with { Attempt = attempt });
    }

    internal ResearchCompletion Failed(ResearchJob job, string message, string? checkId = null) => new(job with
    {
        Attempt = job.Attempt with
        {
            Status = StrategyBuilderStudyRunStatus.Failed,
            CompletedAt = _clock.GetUtcNow(),
            ReproductionCheckId = checkId,
            Failure = message.Length <= 2_000 ? message : message[..2_000],
            Reproduction = job.Attempt.Kind == ResearchAttemptKind.Reproduce
                ? ResearchReproductionStatus.Unavailable : ResearchReproductionStatus.NotAttempted
        }
    });

    private ResearchCompletion Completed(ResearchJob job, ResearchDataset dataset, StrategyBuilderBacktestEvidence measured,
        IReadOnlyList<string> warnings, StrategyBuilderBacktestResponse? response, string? evidenceId = null,
        string? checkId = null, ResearchReproductionStatus reproduction = ResearchReproductionStatus.NotAttempted,
        IReadOnlyList<string>? differences = null)
    {
        var now = _clock.GetUtcNow();
        var result = new ResearchHistoricalResult(Guid.CreateVersion7(now).ToString("N"), job.Attempt.AttemptId,
            job.Attempt.ExperimentId, EngineVersion.Value, measured, warnings, dataset, response?.DataSources,
            response?.DataReceivedThroughUtc, response?.Benchmark, response?.InputCoverage?.Instruments,
            response?.InputCoverage?.SecurityInputsHash, differences, response?.InputCoverage?.SourceMixHash,
            response?.InputCoverage?.Revisions, response?.DataQuality, response?.ObservedPriceBases, response?.ReplayBarsHash);
        return new(job with
        {
            Attempt = job.Attempt with
            {
                ResultId = result.ResultId,
                Status = StrategyBuilderStudyRunStatus.Completed,
                CompletedAt = now,
                EvidenceId = evidenceId,
                ReproductionCheckId = checkId,
                Reproduction = reproduction,
                DatasetStatus = dataset.Status
            }
        }, result);
    }
}
