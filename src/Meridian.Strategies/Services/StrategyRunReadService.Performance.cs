using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

public sealed partial class StrategyRunReadService
{
    // Retained numbers and coverage vary by engine. The same evidence determines
    // every result shown in the workspace, briefings, comparisons and CSV export.
    internal readonly record struct RunPerformance(
        decimal? NetPnl, decimal? TotalReturn, decimal? FinalEquity, decimal? MaxDrawdown,
        double? SharpeRatio, string? Methodology);

    /// <summary>Returns monetary P&amp;L only when supported by retained run evidence.</summary>
    public static decimal? GetRetainedNetPnl(StrategyRunEntry run) => ReadPerformance(run).NetPnl;

    /// <summary>
    /// Decides the figures of a run whose retained metrics are not its own measurement: an
    /// account-bound paper session (whole-account figures, all withheld), a Lean import (only
    /// what the report supplied) or a copy of Strategy Builder evidence (only what it kept). Returns false for every other run, whose metrics are read as
    /// measured. Every read model that shows a run's return or drawdown applies this decision.
    /// </summary>
    internal static bool TryReadAccountOrImportedPerformance(StrategyRunEntry run, out RunPerformance performance)
    {
        performance = default;
        if (run.Metrics is not { } result)
            return false;

        // Account-bound paper sessions use the entire account even if the session
        // ends before its first snapshot or the adapter supplies no accounting rows.
        if (IsLiveFeed(run, result) && run.RunType == RunType.Paper && run.FundAccountId.HasValue)
            return true;

        if (run.HasSummaryOnlyResult && result.CoveredCallPerformance is null &&
            string.Equals(result.EngineMetadata?.EngineId, "Lean", StringComparison.OrdinalIgnoreCase))
        {
            performance = ReadLeanPerformance(result);
            return true;
        }

        // The record kept the engine's headline figures and the drawdown percentage, not its amount.
        if (run.IsStrategyBuilderEvidence)
        {
            var hasSharpe = result.EngineMetadata?.ImportedMetrics?.SharpeRatio == true && result.Metrics.SharpeRatio != 0d;
            performance = new RunPerformance(
                result.Metrics.NetPnl, result.Metrics.TotalReturn, result.Metrics.FinalEquity, MaxDrawdown: null,
                hasSharpe ? result.Metrics.SharpeRatio : null, hasSharpe ? NativeSharpeMethodology : null);
            return true;
        }

        return false;
    }

    private const string NativeSharpeMethodology = "Meridian · mean daily excess return over sample volatility (365 days)";

    private static bool IsLiveFeed(StrategyRunEntry run, BacktestResult result) =>
        run.RunType is RunType.Live or RunType.Paper && result.Request.DataRoot == "live-feed";

    private static RunPerformance ReadPerformance(StrategyRunEntry run)
    {
        if (run.Metrics is not { } result)
            return default;
        if (TryReadAccountOrImportedPerformance(run, out var decided))
            return decided;

        var live = IsLiveFeed(run, result);
        var overlay = result.CoveredCallPerformance;
        if (overlay is { EquityCurve.Count: 0 })
            return default;
        if (run.HasSummaryOnlyResult && overlay is null)
        {
            // Native paper accounting snapshots describe the whole account. A
            // strategy allocation is required to treat its trajectory as this run's.
            if (!live || result.Snapshots.Any(s => s.AccountingPositions is not null))
                return default;
        }

        if (overlay is null && !live && result.Snapshots.Count == 0 && result.TotalEventsProcessed == 0
            && (run.OutputMetadata.GetValueOrDefault("retainedDetail") != "summary"
                || run.OutputMetadata.GetValueOrDefault("snapshotCount") == "0"))
            return default;

        var metrics = result.Metrics;
        decimal? totalReturn = metrics.InitialCapital == 0m || ((live || overlay is not null) && metrics.InitialCapital < 0m)
            ? null : metrics.TotalReturn;
        var methodology = overlay switch
        {
            { HasAnnualizedRisk: false } or { EquityCurve.Count: < 2 } => null,
            { } when metrics.InitialCapital <= 0m => null,
            { } => "Covered call · CAGR less risk-free rate over annualized volatility (252 days)",
            _ when live => "Live tracker · mean daily return over sample volatility (252 days, zero risk-free rate)",
            _ when MapEngine(run) == StrategyRunEngine.MeridianNative => NativeSharpeMethodology,
            _ => null
        };

        // The engines also use zero for insufficient data or constant returns.
        // Only claim a measured zero if the retained series can distinguish it.
        var hasRatio = methodology is not null && (metrics.SharpeRatio != 0d || HasSharpeVariation(result, live));
        return new RunPerformance(metrics.NetPnl, totalReturn, metrics.FinalEquity, metrics.MaxDrawdown,
            hasRatio ? metrics.SharpeRatio : null,
            hasRatio && double.IsFinite(metrics.SharpeRatio) ? methodology : null);
    }

    private static RunPerformance ReadLeanPerformance(BacktestResult result)
    {
        var metrics = result.Metrics;
        var reported = result.EngineMetadata!.ImportedMetrics;
        // Legacy imports defaulted absent or malformed ratios to zero. A nonzero
        // ratio came from the report, but the initial capital could be a fallback.
        var hasReturn = reported?.TotalReturn ?? metrics.TotalReturn != 0m;
        var hasSharpe = reported?.SharpeRatio ?? metrics.SharpeRatio != 0d;
        var hasAmounts = reported?.StartingCapital == true && hasReturn;
        return new RunPerformance(
            hasAmounts ? metrics.NetPnl : null,
            hasReturn ? metrics.TotalReturn : null,
            hasAmounts ? metrics.FinalEquity : null,
            MaxDrawdown: null,
            hasSharpe ? metrics.SharpeRatio : null,
            hasSharpe && double.IsFinite(metrics.SharpeRatio) ? "Lean · reported Sharpe Ratio" : null);
    }

    private static bool HasSharpeVariation(BacktestResult result, bool live)
    {
        if (result.CoveredCallPerformance is { } overlay)
        {
            var previous = result.Metrics.InitialCapital;
            decimal? first = null;
            foreach (var point in overlay.EquityCurve)
            {
                if (previous <= 0m)
                    return false;
                var daily = (point.Equity - previous) / previous;
                if (first.HasValue && first.Value != daily)
                    return true;
                first = daily;
                previous = point.Equity;
            }
            return false;
        }
        if (result.Snapshots.Count < 2)
            return false;

        var request = result.Request;
        var excess = result.Snapshots.Select(snapshot =>
        {
            var rate = request.RiskFreeRateSeries?.GetValueOrDefault(snapshot.Date, request.RiskFreeRate) ?? request.RiskFreeRate;
            return (double)snapshot.DailyReturn - (live ? 0d : rate / 365d);
        }).ToArray();
        var mean = excess.Average();
        return Math.Sqrt(excess.Sum(value => (value - mean) * (value - mean)) / (excess.Length - 1)) >= 1e-10;
    }
}
