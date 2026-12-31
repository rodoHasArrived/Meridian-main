using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Portfolio.BrokerFees;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;
using Meridian.Platform.Scheduling;
using Meridian.Storage.Lifecycle;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Company research, authored against saved Builder revisions. No command here approves,
/// promotes, publishes to strategy history, or invokes an execution gateway.
/// </summary>
public sealed partial class ResearchProjectService(
    StrategyDefinitionStore definitions,
    StrategyBuilderEvidenceStore evidence,
    StrategyBuilderEvidenceService research,
    StrategyBuilderBacktestService backtests,
    StrategyBuilderTrialService trials,
    StrategyArtifactRegistry artifacts,
    TimeProvider? clock = null,
    IStrategyRepository? runs = null)
{
    private static readonly StrategyBuilderJsonContext Wire = StrategyBuilderJsonContext.Default;
    private static readonly Lazy<string> EngineVersion = new(() => StrategyArtifact.CodeRevision(typeof(BacktestEngine)));
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    internal ResearchProjectStore Store { get; } = new(evidence.StorageRoot);

    public Task<ResearchPage<ResearchProject>> ListProjectsAsync(ResearchScope scope, bool includeArchived = false,
        int offset = 0, int limit = 25, CancellationToken ct = default) =>
        Store.ListProjectsAsync(scope, includeArchived, offset, limit, ct);

    public Task<ResearchProject> GetProjectAsync(ResearchScope scope, string projectId, CancellationToken ct = default) =>
        Store.GetProjectAsync(scope, projectId, ct);

    /// <summary>The hypothesis and baseline an experiment saw when it was configured.</summary>
    public Task<ResearchProject> GetProjectRevisionAsync(ResearchScope scope, string projectId, int revision, CancellationToken ct = default) =>
        Store.GetProjectAsync(scope, projectId, ct, revision);

    public async Task<ResearchProject> CreateProjectAsync(ResearchScope scope, string actor,
        ResearchProjectInput input, CancellationToken ct = default)
    {
        RequireActor(actor);
        var values = await ValidateProjectAsync(scope, input, null, ct).ConfigureAwait(false);
        await using var lease = await Store.LockAsync(scope, ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        var project = new ResearchProject(Guid.CreateVersion7(now).ToString("N"), scope, actor, values.Name,
            values.Description, values.Hypothesis, values.Tags!, values.DefinitionIds!, null, now, now, actor, 1, false);
        await Store.AppendProjectAsync(project, ct).ConfigureAwait(false);
        return project;
    }

    public async Task<ResearchProject> UpdateProjectAsync(ResearchScope scope, string actor, string projectId,
        ResearchProjectUpdate change, CancellationToken ct = default)
    {
        RequireActor(actor);
        await using var lease = await Store.LockAsync(scope, ct).ConfigureAwait(false);
        var project = await RequireActiveAsync(scope, projectId, change.ExpectedRevision, ct).ConfigureAwait(false);
        var values = await ValidateProjectAsync(scope, change.Project, project, ct).ConfigureAwait(false);
        if (change.BaselineExperimentId is { } baseline)
        {
            var experiment = await Store.GetExperimentAsync(scope, projectId, baseline, ct).ConfigureAwait(false);
            if (!values.DefinitionIds!.Contains(experiment.DefinitionId, StringComparer.Ordinal))
                throw ResearchException.Invalid("Keep the baseline's definition linked to the project.");
        }
        var updated = project with
        {
            Name = values.Name,
            Description = values.Description,
            Hypothesis = values.Hypothesis,
            Tags = values.Tags!,
            DefinitionIds = values.DefinitionIds!,
            BaselineExperimentId = change.BaselineExperimentId,
            UpdatedAt = _clock.GetUtcNow(),
            UpdatedBy = actor,
            Revision = checked(project.Revision + 1)
        };
        await Store.AppendProjectAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<ResearchProject> ArchiveProjectAsync(ResearchScope scope, string actor, string projectId,
        ResearchProjectArchive request, CancellationToken ct = default)
    {
        RequireActor(actor);
        await using var lease = await Store.LockAsync(scope, ct).ConfigureAwait(false);
        var project = await RequireActiveAsync(scope, projectId, request.ExpectedRevision, ct).ConfigureAwait(false);
        var archived = project with
        {
            Archived = true,
            UpdatedAt = _clock.GetUtcNow(),
            UpdatedBy = actor,
            Revision = checked(project.Revision + 1)
        };
        await Store.AppendProjectAsync(archived, ct).ConfigureAwait(false);
        return archived;
    }

    public async Task<ResearchPage<ResearchExperiment>> ListExperimentsAsync(ResearchScope scope, string projectId,
        int offset = 0, int limit = 25, CancellationToken ct = default)
    {
        await Store.GetProjectAsync(scope, projectId, ct).ConfigureAwait(false);
        return await Store.ListExperimentsAsync(scope, projectId, offset, limit, ct).ConfigureAwait(false);
    }

    public async Task<ResearchExperiment> GetExperimentAsync(ResearchScope scope, string projectId,
        string experimentId, CancellationToken ct = default)
    {
        await Store.GetProjectAsync(scope, projectId, ct).ConfigureAwait(false);
        return await Store.GetExperimentAsync(scope, projectId, experimentId, ct).ConfigureAwait(false);
    }

    public async Task<ResearchExperiment> CreateExperimentAsync(ResearchScope scope, string actor, string projectId,
        ResearchExperimentCreate request, CancellationToken ct = default)
    {
        RequireActor(actor);
        var project = await RequireActiveAsync(scope, projectId, request.ExpectedProjectRevision, ct).ConfigureAwait(false);
        if (!StrategyDefinitionStore.IsValidId(request.DefinitionId) || !Sha256Digest.IsCanonical(request.DefinitionRevision))
            throw ResearchException.Invalid("Supply a saved definition identifier and its exact revision.");
        if (!project.DefinitionIds.Contains(request.DefinitionId, StringComparer.Ordinal))
            throw ResearchException.Invalid("Link the definition to this project first.");
        if (request.ParentExperimentId is { } parent)
            await Store.GetExperimentAsync(scope, projectId, parent, ct).ConfigureAwait(false);

        ResearchExperiment experiment;
        if (request.SourceEvidenceId is { } source)
        {
            if (request.Assumptions is not null || request.ParameterOverrides is not null)
                throw ResearchException.Invalid("A historical experiment uses the retained record's own inputs.");
            var record = await RequireEvidenceAsync(scope, request.DefinitionId, source, ct).ConfigureAwait(false);
            RequireRevision(request.DefinitionRevision, record.DefinitionRevision);
            experiment = Snapshot(record.Definition!, record.Assumptions, record.StrategyArtifactId,
                HistoricalDataset(record), historical: true) with
            { SourceOutcomeFingerprint = record.Backtest!.OutcomeFingerprint };
        }
        else
        {
            if (request.Assumptions is not { Definition: null } assumptions)
                throw ResearchException.Invalid("Supply backtest settings without an inline definition.");
            var saved = await SavedAsync(scope, request.DefinitionId, ct).ConfigureAwait(false);
            RequireRevision(request.DefinitionRevision, saved.Revision);
            var definition = Effective(saved.Definition, request.ParameterOverrides);
            if (assumptions.From == default || assumptions.To == default || assumptions.CashEvents is { Count: > StrategyBuilderEvidenceService.MaxCashEvents })
                throw ResearchException.Invalid("Supply a historical window and at most 5,000 cash events.");
            if (StrategyBuilderBacktestService.RequestError(assumptions with { Definition = definition }) is { } error)
                throw ResearchException.Invalid(error);
            if (assumptions.WorkingSetId is not null && !FileResearchWorkingSetStore.IsWellFormedId(assumptions.WorkingSetId))
                throw ResearchException.Invalid("The working set identifier is invalid.");

            // Freeze imported payments when present. No later import can silently supply a new
            // dividend history when the original experiment found none.
            var (reference, payments, stored) = await backtests.ResolveReplayInputsAsync(assumptions with { Definition = definition }, ct)
                .ConfigureAwait(false);
            if (!StrategyBuilderValidation.Of(definition, reference).IsRunnable)
                throw ResearchException.Invalid("The effective definition contains validation errors.");
            assumptions = assumptions with
            {
                CashEvents = stored.Count > 0 ? payments : assumptions.CashEvents,
                UseStoredDividends = false,
                BenchmarkSymbol = StrategyBuilderBacktestService.NormalizeBenchmark(assumptions.BenchmarkSymbol)
            };
            if (assumptions.CashEvents is { Count: > StrategyBuilderEvidenceService.MaxCashEvents })
                throw ResearchException.Invalid("The frozen dividend and cash-event history is too large.");
            var dataset = await InspectDatasetAsync(assumptions, Symbols(definition), null, ct).ConfigureAwait(false);
            if (dataset.Status == ResearchDatasetStatus.Missing)
                throw ResearchException.Missing();
            if (!dataset.ReplayPermitted)
                throw ResearchException.Invalid("The working set cannot supply this experiment. Check its coverage and integrity.");
            var artifact = StrategyArtifact.FromComposedResearch(scope.TenantId, scope.CompanyId, saved.DefinitionId, saved.Definition);
            var artifactId = await artifacts.RetainAsync(artifact, ct).ConfigureAwait(false);
            experiment = Snapshot(definition, assumptions, artifactId, dataset, historical: false);
        }

        // Sealed file verification may be slow. Recheck project CAS after it, under the write lease.
        await using var lease = await Store.LockAsync(scope, ct).ConfigureAwait(false);
        await RequireActiveAsync(scope, projectId, request.ExpectedProjectRevision, ct).ConfigureAwait(false);
        await Store.AddExperimentAsync(experiment, ct).ConfigureAwait(false);
        return experiment;

        ResearchExperiment Snapshot(StrategyDefinition definition, StrategyBuilderBacktestRequest inputs,
            string? artifactId, ResearchDataset dataset, bool historical)
        {
            var now = _clock.GetUtcNow();
            return new(Guid.CreateVersion7(now).ToString("N"), projectId, project.Revision, scope, request.ParentExperimentId,
                request.DefinitionId, request.DefinitionRevision, StrategyAuthoringRoute.ComposedResearch, artifactId,
                definition.Parameters, Symbols(definition), inputs, dataset,
                historical ? null : BrokerFeeScheduleSelection.NativeCurrency,
                historical ? null : inputs.CorporateActions == StrategyBuilderCorporateActionSource.AdjustedPrices ? "Adjusted" : "AsStored",
                historical ? null : nameof(HistoricalSessionScheduleResolver), historical ? null : EngineVersion.Value,
                request.SourceEvidenceId, actor, now, historical ? ResearchExperimentStatus.Historical : ResearchExperimentStatus.Configured);
        }
    }

    private async Task<ResearchProjectInput> ValidateProjectAsync(
        ResearchScope scope, ResearchProjectInput input, ResearchProject? previous, CancellationToken ct)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 160
            || input.Description?.Length > 4_000 || input.Hypothesis?.Length > 4_000)
            throw ResearchException.Invalid("A project needs a name of at most 160 characters. Description and hypothesis allow 4,000 each.");
        var tags = input.Tags ?? [];
        var ids = input.DefinitionIds ?? [];
        if (tags.Count > 32 || tags.Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Length > 64))
            throw ResearchException.Invalid("Use up to 32 nonempty tags of at most 64 characters.");
        if (ids.Count > 100 || ids.Any(id => !StrategyDefinitionStore.IsValidId(id)) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            throw ResearchException.Invalid("Link up to 100 distinct definition identifiers.");
        foreach (var id in ids)
        {
            if (previous?.DefinitionIds.Contains(id, StringComparer.Ordinal) == true)
                continue;
            if (await definitions.GetAsync(scope.TenantId, scope.CompanyId, id, ct).ConfigureAwait(false) is not { } saved)
            {
                // A deleted definition may still have immutable, scope-owned evidence.
                var retained = await evidence.ReadAsync(scope.TenantId, scope.CompanyId, id, ct).ConfigureAwait(false);
                if (retained.Evidence.Count == 0)
                    throw ResearchException.Missing();
            }
            else
                VerifySaved(id, saved);
        }
        return input with
        {
            Name = input.Name.Trim(),
            Description = input.Description?.Trim(),
            Hypothesis = input.Hypothesis?.Trim(),
            Tags = [.. tags.Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)],
            DefinitionIds = [.. ids]
        };
    }

    private async Task<ResearchProject> RequireActiveAsync(ResearchScope scope, string projectId, int? revision, CancellationToken ct)
    {
        if (revision is < 1)
            throw ResearchException.Invalid("Supply the current project revision.");
        var project = await Store.GetProjectAsync(scope, projectId, ct).ConfigureAwait(false);
        if (revision is not null && revision != project.Revision)
            throw new ResearchException(ResearchErrorCode.RevisionConflict, "The project changed. Reload it before editing.", project.Revision);
        if (project.Archived)
            throw new ResearchException(ResearchErrorCode.Archived, "The project is archived.");
        return project;
    }

    private async Task<StrategyBuilderSavedDefinition> SavedAsync(ResearchScope scope, string definitionId, CancellationToken ct)
    {
        var saved = await definitions.GetAsync(scope.TenantId, scope.CompanyId, definitionId, ct).ConfigureAwait(false)
            ?? throw ResearchException.Missing();
        VerifySaved(definitionId, saved);
        return saved;
    }

    private static void VerifySaved(string id, StrategyBuilderSavedDefinition saved)
    {
        if (saved.DefinitionId != id || saved.Revision != StrategyDefinitionStore.ComputeRevision(saved.Definition))
            throw ResearchException.Damaged();
    }

    private static void RequireRevision(string expected, string current)
    {
        if (expected != current)
            throw new ResearchException(ResearchErrorCode.RevisionConflict, "The strategy revision does not match the selected record.");
    }

    private static void RequireActor(string actor)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw ResearchException.Invalid("An authenticated actor is required.");
    }

    private static StrategyDefinition Effective(StrategyDefinition definition, IReadOnlyDictionary<string, double>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return definition;
        var parameters = new Dictionary<string, double>(definition.Parameters, StringComparer.Ordinal);
        foreach (var (key, value) in overrides)
        {
            if (!parameters.ContainsKey(key) || !double.IsFinite(value))
                throw ResearchException.Invalid("Only declared parameters with finite values may be overridden.");
            parameters[key] = value;
        }
        return definition with { Parameters = parameters };
    }

    private static string[] Symbols(StrategyDefinition definition) =>
        [.. definition.Instruments.Select(item => item.Symbol.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal)];
}
