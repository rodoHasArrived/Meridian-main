using System.Globalization;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Shared comparison service for run compare/diff endpoint flows.
/// </summary>
public sealed class StrategyRunComparisonService
{
    private readonly StrategyRunReadService _readService;

    public StrategyRunComparisonService(StrategyRunReadService readService)
    {
        _readService = readService ?? throw new ArgumentNullException(nameof(readService));
    }

    public Task<IReadOnlyList<StrategyRunComparison>> CompareRunsAsync(
        RunComparisonRequest request,
        CancellationToken ct = default) =>
        CompareRunsCoreAsync(request, scope: null, ct);

    public Task<IReadOnlyList<StrategyRunComparison>> CompareRunsAsync(
        RunComparisonRequest request,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return CompareRunsCoreAsync(request, scope, ct);
    }

    private async Task<IReadOnlyList<StrategyRunComparison>> CompareRunsCoreAsync(
        RunComparisonRequest request,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var comparison = scope is null
            ? await _readService.CompareRunsAsync(request.RunIds, ct).ConfigureAwait(false)
            : await _readService.CompareRunsAsync(request.RunIds, scope, ct).ConfigureAwait(false);
        if (comparison.Count == 0)
            return comparison;

        var engineSet = comparison.Select(static row => row.Engine).Distinct().ToArray();
        var hasMixedEngines = engineSet.Length > 1;
        var sourceWarnings = StrategyRunContractCompatibility.DescribeSourceMixDifferences(comparison
            .Where(static row => row.Mode == StrategyRunMode.Backtest)
            .Select(static row => row.SourceMixHash).ToArray());
        var securityWarnings = StrategyRunContractCompatibility.DescribeSecurityInputDifferences(comparison
            .Where(static row => row.Mode == StrategyRunMode.Backtest)
            .Select(static row => row.SecurityInputsHash).ToArray());

        var basisWarnings = StrategyRunDataBasis.DescribeAll(comparison
            .Where(static row => row.Mode == StrategyRunMode.Backtest)
            .Select(static row => row.DataBasis).ToArray());

        return comparison
            .Select(row =>
            {
                var warnings = new List<string>(row.CompatibilityWarnings ?? Array.Empty<string>());
                if (hasMixedEngines)
                {
                    warnings.Add(
                        $"Cross-engine comparison active ({string.Join(", ", engineSet)}). Validate artifact parity before promoting decisions.");
                }

                if (row.Mode == StrategyRunMode.Backtest)
                {
                    warnings.AddRange(basisWarnings);
                    warnings.AddRange(sourceWarnings);
                    warnings.AddRange(securityWarnings);
                }

                return row with
                {
                    CompatibilityWarnings = warnings
                };
            })
            .ToArray();
    }

    public Task<StrategyRunDiff?> BuildDiffAsync(
        RunDiffRequest request,
        CancellationToken ct = default) =>
        BuildDiffCoreAsync(request, scope: null, ct);

    public Task<StrategyRunDiff?> BuildDiffAsync(
        RunDiffRequest request,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return BuildDiffCoreAsync(request, scope, ct);
    }

