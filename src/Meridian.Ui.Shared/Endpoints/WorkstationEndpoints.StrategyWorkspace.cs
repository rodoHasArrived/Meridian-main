using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Strategy workspace payload and compatibility briefing projections for the workstation API.
/// </summary>
public static partial class WorkstationEndpoints
{
    // PR-03: returns typed DTO instead of anonymous object.
    // Returns null when the strategy run read service is not registered so the route can
    // respond 503 instead of serving fabricated fallback data.
    private static async Task<WorkstationStrategyPayload?> BuildStrategyPayloadAsync(HttpContext context)
    {
        var readService = context.RequestServices.GetService<StrategyRunReadService>();
        if (readService is null)
        {
            return null;
        }

        var scope = ResolveStrategyRunReadScope(context);
        var runs = (await readService
                .GetRunsAsync(new StrategyRunHistoryQuery(Limit: 6), scope, context.RequestAborted)
                .ConfigureAwait(false))
            .ToArray();
        var runDetails = await Task.WhenAll(
                runs.Select(run => readService.GetRunDetailAsync(run.RunId, scope, context.RequestAborted)))
            .ConfigureAwait(false);
        var comparisons = await readService.CompareRunsAsync(runs.Select(run => run.RunId), scope, context.RequestAborted).ConfigureAwait(false);
        var comparisonById = comparisons.ToDictionary(run => run.RunId, StringComparer.Ordinal);
        var retainedCurves = await Task.WhenAll(runs.Select(run => readService.GetEquityCurveAsync(run.RunId, scope, context.RequestAborted))).ConfigureAwait(false);
        var curveById = runs.Zip(retainedCurves).ToDictionary(pair => pair.First.RunId, pair => pair.Second, StringComparer.Ordinal);

        var activeRuns = runs.Count(static run => run.Status is StrategyRunStatus.Running or StrategyRunStatus.Paused);
        var queuedPromotions = runs.Count(static run => run.Promotion is { RequiresReview: true } &&
            run.Promotion.State is StrategyRunPromotionState.CandidateForPaper or StrategyRunPromotionState.CandidateForLive);
        var reviewRuns = runs.Count(static run => run.Promotion?.RequiresReview == true || run.Status is StrategyRunStatus.Failed or StrategyRunStatus.Cancelled);
        var measuredRuns = runs.Count(static run => run.NetPnl.HasValue);
        var winningRuns = runs.Count(static run => run.NetPnl > 0m);
        var winningLabel = measuredRuns == runs.Length
            ? winningRuns.ToString(CultureInfo.InvariantCulture)
            : measuredRuns == 0 ? "Unavailable" : $"{winningRuns} · {measuredRuns} of {runs.Length} measured";
        var latestRun = runs.FirstOrDefault();

        return new WorkstationStrategyPayload(
            Metrics:
            [
                new WorkstationMetricCard("active-runs", "Active Runs", activeRuns.ToString(CultureInfo.InvariantCulture), Tone: "success"),
                new WorkstationMetricCard("queued-runs", "Queued Promotions", queuedPromotions.ToString(CultureInfo.InvariantCulture)),
                new WorkstationMetricCard("review-runs", "Needs Review", reviewRuns.ToString(CultureInfo.InvariantCulture), Tone: "warning"),
                new WorkstationMetricCard("winning-runs", "Positive P&L", winningLabel)
            ],
            Runs: runs
                .Zip(runDetails, (run, detail) =>
                {
                    var curve = curveById.GetValueOrDefault(run.RunId);
                    var points = curve?.Points ?? [];
                    var indices = points.Count <= 24 ? Enumerable.Range(0, points.Count)
                        : Enumerable.Range(0, 24).Select(index => index * (points.Count - 1) / 23);
                    var selectedPoints = indices.Select(index => points[index]).ToArray();
                    var comparison = comparisonById.GetValueOrDefault(run.RunId);
                    return BuildStrategyRunCard(run, detail) with
                    {
                        MaxDrawdown = comparison?.LastUpdatedAt == run.LastUpdatedAt ? comparison.MaxDrawdown : null,
                        TrendValues = selectedPoints.Select(point => point.TotalEquity).ToArray(),
                        TrendDates = selectedPoints.Select(point => point.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray()
                    };
                })
                .ToArray(),
            Comparisons: BuildModeComparisons(runs),
            Timeline: runs.Select(BuildTimelineCard).ToArray(),
            Workspace: new WorkstationStrategyWorkspaceSummary(
                TotalRuns: runs.Length,
                LatestRunId: latestRun?.RunId,
                LatestStrategyName: latestRun?.StrategyName,
                HasLedgerCoverage: runs.Any(static run => !string.IsNullOrWhiteSpace(run.LedgerReference)),
                HasPortfolioCoverage: runs.Any(static run => !string.IsNullOrWhiteSpace(run.PortfolioId)),
                PromotionCandidates: queuedPromotions),
            // The run catalog has no retained scatter, regression or distribution observations.
            PlotTool: null);
    }

    // Returns null when the strategy run read service is not registered so the route can
    // respond 503 instead of serving a fabricated briefing.
    private static async Task<StrategyBriefingDto?> BuildStrategyBriefingAsync(HttpContext context)
    {
        var readService = context.RequestServices.GetService<StrategyRunReadService>();
        if (readService is null)
        {
            return null;
        }

        var scope = ResolveStrategyRunReadScope(context);
        var runs = (await readService
                .GetRunsAsync(new StrategyRunHistoryQuery(Limit: 10), scope, context.RequestAborted)
                .ConfigureAwait(false))
            .ToArray();
        var details = await Task.WhenAll(
                runs.Select(run => readService.GetRunDetailAsync(run.RunId, scope, context.RequestAborted)))
            .ConfigureAwait(false);

        return BuildStrategyBriefingFromRuns(runs, details);
    }

    private static StrategyBriefingDto BuildStrategyBriefingFromRuns(
        IReadOnlyList<StrategyRunSummary> runs,
        IReadOnlyList<StrategyRunDetail?> details)
    {
        var activeRuns = runs.Count(static run => run.Status is StrategyRunStatus.Running or StrategyRunStatus.Paused);
        var promotionCandidates = runs.Count(static run => run.Promotion is { RequiresReview: true } &&
            run.Promotion.State is StrategyRunPromotionState.CandidateForPaper or StrategyRunPromotionState.CandidateForLive);
        var positivePnlRuns = runs.Count(static run => run.NetPnl > 0m);
        var latestRun = runs.FirstOrDefault();
        var alertItems = BuildBriefingAlerts(runs, details);

        return new StrategyBriefingDto(
            Workspace: new StrategyBriefingWorkspaceSummary(
                TotalRuns: runs.Count,
                ActiveRuns: activeRuns,
                PromotionCandidates: promotionCandidates,
                PositivePnlRuns: positivePnlRuns,
                LatestRunId: latestRun?.RunId,
                LatestStrategyName: latestRun?.StrategyName,
                HasLedgerCoverage: runs.Any(static run => !string.IsNullOrWhiteSpace(run.LedgerReference)),
                HasPortfolioCoverage: runs.Any(static run => !string.IsNullOrWhiteSpace(run.PortfolioId)),
                Summary: latestRun is null
                    ? "Start a backtest or restore a saved run to populate the Market Briefing."
                    : $"{activeRuns} active Strategy session(s), {promotionCandidates} promotion candidate(s), and {alertItems.Count} alert(s) on the desk."),
            InsightFeed: BuildBriefingInsightFeed(runs, details, alertItems.Count),
            Watchlists: Array.Empty<WorkstationWatchlist>(),
            RecentRuns: runs
                .Zip(details, static (run, detail) => BuildBriefingRun(run, detail))
                .Take(6)
                .ToArray(),
            SavedComparisons: BuildSavedComparisons(runs),
            Alerts: alertItems,
            WhatChanged: BuildWhatChangedItems(runs));
    }

    private static ResearchBriefingDto ToResearchBriefingDto(StrategyBriefingDto briefing)
        => new(
            Workspace: new ResearchBriefingWorkspaceSummary(
                TotalRuns: briefing.Workspace.TotalRuns,
                ActiveRuns: briefing.Workspace.ActiveRuns,
                PromotionCandidates: briefing.Workspace.PromotionCandidates,
                PositivePnlRuns: briefing.Workspace.PositivePnlRuns,
                LatestRunId: briefing.Workspace.LatestRunId,
                LatestStrategyName: briefing.Workspace.LatestStrategyName,
                HasLedgerCoverage: briefing.Workspace.HasLedgerCoverage,
                HasPortfolioCoverage: briefing.Workspace.HasPortfolioCoverage,
                Summary: briefing.Workspace.Summary),
            InsightFeed: briefing.InsightFeed,
            Watchlists: briefing.Watchlists,
            RecentRuns: briefing.RecentRuns
                .Select(static run => new ResearchBriefingRun(
                    RunId: run.RunId,
                    StrategyName: run.StrategyName,
                    Mode: run.Mode,
                    Status: run.Status,
                    Dataset: run.Dataset,
                    WindowLabel: run.WindowLabel,
                    ReturnLabel: run.ReturnLabel,
                    SharpeLabel: run.SharpeLabel,
                    LastUpdatedLabel: run.LastUpdatedLabel,
                    Notes: run.Notes,
                    PromotionState: run.PromotionState,
                    NetPnl: run.NetPnl,
                    TotalReturn: run.TotalReturn,
                    FinalEquity: run.FinalEquity,
                    DrillIn: ToResearchDrillInLinks(run.DrillIn))
                {
                    SharpeMethodology = run.SharpeMethodology
                })
                .ToArray(),
            SavedComparisons: briefing.SavedComparisons
                .Select(static comparison => new ResearchSavedComparison(
                    ComparisonId: comparison.ComparisonId,
                    StrategyName: comparison.StrategyName,
                    ModeSummary: comparison.ModeSummary,
                    Summary: comparison.Summary,
                    AnchorRunId: comparison.AnchorRunId,
                    Modes: comparison.Modes
                        .Select(static mode => new ResearchSavedComparisonMode(
                            RunId: mode.RunId,
                            Mode: mode.Mode,
                            Status: mode.Status,
                            NetPnl: mode.NetPnl,
                            TotalReturn: mode.TotalReturn,
                            DrillIn: ToResearchDrillInLinks(mode.DrillIn)))
                        .ToArray()))
                .ToArray(),
            Alerts: briefing.Alerts
                .Select(static alert => new ResearchBriefingAlert(
                    AlertId: alert.AlertId,
                    Title: alert.Title,
                    Summary: alert.Summary,
                    Tone: alert.Tone,
                    RunId: alert.RunId,
                    ActionLabel: alert.ActionLabel))
                .ToArray(),
            WhatChanged: briefing.WhatChanged
                .Select(static item => new ResearchWhatChangedItem(
                    ChangeId: item.ChangeId,
                    Title: item.Title,
                    Summary: item.Summary,
                    Category: item.Category,
                    Timestamp: item.Timestamp,
                    RelativeTime: item.RelativeTime,
                    RunId: item.RunId))
                .ToArray());

    private static ResearchRunDrillInLinks ToResearchDrillInLinks(StrategyRunDrillInLinks links)
        => new(
            EquityCurve: links.EquityCurve,
            Fills: links.Fills,
            Attribution: links.Attribution,
            Ledger: links.Ledger,
            CashFlows: links.CashFlows,
            Continuity: links.Continuity);
}
