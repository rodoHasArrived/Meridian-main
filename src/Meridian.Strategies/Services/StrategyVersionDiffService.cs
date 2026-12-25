using Meridian.Contracts.Workstation;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;

namespace Meridian.Strategies.Services;

/// <summary>
/// Explains what changed between the strategy version a run retained and another version.
/// </summary>
/// <remarks>
/// Read-only. Versions are reached only through runs visible to the caller's scope: the artifact
/// registry is content-addressed and unscoped, so an artifact id is never accepted from a client.
/// The result describes the existing promotion check; it does not replace or relax it.
/// </remarks>
public sealed class StrategyVersionDiffService(
    IStrategyRepository repository,
    StrategyArtifactRegistry artifacts,
    ScopedStrategyDesignStore? designs = null)
{
    internal const string CurrentDraftLabel = "Current saved design";

    /// <summary>
    /// Compares <paramref name="runId"/> with <paramref name="againstRunId"/>, or with the current
    /// saved Designer draft when no second run is named. Returns null when a named run is not visible.
    /// </summary>
    public async Task<StrategyVersionDiffDto?> GetAsync(
        string runId,
        string? againstRunId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scope);

        var run = await repository.GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        var baseLabel = RunLabel(run);
        var baseArtifact = await GetArtifactAsync(run, ct).ConfigureAwait(false);
        if (baseArtifact is null)
        {
            return Unavailable(run, StrategyVersionDiffTokens.StatusUnversioned, baseLabel, string.Empty,
                "This run did not retain a strategy version, so its inputs cannot be compared.");
        }

        if (!string.IsNullOrWhiteSpace(againstRunId))
        {
            var other = await repository.GetVisibleRunAsync(againstRunId, scope, ct).ConfigureAwait(false);
            if (other is null)
                return null;

            var otherArtifact = await GetArtifactAsync(other, ct).ConfigureAwait(false);
            return otherArtifact is null
                ? Unavailable(run, StrategyVersionDiffTokens.StatusUnversioned, baseLabel, RunLabel(other),
                    "The comparison run did not retain a strategy version, so its inputs cannot be compared.")
                : Build(run, baseArtifact, baseLabel, otherArtifact, RunLabel(other), revisionNote: null);
        }

        if (baseArtifact.Route != StrategyAuthoringRoute.Designer || baseArtifact.DesignerDocument is null ||
            designs is null || !StrategyRunRepositoryVisibility.TryCreateScopeKey(scope, out _) ||
            run.ParameterSet is not { } parameters ||
            !parameters.TryGetValue(DesignerDocumentLiveSource.DesignerDocumentParameterKey, out var documentId))
        {
            return Unavailable(run, StrategyVersionDiffTokens.StatusNoComparison, baseLabel, string.Empty,
                "Choose a second run of this strategy to compare versions. Only saved Designer strategies have a current design to compare against.");
        }

        var draft = await designs.GetAsync(scope, documentId, revision: null, ct).ConfigureAwait(false);
        if (draft is null)
        {
            return Unavailable(run, StrategyVersionDiffTokens.StatusNoComparison, baseLabel, CurrentDraftLabel,
                "The saved design this run was built from is no longer available.");
        }

        var retainedRevision = parameters.GetValueOrDefault(DesignerStrategyVersion.DraftRevisionKey);
        var resaved = !string.Equals(retainedRevision, draft.Revision, StringComparison.Ordinal);
        return Build(run, baseArtifact, baseLabel, WithDocument(run, baseArtifact, draft), CurrentDraftLabel,
            resaved ? "The design was saved again after this run. Review requires a backtest of the latest saved revision." : null);
    }

    /// <summary>
    /// The artifact the current draft would produce under the run's own execution assumptions,
    /// except for cost settings the draft authors itself, which replace the run's.
    /// </summary>
    /// <remarks>
    /// A draft that drops its authored costs would run under whichever preset is chosen at launch,
    /// which is unknown here; the run's realism is kept and the diff reports the cost source change.
    /// </remarks>
    private static StrategyArtifact WithDocument(StrategyRunEntry run, StrategyArtifact baseArtifact, StrategyDesignDocument draft)
    {
        var parameters = new Dictionary<string, string>(baseArtifact.Parameters, StringComparer.Ordinal);
        var executionRealism = baseArtifact.ExecutionRealism;
        if (DesignerAuthoredInputs.HasCostAssumptions(draft) &&
            DesignerAuthoredInputs.Validate(draft).All(static problem => problem.Severity != "error") &&
            DesignerAuthoredInputs.ResolveCostSettings(draft) is { } authored &&
            run.ExecutionRealism is { } realism &&
            parameters.ContainsKey(DesignerStrategyVersion.RealismKey) &&
            !DesignerAuthoredInputs.Matches(realism, authored))
        {
            var drafted = DesignerAuthoredInputs.ApplyTo(realism, authored);
            parameters[DesignerStrategyVersion.RealismKey] = DesignerStrategyVersion.ComputeRealismHash(drafted);
            executionRealism = drafted.ToCanonicalString();
        }

        if (parameters.TryGetValue(DesignerStrategyVersion.RealismKey, out var realismHash))
            parameters[DesignerStrategyVersion.VersionKey] = DesignerStrategyVersion.Compute(draft, realismHash);

        return baseArtifact with
        {
            SourceRevision = DesignerDocumentRevision.ComputeHash(draft),
            Parameters = parameters,
            Universe = draft.Universe,
            DataDependency = draft.DatasetReference,
            ExecutionRealism = executionRealism,
            RiskLimits = DesignerAuthoredInputs.ToRiskLimitMap(draft),
            DesignerDocument = draft
        };
    }

    private static StrategyVersionDiffDto Build(
        StrategyRunEntry run,
        StrategyArtifact baseArtifact,
        string baseLabel,
        StrategyArtifact target,
        string targetLabel,
        string? revisionNote)
    {
        var baseId = baseArtifact.ComputeId();
        var targetId = target.ComputeId();
        var identical = string.Equals(baseId, targetId, StringComparison.Ordinal);
        var sections = StrategyArtifactDiff.Compare(baseArtifact, target);
        var changed = sections.Where(static section => section.State == StrategyVersionDiffTokens.Changed)
            .Select(static section => CategoryLabel(section.Category)).ToArray();
        var summary = identical
            ? revisionNote ?? "No governed input changed between these versions."
            : changed.Length == 0
                ? "The versions differ, but no itemized change is available."
                : $"Changed: {string.Join(", ", changed)}. An approval of one version does not cover the other.";

        return new StrategyVersionDiffDto(run.RunId, StrategyVersionDiffTokens.StatusCompared, baseId, baseLabel,
            targetId, targetLabel, baseArtifact.Route.ToString(), identical,
            ApprovalReusable: identical && revisionNote is null, summary, sections);
    }

    private static StrategyVersionDiffDto Unavailable(
        StrategyRunEntry run, string status, string baseLabel, string targetLabel, string summary) =>
        new(run.RunId, status, run.StrategyArtifactId, baseLabel, null, targetLabel, null,
            IsIdentical: false, ApprovalReusable: false, summary, []);

    private async Task<StrategyArtifact?> GetArtifactAsync(StrategyRunEntry run, CancellationToken ct) =>
        StrategyArtifact.IsValidId(run.StrategyArtifactId)
            ? await artifacts.GetAsync(run.StrategyArtifactId!, ct).ConfigureAwait(false)
            : null;

    private static string RunLabel(StrategyRunEntry run) => $"{run.RunType} run {run.RunId}";

    private static string CategoryLabel(StrategyVersionChangeCategory category) => category switch
    {
        StrategyVersionChangeCategory.Parameters => "parameters",
        StrategyVersionChangeCategory.Universe => "universe",
        StrategyVersionChangeCategory.DecisionRules => "decision rules",
        StrategyVersionChangeCategory.CostAssumptions => "cost assumptions",
        StrategyVersionChangeCategory.RiskLimits => "risk limits",
        _ => "data dependency"
    };
}