    private async Task<StrategyRunDiff?> BuildDiffCoreAsync(
        RunDiffRequest request,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var baseDetail = scope is null
            ? await _readService.GetRunDetailAsync(request.BaseRunId, ct).ConfigureAwait(false)
            : await _readService.GetRunDetailAsync(request.BaseRunId, scope, ct).ConfigureAwait(false);
        var targetDetail = scope is null
            ? await _readService.GetRunDetailAsync(request.TargetRunId, ct).ConfigureAwait(false)
            : await _readService.GetRunDetailAsync(request.TargetRunId, scope, ct).ConfigureAwait(false);
        if (baseDetail is null || targetDetail is null)
            return null;

        var havePositionSnapshots = baseDetail.Portfolio is not null && targetDetail.Portfolio is not null;
        var positions = RetainedPositionComparison.Build(baseDetail.Portfolio, targetDetail.Portfolio, ct);

        var comparisonRows = scope is null
            ? await _readService
                .CompareRunsAsync([baseDetail.Summary.RunId, targetDetail.Summary.RunId], ct)
                .ConfigureAwait(false)
            : await _readService
                .CompareRunsAsync([baseDetail.Summary.RunId, targetDetail.Summary.RunId], scope, ct)
                .ConfigureAwait(false);
        var baseComparison = comparisonRows.FirstOrDefault(row =>
            string.Equals(row.RunId, baseDetail.Summary.RunId, StringComparison.Ordinal));
        var targetComparison = comparisonRows.FirstOrDefault(row =>
            string.Equals(row.RunId, targetDetail.Summary.RunId, StringComparison.Ordinal));

        var parameterChanges = BuildParameterDiff(baseDetail.Parameters, targetDetail.Parameters);
        // The read service checks each metric separately. A covered-call run and
        // a partial external report can both retain genuine summary measurements.
        var baseSummary = baseDetail.Summary;
        var targetSummary = targetDetail.Summary;
        if (baseComparison?.LastUpdatedAt != baseSummary.LastUpdatedAt)
            baseComparison = null;
        if (targetComparison?.LastUpdatedAt != targetSummary.LastUpdatedAt)
            targetComparison = null;

        // An absent denomination on both sides does not establish a common unit.
        var baseCurrency = baseDetail.Portfolio?.LedgerCurrency?.Trim();
        var targetCurrency = targetDetail.Portfolio?.LedgerCurrency?.Trim();
        var comparableMoney = !string.IsNullOrWhiteSpace(baseCurrency)
            && string.Equals(baseCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase);
        var netPnlDelta = comparableMoney ? targetSummary.NetPnl - baseSummary.NetPnl : null;
        var totalReturnDelta = targetSummary.TotalReturn - baseSummary.TotalReturn;
        var metrics = new MetricsDiff(
            NetPnlDelta: netPnlDelta,
            TotalReturnDelta: totalReturnDelta,
            FillCountDelta: targetDetail.ObservedFillCount - baseDetail.ObservedFillCount,
            BaseNetPnl: baseSummary.NetPnl,
            TargetNetPnl: targetSummary.NetPnl,
            BaseTotalReturn: baseSummary.TotalReturn,
            TargetTotalReturn: targetSummary.TotalReturn,
            FinalEquityDelta: comparableMoney ? SubtractNullable(targetSummary.FinalEquity, baseSummary.FinalEquity) : null,
            MaxDrawdownDelta: comparableMoney ? SubtractNullable(targetComparison?.MaxDrawdown, baseComparison?.MaxDrawdown) : null,
            SharpeRatioDelta: baseComparison?.SharpeMethodology is not null &&
                baseComparison.SharpeMethodology == targetComparison?.SharpeMethodology
                    ? SubtractNullable(targetComparison.SharpeRatio, baseComparison.SharpeRatio)
                    : null,
            BaseFinalEquity: baseSummary.FinalEquity,
            TargetFinalEquity: targetSummary.FinalEquity,
            BaseMaxDrawdown: baseComparison?.MaxDrawdown,
            TargetMaxDrawdown: targetComparison?.MaxDrawdown,
            BaseSharpeRatio: baseComparison?.SharpeRatio,
            TargetSharpeRatio: targetComparison?.SharpeRatio,
            NetPnlDeltaValue: WorkstationFinancialValueDto.FromDecimal(netPnlDelta, "NetPnlDelta", comparableMoney ? baseCurrency : null),
            TotalReturnDeltaValue: WorkstationFinancialValueDto.FromDecimal(totalReturnDelta, "TotalReturnDelta"),
            BaseNetPnlValue: WorkstationFinancialValueDto.FromDecimal(baseSummary.NetPnl, "NetPnl", baseCurrency),
            TargetNetPnlValue: WorkstationFinancialValueDto.FromDecimal(targetSummary.NetPnl, "NetPnl", targetCurrency),
            BaseTotalReturnValue: WorkstationFinancialValueDto.FromDecimal(baseSummary.TotalReturn, "TotalReturn"),
            TargetTotalReturnValue: WorkstationFinancialValueDto.FromDecimal(targetSummary.TotalReturn, "TotalReturn"));

        var baseCompleteness = BuildArtifactCompleteness(baseDetail.Summary, baseDetail);
        var targetCompleteness = BuildArtifactCompleteness(targetDetail.Summary, targetDetail);
        var baseStrategyVersion = ResolveStrategyVersion(baseDetail.Parameters);
        var targetStrategyVersion = ResolveStrategyVersion(targetDetail.Parameters);
        var compatibilityWarnings = BuildDiffWarnings(baseDetail, targetDetail, baseCompleteness, targetCompleteness)
            .ToList();
        if (!comparableMoney)
            compatibilityWarnings.Add("Run currencies differ or are incomplete. Monetary differences require a common denomination.");
        if (baseDetail.HasSummaryOnlyResult || targetDetail.HasSummaryOnlyResult)
            compatibilityWarnings.Add("Summary-only results may lack individual measurements. Review the retained engine evidence.");
        if (!havePositionSnapshots)
            compatibilityWarnings.Add("Position comparison requires a retained portfolio snapshot from each run.");
        if (positions.Unresolved.Count > 0)
            compatibilityWarnings.Add($"{positions.Unresolved.Count} position symbol(s) could not be compared. Review the retained observations.");
        var basisIssues = StrategyRunDataBasis.Compare(baseDetail.DataBasis, targetDetail.DataBasis);
        compatibilityWarnings.AddRange(StrategyRunDataBasis.Describe(basisIssues));
        var assumptionChanges = BuildAssumptionChanges(baseDetail.ExecutionAssumptions, targetDetail.ExecutionAssumptions);
        var assumptionWarning = DescribeAssumptionDifference(
            baseDetail.ExecutionAssumptions, targetDetail.ExecutionAssumptions, assumptionChanges);
        if (assumptionWarning is not null)
            compatibilityWarnings.Add(assumptionWarning);
        if (!string.Equals(baseStrategyVersion, targetStrategyVersion, StringComparison.Ordinal))
        {
            compatibilityWarnings.Add(
                $"Strategy version comparison active ({baseStrategyVersion ?? "unknown"} vs {targetStrategyVersion ?? "unknown"}); validate parameter and source-code deltas before promotion decisions.");
        }

        return new StrategyRunDiff(
            BaseRunId: baseDetail.Summary.RunId,
            TargetRunId: targetDetail.Summary.RunId,
            BaseStrategyName: baseDetail.Summary.StrategyName,
            TargetStrategyName: targetDetail.Summary.StrategyName,
            AddedPositions: positions.Added,
            RemovedPositions: positions.Removed,
            ModifiedPositions: positions.Modified,
            ParameterChanges: parameterChanges,
            Metrics: metrics,
            CompatibilityWarnings: compatibilityWarnings,
            BaseArtifactCompleteness: baseCompleteness,
            TargetArtifactCompleteness: targetCompleteness,
            BaseMode: baseDetail.Summary.Mode,
            TargetMode: targetDetail.Summary.Mode,
            BaseEngine: baseDetail.Summary.Engine,
            TargetEngine: targetDetail.Summary.Engine,
            BaseStrategyId: baseDetail.Summary.StrategyId,
            TargetStrategyId: targetDetail.Summary.StrategyId,
            BaseStrategyVersion: baseStrategyVersion,
            TargetStrategyVersion: targetStrategyVersion,
            LineageRelation: ResolveLineageRelation(baseDetail, targetDetail),
            CompatibilityLevel: ResolveCompatibilityLevel(baseDetail, targetDetail, baseCompleteness, targetCompleteness, basisIssues, assumptionChanges))
        {
            BasisIssues = basisIssues,
            BaseStrategyArtifactId = baseDetail.StrategyArtifactId,
            TargetStrategyArtifactId = targetDetail.StrategyArtifactId,
            UnresolvedPositions = positions.Unresolved,
            AssumptionChanges = assumptionChanges
        };
    }

