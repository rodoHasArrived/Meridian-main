using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Services;

/// <summary>
/// Evidence the promotion review reads besides the policy: the live cooling-off wait, the
/// theses a run was researched under, and the expected-behaviour envelope recorded at approval.
/// </summary>
public sealed partial class PromotionService
{
    /// <summary>How many parents are followed to find the backtest a paper run descends from.</summary>
    private const int MaxResearchLineageDepth = 8;

    /// <summary>
    /// The cooling-off reading for a live promotion of <paramref name="run"/>, or null when the
    /// target is paper or no wait applies. The revision is first seen at the start of the earliest
    /// retained run of the same strategy artifact, the run itself included.
    /// </summary>
    private async Task<PromotionCoolingOffStatus?> ReadCoolingOffAsync(
        StrategyRunEntry run,
        RunType targetRunType,
        CancellationToken ct)
    {
        if (targetRunType != RunType.Live || _coolingOff is not { } options || options.LivePeriod <= TimeSpan.Zero)
            return null;

        var firstSeen = run.StartedAt;
        if (StrategyArtifact.IsValidId(run.StrategyArtifactId))
        {
            // Only runs retained in the run's own tenant and company count: another book's history
            // of the same code never shortens this book's wait.
            var retainedScope = StrategyRunRepositoryVisibility.RetainedScopeOf(run);
            await foreach (var candidate in _repository.GetRunsAsync(run.StrategyId, ct).ConfigureAwait(false))
            {
                if (string.Equals(candidate.StrategyArtifactId, run.StrategyArtifactId, StringComparison.Ordinal) &&
                    StrategyRunRepositoryVisibility.IsVisible(candidate, retainedScope) &&
                    candidate.StartedAt < firstSeen)
                {
                    firstSeen = candidate.StartedAt;
                }
            }
        }

        var endsAt = firstSeen + options.LivePeriod;
        var remaining = endsAt - DateTimeOffset.UtcNow;
        return new PromotionCoolingOffStatus(
            options.LivePeriod,
            firstSeen,
            endsAt,
            remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
            run.StrategyArtifactId);
    }

    /// <summary>
    /// Why <paramref name="run"/> may not be promoted because it was retired, or null when no
    /// retirement post-mortem is retained for it. Run ids are unique, so any retained post-mortem
    /// of the run counts: the check fails closed rather than reading the run as active. A store
    /// that cannot be read throws, so the approval fails rather than ignoring the retirement.
    /// </summary>
    private async Task<string?> ReadRetirementBlockerAsync(StrategyRunEntry run, CancellationToken ct)
    {
        if (_retirements is null)
            return null;

        var load = await _retirements.LoadAsync(ct).ConfigureAwait(false);
        var retired = load.PostMortems
            .Where(item => string.Equals(item.RunId, run.RunId, StringComparison.Ordinal))
            .OrderBy(static item => item.RetiredAt)
            .FirstOrDefault();
        return retired is null
            ? null
            : string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{PromotionApprovalBlockerCodes.RunRetired}: the run was retired at {retired.RetiredAt:u} ({retired.ReasonCode}). A retired run is not promoted; promote a new run of the strategy instead.");
    }

    /// <summary>
    /// The theses the run was researched under, read in the caller's scope or, for an unscoped
    /// read, in the scope the run retained. A failure to read them never fails the evaluation.
    /// </summary>
    private async Task<IReadOnlyList<PromotionThesisLink>> ReadThesesAsync(
        StrategyRunEntry run,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        if (_theses is null)
            return [];

        try
        {
            var readScope = scope ?? StrategyRunRepositoryVisibility.RetainedScopeOf(run);
            var linked = await _theses.GetForRunAsync(run.RunId, readScope, ct).ConfigureAwait(false);
            if (linked is null || linked.Theses.Count == 0)
                return [];

            var links = new List<PromotionThesisLink>(linked.Theses.Count);
            foreach (var link in linked.Theses)
            {
                var thesis = await _theses.GetAsync(link.ThesisId, readScope, ct).ConfigureAwait(false);
                if (thesis is null)
                    continue;
                links.Add(new PromotionThesisLink(
                    link.ThesisId,
                    link.Title,
                    link.Relation,
                    link.Rationale,
                    link.InvalidatedBy,
                    link.ExpectedSign,
                    thesis.Status,
                    link.LatestConclusion,
                    thesis.Trials.CandidateCount,
                    thesis.Trials.WithdrawnCandidateCount,
                    thesis.Trials.BacktestsOfCandidateVersions,
                    thesis.Trials.OtherBacktestsOfCandidateStrategies,
                    thesis.Trials.Statement));
            }

            return links;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Investment theses for run {RunId} could not be read for its promotion review.", run.RunId);
            return [];
        }
    }

