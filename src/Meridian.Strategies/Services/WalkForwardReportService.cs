using Meridian.Backtesting.Sdk;
using Meridian.FSharp.Trading;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

/// <summary>A training backtest and the later backtest that tests it out of sample.</summary>
public sealed record WalkForwardWindowRequest(string TrainingRunId, string TestRunId);

/// <summary>Request to derive a retained walk-forward report for a run.</summary>
public sealed record CreateWalkForwardReportRequest(IReadOnlyList<WalkForwardWindowRequest>? Windows);

/// <summary>A retained backtest that can serve as a training or test window for a run.</summary>
public sealed record WalkForwardCandidateRun(string RunId, DateOnly From, DateOnly To, double SharpeRatio);

/// <summary>The reports retained for a run and the backtests a new one can be derived from.</summary>
public sealed record WalkForwardReportList(
    IReadOnlyList<RetainedWalkForwardReport> Reports,
    IReadOnlyList<WalkForwardCandidateRun> Candidates);

/// <summary>Outcome of deriving a report: exactly one of the report and the refusal is set, or neither when the run was not found.</summary>
public sealed record WalkForwardReportCreation(RetainedWalkForwardReport? Report, string? Refusal);

/// <summary>
/// Derives walk-forward reports from retained backtests. The caller names the runs; every figure is
/// computed here from what those runs retained, and all of them must be the exact strategy artifact
/// of the run the report supports.
/// </summary>
public sealed class WalkForwardReportService(
    IStrategyRepository repository,
    IWalkForwardReportStore store,
    TimeProvider? timeProvider = null)
{
    private const int MaxWindows = 200;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>Lists reports and candidate backtests, or returns null when the run is not visible.</summary>
    public async Task<WalkForwardReportList?> ListAsync(string runId, StrategyRunReadScope? scope, CancellationToken ct = default)
    {
        if (await FindRunAsync(runId, scope, ct).ConfigureAwait(false) is not { } run)
            return null;

        var reports = await store.ListForRunAsync(runId, ct).ConfigureAwait(false);
        var candidates = (await FindSiblingBacktestsAsync(run, scope, ct).ConfigureAwait(false))
            .Select(static sibling => new WalkForwardCandidateRun(
                sibling.RunId, sibling.Metrics!.Request.From, sibling.Metrics.Request.To, sibling.Metrics.Metrics.SharpeRatio))
            .OrderBy(static candidate => candidate.From).ThenBy(static candidate => candidate.To)
            .ThenBy(static candidate => candidate.RunId, StringComparer.Ordinal)
            .ToArray();
        return new WalkForwardReportList(reports, candidates);
    }

    public async Task<WalkForwardReportCreation> CreateAsync(
        string runId,
        IReadOnlyList<WalkForwardWindowRequest>? windows,
        string actor,
        StrategyRunReadScope? scope,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (await FindRunAsync(runId, scope, ct).ConfigureAwait(false) is not { } run)
            return new(null, null);
        if (!PromotionService.HasSuccessfulRetainedCompletion(run))
            return Refuse("The run did not complete successfully.");
        if (!StrategyArtifact.IsValidId(run.StrategyArtifactId) || string.IsNullOrWhiteSpace(run.InputHashSha256))
            return Refuse("The run has no retained strategy artifact to bind a walk-forward report to.");
        if (windows is not { Count: > 0 and <= MaxWindows })
            return Refuse($"Specify between 1 and {MaxWindows} walk-forward windows.");

        var pairs = new List<(StrategyRunEntry Training, StrategyRunEntry Test)>(windows.Count);
        foreach (var window in windows)
        {
            var (training, trainingRefusal) = await ResolveWindowRunAsync(run, window?.TrainingRunId, "Training", scope, ct).ConfigureAwait(false);
            if (training is null)
                return Refuse(trainingRefusal!);
            var (test, testRefusal) = await ResolveWindowRunAsync(run, window!.TestRunId, "Test", scope, ct).ConfigureAwait(false);
            if (test is null)
                return Refuse(testRefusal!);
            pairs.Add((training, test));
        }

        pairs.Sort(static (left, right) => left.Test.Metrics!.Request.From.CompareTo(right.Test.Metrics!.Request.From));
        var riskFreeRate = pairs[0].Test.Metrics!.Request.RiskFreeRate;
        if (pairs.Any(pair => pair.Test.Metrics!.Request.RiskFreeRate != riskFreeRate))
            return Refuse("The test runs use different risk-free rates, so their returns cannot be stitched.");
        if (pairs.Any(static pair => pair.Test.Metrics!.Request.RiskFreeRateSeries is not null))
            return Refuse("A test run uses a dated risk-free series, which a stitched Sharpe ratio does not support.");

        OutOfSampleSeries series;
        try
        {
            series = Stitch(pairs, riskFreeRate);
        }
        catch (Exception ex) when (ex is ArgumentException or ArithmeticException)
        {
            return Refuse($"The windows cannot be stitched: {ex.Message}");
        }

        var meanTraining = pairs.Average(static pair => pair.Training.Metrics!.Metrics.SharpeRatio);
        var meanTest = pairs.Average(static pair => pair.Test.Metrics!.Metrics.SharpeRatio);
        if (!(meanTraining > 0d))
            return Refuse("The training runs have no positive mean Sharpe ratio, so out-of-sample degradation is undefined.");

        var report = new RetainedWalkForwardReport(
            ReportId: string.Empty,
            run.RunId,
            run.StrategyArtifactId!,
            run.InputHashSha256,
            scope?.TenantId,
            scope?.CompanyId,
            pairs.Select(static pair => new RetainedWalkForwardWindow(
                pair.Training.RunId, pair.Training.InputHashSha256!, pair.Training.Metrics!.Request.From,
                pair.Training.Metrics.Request.To, pair.Training.Metrics.Metrics.SharpeRatio,
                pair.Test.RunId, pair.Test.InputHashSha256!, pair.Test.Metrics!.Request.From,
                pair.Test.Metrics.Request.To, pair.Test.Metrics.Metrics.SharpeRatio)).ToArray(),
            OutOfSampleSharpeRatio: series.Sharpe,
            OutOfSampleMaxDrawdownPercent: (decimal)series.MaxDrawdown,
            DegradationRatio: meanTest / meanTraining,
            OutOfSampleDays: series.Count,
            Disclosures: BuildDisclosures(pairs, await FindSiblingBacktestsAsync(run, scope, ct).ConfigureAwait(false)),
            RecordedBy: actor,
            RecordedAt: _timeProvider.GetUtcNow()).Seal();
        if (report.ToEvidence().Validate() is { } invalid)
            return Refuse(invalid);

        await store.AppendAsync(report, ct).ConfigureAwait(false);
        return new(report, null);
    }

    private static WalkForwardReportCreation Refuse(string reason) => new(null, reason);

    private async Task<(StrategyRunEntry? Run, string? Refusal)> ResolveWindowRunAsync(
        StrategyRunEntry subject, string? runId, string role, StrategyRunReadScope? scope, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runId))
            return (null, $"{role} run id is required for every window.");
        var run = await FindRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return (null, $"{role} run '{runId}' was not found.");
        if (!string.Equals(run.StrategyArtifactId, subject.StrategyArtifactId, StringComparison.Ordinal))
            return (null, $"{role} run '{runId}' is not the same strategy artifact as the run the report supports.");
        if (!IsUsableBacktest(run))
            return (null, $"{role} run '{runId}' is not a completed backtest on real data with at least two retained daily returns.");
        return (run, null);
    }

    private static bool IsUsableBacktest(StrategyRunEntry run) =>
        run.RunType == RunType.Backtest
        && PromotionService.HasSuccessfulRetainedCompletion(run)
        && !string.IsNullOrWhiteSpace(run.InputHashSha256)
        && run.Metrics is { } result
        && double.IsFinite(result.Metrics.SharpeRatio)
        && (string.IsNullOrWhiteSpace(run.DataProvenanceToken)
            || string.Equals(run.DataProvenanceToken.Trim(), "real", StringComparison.OrdinalIgnoreCase))
        && (StrategyRunRepositoryVisibility.IsCoveredCall(run.StrategyId)
            ? result.CoveredCallPerformance is { EquityCurve.Count: > 1 }
            : result.Snapshots is { Count: > 1 });

    // A week allows for weekends and holidays at either end.
    private static bool CoversLessThanItsDates(StrategyRunEntry run)
    {
        var dates = DailyReturns(run.Metrics!).Select(static item => item.Date).ToArray();
        return dates.Min() > run.Metrics!.Request.From.AddDays(7) || dates.Max() < run.Metrics.Request.To.AddDays(-7);
    }

    private static OutOfSampleSeries Stitch(
        IReadOnlyList<(StrategyRunEntry Training, StrategyRunEntry Test)> pairs, double riskFreeRate)
    {
        var series = new OutOfSampleSeries(riskFreeRate);
        foreach (var (training, test) in pairs)
        {
            var trainingRange = training.Metrics!.Request;
            var testRange = test.Metrics!.Request;
            series.BeginWindow(trainingRange.From, trainingRange.To, testRange.From, testRange.To);
            foreach (var (date, dailyReturn) in DailyReturns(test.Metrics))
                series.Add(date, dailyReturn);
        }

        return series;
    }

    // Covered Call snapshots hold the underlying account only; its option-inclusive curve is the strategy's return.
    private static IEnumerable<(DateOnly Date, double Return)> DailyReturns(BacktestResult result)
    {
        if (result.CoveredCallPerformance is not { } overlay)
        {
            foreach (var snapshot in result.Snapshots)
                yield return (snapshot.Date, (double)snapshot.DailyReturn);
            yield break;
        }

        var previous = result.Metrics.InitialCapital;
        foreach (var point in overlay.EquityCurve)
        {
            yield return (point.Date, previous > 0m ? (double)(point.Equity / previous - 1m) : double.NaN);
            previous = point.Equity;
        }
    }

    private static string[] BuildDisclosures(
        IReadOnlyList<(StrategyRunEntry Training, StrategyRunEntry Test)> pairs,
        IReadOnlyList<StrategyRunEntry> siblings)
    {
        var disclosures = new List<string>
        {
            "Every window ran one fixed strategy revision. Parameters were not selected again in each training window, so this does not show that the selection process holds out of sample.",
            "Capital is re-normalized at each window boundary, so compounding across windows is approximated."
        };

        var gapDays = 0;
        for (var index = 1; index < pairs.Count; index++)
            gapDays += pairs[index].Test.Metrics!.Request.From.DayNumber - pairs[index - 1].Test.Metrics!.Request.To.DayNumber - 1;
        if (gapDays > 0)
            disclosures.Add($"The test windows leave {gapDays} calendar day(s) between them untested.");

        var used = pairs.SelectMany(static pair => new[] { pair.Training.RunId, pair.Test.RunId }).ToHashSet(StringComparer.Ordinal);
        var omitted = siblings.Count(run => !used.Contains(run.RunId));
        if (omitted > 0)
            disclosures.Add($"{omitted} other completed backtest(s) of this revision exist and are not in the report; the windows were chosen by the person who recorded it.");

        var partial = pairs.SelectMany(static pair => new[] { pair.Training, pair.Test })
            .DistinctBy(static run => run.RunId, StringComparer.Ordinal).Count(CoversLessThanItsDates);
        if (partial > 0)
            disclosures.Add($"{partial} window run(s) hold daily returns for only part of the dates they state.");

        var undeclared = pairs.SelectMany(static pair => new[] { pair.Training, pair.Test })
            .Where(static run => string.IsNullOrWhiteSpace(run.DataProvenanceToken))
            .Select(static run => run.RunId).Distinct(StringComparer.Ordinal).Count();
        if (undeclared > 0)
            disclosures.Add($"{undeclared} window run(s) do not declare whether their market data is real.");
        return [.. disclosures];
    }

    private async Task<IReadOnlyList<StrategyRunEntry>> FindSiblingBacktestsAsync(
        StrategyRunEntry subject, StrategyRunReadScope? scope, CancellationToken ct)
    {
        var siblings = new List<StrategyRunEntry>();
        if (!StrategyArtifact.IsValidId(subject.StrategyArtifactId))
            return siblings;
        await foreach (var run in repository.GetRunsAsync(subject.StrategyId, ct).ConfigureAwait(false))
        {
            if (string.Equals(run.StrategyArtifactId, subject.StrategyArtifactId, StringComparison.Ordinal)
                && IsUsableBacktest(run) && PromotionService.IsVisibleToPromotionScope(run, scope))
                siblings.Add(run);
        }

        return siblings.DistinctBy(static run => run.RunId, StringComparer.Ordinal).ToArray();
    }

    private async Task<StrategyRunEntry?> FindRunAsync(string runId, StrategyRunReadScope? scope, CancellationToken ct)
    {
        var run = await repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
        return run is not null && PromotionService.IsVisibleToPromotionScope(run, scope) ? run : null;
    }
}