    /// <summary>
    /// Lists the execution-assumption settings that differ. Returns null when either run has no
    /// assumptions, because a difference can then be neither shown nor ruled out.
    /// </summary>
    internal static IReadOnlyList<ExecutionAssumptionChange>? BuildAssumptionChanges(
        StrategyRunExecutionAssumptionsDto? baseline,
        StrategyRunExecutionAssumptionsDto? target)
    {
        if (baseline is null || target is null)
            return null;

        var baseFields = DescribeAssumptions(baseline);
        var targetFields = DescribeAssumptions(target);
        var changes = new List<ExecutionAssumptionChange>();
        for (var i = 0; i < baseFields.Length; i++)
        {
            var (key, label, baseValue) = baseFields[i];
            var targetValue = targetFields[i].Value;
            if (!string.Equals(baseValue, targetValue, StringComparison.Ordinal))
                changes.Add(new ExecutionAssumptionChange(key, label, baseValue, targetValue));
        }

        return changes;
    }

    internal static string? DescribeAssumptionDifference(
        StrategyRunExecutionAssumptionsDto? baseline,
        StrategyRunExecutionAssumptionsDto? target,
        IReadOnlyList<ExecutionAssumptionChange>? changes)
    {
        if (baseline is null && target is null)
            return "Neither run recorded cost and fill assumptions; results may differ for reasons this diff cannot show.";
        if (baseline is null || target is null)
            return $"The {(baseline is null ? "base" : "target")} run has no recorded cost and fill assumptions; results may differ for reasons this diff cannot show.";
        if (changes is not { Count: > 0 })
            return null;

        var named = string.Join(", ", changes.Take(3).Select(static change =>
            $"{change.Label.ToLowerInvariant()} {change.BaseValue} → {change.TargetValue}"));
        var more = changes.Count > 3 ? $" and {changes.Count - 3} more" : string.Empty;
        return $"Runs used different cost and fill assumptions ({named}{more}); these settings may affect the result difference.";
    }