    /// <summary>
    /// The badge for the latest retained cross-engine reconciliation of <paramref name="run"/>.
    /// Evidence only: it changes no eligibility, blocker or decision, and a store that cannot be
    /// read shows the run as not checked rather than failing the evaluation.
    /// </summary>
    private async Task<PromotionCrossEngineReproduction> ReadCrossEngineReproductionAsync(StrategyRunEntry run, CancellationToken ct)
    {
        if (_crossEngineReproductions is null)
            return PromotionCrossEngineReproduction.NotChecked();

        try
        {
            var load = await _crossEngineReproductions.LoadAsync(ct).ConfigureAwait(false);
            var latest = load.Records
                .Where(record => string.Equals(record.RunId, run.RunId, StringComparison.Ordinal))
                .OrderBy(static record => record.RecordedAt)
                .LastOrDefault();
            if (latest is not null)
                return PromotionCrossEngineReproduction.From(latest);

            return load.UnreadableLines > 0
                ? PromotionCrossEngineReproduction.NotChecked(
                    $"no readable cross-engine reconciliation is retained for this run ({load.UnreadableLines} retained line(s) could not be read).")
                : PromotionCrossEngineReproduction.NotChecked();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Cross-engine reconciliations for run {RunId} could not be read for its promotion review.", run.RunId);
            return PromotionCrossEngineReproduction.NotChecked("the retained cross-engine reconciliations could not be read.");
        }
    }

    /// <summary>
    /// Builds the envelope recorded with an approval: the test windows of the research run's
    /// retained walk-forward report when it resolves and every window retained its detail,
    /// otherwise the research backtest itself, flagged in-sample. When the research retained only
    /// summary figures the envelope says so (<see cref="ExpectedBehaviourEnvelopeBasis.DetailNotRetained"/>). For a paper run the research is the nearest backtest it descends from
    /// with the same strategy artifact. Returns null, and never refuses the approval, when no
    /// retained result can be read.
    /// </summary>
    private async Task<ExpectedBehaviourEnvelope?> BuildExpectedBehaviourAsync(StrategyRunEntry source, CancellationToken ct)
    {
        try
        {
            var research = source.RunType == RunType.Backtest
                ? source
                : await FindResearchAncestorAsync(source, ct).ConfigureAwait(false);
            if (research?.Metrics is null)
                return null;

            var recordedAt = DateTimeOffset.UtcNow;
            if (research.WalkForwardEvidence?.ReportId is { } reportId && _walkForwardReports is not null)
            {
                var (evidence, _) = await ResolveWalkForwardReportAsync(research, reportId, ct).ConfigureAwait(false);
                var report = evidence is null ? null : await _walkForwardReports.FindAsync(reportId, ct).ConfigureAwait(false);
                if (report is { Windows.Count: > 0 })
                {
                    var tests = await _repository
                        .GetRunsByIdsAsync(report.Windows.Select(static window => window.TestRunId).ToArray(), ct)
                        .ConfigureAwait(false);
                    var results = new List<BacktestResult>(report.Windows.Count);
                    foreach (var window in report.Windows)
                    {
                        // A window counts only when its test run is still the one the report hashed.
                        var test = tests.FirstOrDefault(candidate =>
                            string.Equals(candidate.RunId, window.TestRunId, StringComparison.Ordinal) &&
                            string.Equals(candidate.InputHashSha256, window.TestInputHashSha256, StringComparison.Ordinal));
                        if (test?.Metrics is not { } metrics || !StrategyRunReadService.RetainsBehaviourDetail(test))
                        {
                            results.Clear();
                            break;
                        }

                        results.Add(metrics);
                    }

                    if (results.Count > 0)
                    {
                        return ExpectedBehaviourCalculator.Build(
                            ExpectedBehaviourEnvelopeBasis.WalkForwardOutOfSample,
                            report.Windows.Select(static window => window.TestRunId).ToArray(),
                            report.ReportId,
                            results,
                            recordedAt);
                    }
                }
            }

            // A trimmed or summary-only result would read as a run that never traded. Record that
            // nothing could be read rather than an empty envelope that looks like evidence.
            if (!StrategyRunReadService.RetainsBehaviourDetail(research))
            {
                return ExpectedBehaviourCalculator.DetailNotRetained(
                    [research.RunId], research.Metrics.Request.SlippageBasisPoints, recordedAt);
            }

            return ExpectedBehaviourCalculator.Build(
                ExpectedBehaviourEnvelopeBasis.InSampleBacktest,
                [research.RunId],
                walkForwardReportId: null,
                [research.Metrics],
                recordedAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The expected-behaviour envelope for run {RunId} could not be built; the approval records none.", source.RunId);
            return null;
        }
    }

    private async Task<StrategyRunEntry?> FindResearchAncestorAsync(StrategyRunEntry run, CancellationToken ct)
    {
        var current = run;
        for (var depth = 0; depth < MaxResearchLineageDepth && !string.IsNullOrWhiteSpace(current.ParentRunId); depth++)
        {
            var parent = await _repository.GetRunByIdAsync(current.ParentRunId, ct).ConfigureAwait(false);
            if (parent is null ||
                (run.StrategyArtifactId is not null &&
                 !string.Equals(parent.StrategyArtifactId, run.StrategyArtifactId, StringComparison.Ordinal)))
            {
                return null;
            }

            if (parent.RunType == RunType.Backtest)
                return parent;
            current = parent;
        }

        return null;
    }
}