    private static (string Key, string Label, string Value)[] DescribeAssumptions(StrategyRunExecutionAssumptionsDto a)
    {
        static string Number(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);
        static string Double(double value) => value.ToString("0.############", CultureInfo.InvariantCulture);

        return
        [
            ("commissionKind", "Commission type", a.CommissionKind),
            ("commissionRate", "Commission rate", Number(a.CommissionRate)),
            ("commissionMinimum", "Commission minimum", Number(a.CommissionMinimum)),
            ("commissionMaximum", "Commission maximum", a.CommissionMaximum is { } maximum ? Number(maximum) : "Uncapped"),
            ("commissionScheduleId", "Broker fee schedule", a.CommissionScheduleId ?? "None"),
            ("commissionScheduleVersion", "Broker fee schedule version", a.CommissionScheduleVersion ?? "None"),
            ("slippageBasisPoints", "Slippage", $"{Number(a.SlippageBasisPoints)} bps"),
            ("slippageVolatilityMultiplier", "Slippage volatility multiplier",
                Number(a.SlippageVolatilityMultiplier ?? BacktestDefaults.SlippageVolatilityMultiplier)),
            ("fillTiming", "Fill timing", a.FillTiming),
            ("fillConservatism", "Limit and stop fills", a.FillConservatism),
            ("executionModel", "Fill model", a.ExecutionModel),
            ("maxParticipationRate", "Volume cap", a.MaxParticipationRate > 0 ? Number(a.MaxParticipationRate) : "None"),
            ("marketImpactCoefficient", "Market impact coefficient", Number(a.MarketImpactCoefficient)),
            ("adjustForCorporateActions", "Corporate actions", a.AdjustForCorporateActions ? "Adjusted" : "Raw prices"),
            ("delistingPolicy", "Delisting policy", a.DelistingPolicy),
            ("delistingHaircutPercent", "Delisting haircut", $"{Number(a.DelistingHaircutPercent)}%"),
            ("delistingGraceDays", "Delisting grace days", a.DelistingGraceDays.ToString(CultureInfo.InvariantCulture)),
            ("riskFreeRate", "Risk-free rate", Double(a.RiskFreeRate)),
            ("annualMarginRate", "Margin rate", Double(a.AnnualMarginRate)),
            ("annualShortRebateRate", "Short rebate rate", Double(a.AnnualShortRebateRate)),
        ];
    }

    private static decimal? SubtractNullable(decimal? target, decimal? baseline) =>
        target.HasValue && baseline.HasValue ? target.Value - baseline.Value : null;

    private static double? SubtractNullable(double? target, double? baseline) =>
        target.HasValue && baseline.HasValue ? target.Value - baseline.Value : null;

    private static IReadOnlyList<ParameterDiff> BuildParameterDiff(
        IReadOnlyDictionary<string, string> baseParams,
        IReadOnlyDictionary<string, string> targetParams)
    {
        var diffs = new List<ParameterDiff>();
        var allKeys = new HashSet<string>(baseParams.Keys.Concat(targetParams.Keys), StringComparer.Ordinal);
        foreach (var key in allKeys.Order())
        {
            baseParams.TryGetValue(key, out var baseValue);
            targetParams.TryGetValue(key, out var targetValue);
            if (!string.Equals(baseValue, targetValue, StringComparison.Ordinal))
                diffs.Add(new ParameterDiff(key, baseValue, targetValue));
        }

        return diffs;
    }

    private static StrategyRunArtifactCompleteness BuildArtifactCompleteness(StrategyRunSummary summary, StrategyRunDetail detail)
        => new(
            HasPortfolio: detail.Portfolio is not null,
            HasLedger: detail.Ledger is not null,
            HasCashFlow: detail.Execution?.FillCount > 0 || detail.Summary.FillCount > 0,
            HasFills: detail.Execution?.FillCount > 0 || detail.Summary.FillCount > 0,
            HasAuditTrail: !string.IsNullOrWhiteSpace(summary.AuditReference));

    private static IReadOnlyList<string> BuildDiffWarnings(
        StrategyRunDetail baseRun,
        StrategyRunDetail targetRun,
        StrategyRunArtifactCompleteness baseCompleteness,
        StrategyRunArtifactCompleteness targetCompleteness)
    {
        var warnings = new List<string>();
        if (baseRun.Summary.Engine != targetRun.Summary.Engine)
        {
            warnings.Add(
                $"Comparing different engines ({baseRun.Summary.Engine} vs {targetRun.Summary.Engine}); metric deltas may include model-driven variance.");
        }

        if (!baseCompleteness.HasFills || !targetCompleteness.HasFills)
            warnings.Add("Fill-level evidence is incomplete for at least one run.");

        if (!baseCompleteness.HasLedger || !targetCompleteness.HasLedger)
            warnings.Add("Ledger evidence is incomplete for at least one run.");

        if (baseRun.Summary.Mode == StrategyRunMode.Backtest && targetRun.Summary.Mode == StrategyRunMode.Backtest)
        {
            warnings.AddRange(StrategyRunContractCompatibility.DescribeSourceMixDifferences(
                [baseRun.ReplayProvenance?.SourceMixHash, targetRun.ReplayProvenance?.SourceMixHash]));
            warnings.AddRange(StrategyRunContractCompatibility.DescribeSecurityInputDifferences(
                [baseRun.ReplayProvenance?.SecurityInputsHash, targetRun.ReplayProvenance?.SecurityInputsHash]));
        }

        return warnings;
    }

    private static string? ResolveStrategyVersion(IReadOnlyDictionary<string, string> parameters)
    {
        foreach (var key in new[]
        {
            "strategyVersion",
            "strategy.version",
            "documentVersion",
            "designVersion",
            "version",
            "commit",
            "commitSha"
        })
        {
            if (parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }

    private static string ResolveLineageRelation(StrategyRunDetail baseRun, StrategyRunDetail targetRun)
    {
        if (string.Equals(targetRun.Summary.ParentRunId, baseRun.Summary.RunId, StringComparison.Ordinal))
            return "DirectChild";

        if (string.Equals(baseRun.Summary.ParentRunId, targetRun.Summary.RunId, StringComparison.Ordinal))
            return "DirectParent";

        if (string.Equals(baseRun.Summary.StrategyId, targetRun.Summary.StrategyId, StringComparison.Ordinal))
            return "SameStrategy";

        return "Unrelated";
    }

    internal static string ResolveCompatibilityLevel(
        StrategyRunDetail baseRun,
        StrategyRunDetail targetRun,
        StrategyRunArtifactCompleteness baseCompleteness,
        StrategyRunArtifactCompleteness targetCompleteness,
        IReadOnlyList<StrategyRunBasisIssue> basisIssues,
        IReadOnlyList<ExecutionAssumptionChange>? assumptionChanges)
    {
        if (!string.Equals(baseRun.Summary.StrategyId, targetRun.Summary.StrategyId, StringComparison.Ordinal))
            return StrategyRunCompatibilityLevels.CrossStrategy;

        if (baseRun.Summary.Engine != targetRun.Summary.Engine)
            return StrategyRunCompatibilityLevels.CrossEngine;

        // Each pair is both runs' value for something that moves the result. The warnings name them.
        (string? Left, string? Right)[] inputs =
        [
            (baseRun.Portfolio?.LedgerCurrency?.Trim(), targetRun.Portfolio?.LedgerCurrency?.Trim()),
            (baseRun.ReplayProvenance?.SourceMixHash, targetRun.ReplayProvenance?.SourceMixHash),
            (baseRun.ReplayProvenance?.SecurityInputsHash, targetRun.ReplayProvenance?.SecurityInputsHash)
        ];
        if (basisIssues.Any(static issue => issue.Established) || assumptionChanges is { Count: > 0 } ||
            inputs.Any(static pair => !string.IsNullOrEmpty(pair.Left) && !string.IsNullOrEmpty(pair.Right) &&
                !string.Equals(pair.Left, pair.Right, StringComparison.OrdinalIgnoreCase)))
        {
            return StrategyRunCompatibilityLevels.DifferentBasis;
        }

        if (baseRun.HasSummaryOnlyResult || targetRun.HasSummaryOnlyResult ||
            !baseCompleteness.HasPortfolio || !targetCompleteness.HasPortfolio ||
            !baseCompleteness.HasFills || !targetCompleteness.HasFills ||
            !baseCompleteness.HasLedger || !targetCompleteness.HasLedger)
        {
            return StrategyRunCompatibilityLevels.EvidenceLimited;
        }

        // Something not recorded is unknown, not the same.
        return basisIssues.Count > 0 || assumptionChanges is null ||
            inputs[..2].Any(static pair => string.IsNullOrEmpty(pair.Left) || string.IsNullOrEmpty(pair.Right)) ||
            // Security evidence kept by neither run is ordinary; kept by only one, it cannot be compared.
            string.IsNullOrEmpty(inputs[2].Left) != string.IsNullOrEmpty(inputs[2].Right)
            ? StrategyRunCompatibilityLevels.NotEstablished : StrategyRunCompatibilityLevels.Compatible;
    }
}
