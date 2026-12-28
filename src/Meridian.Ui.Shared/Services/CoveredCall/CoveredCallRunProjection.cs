using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.OptionsOverwrite;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Ui.Shared.Contracts;

namespace Meridian.Ui.Shared.Services.CoveredCall;

/// <summary>
/// Pure mapping between covered-call DTOs and strategy types. No DI, no side effects.
/// </summary>
internal static class CoveredCallRunProjection
{
    /// <summary>
    /// Creates the canonical started run for the real engine-backed Covered Call workstation path.
    /// The bounded W6 evidence loop is validated before the request enters the run queue and is
    /// copied onto the immutable strategy-run lineage before engine execution.
    /// </summary>
    public static StrategyRunEntry CreateEvidenceBackedRunEntry(
        CoveredCallBacktestRequest request,
        CoveredCallRunScope scope,
        string runId,
        IReadOnlyDictionary<string, string> parameterSet)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(parameterSet);

        var evidenceLoop = RequireEvidenceLoop(request);
        return StrategyRunEntry.StartWithEvidence(
            strategyId: CoveredCallBacktestService.GetScopedStrategyId(scope),
            strategyName: $"CoveredCallOverwrite({request.UnderlyingSymbol.Trim().ToUpperInvariant()})",
            runType: RunType.Backtest,
            runId: runId,
            engine: "MeridianNative",
            parameterSet: parameterSet,
            operatorAcceptanceCriteria: evidenceLoop.OperatorAcceptanceCriteria,
            retainedEvidenceReferences: evidenceLoop.RetainedEvidenceReferences,
            accountingRecordReferences: evidenceLoop.AccountingRecordReferences,
            approvalReferences: evidenceLoop.ApprovalReferences,
            paperValidationReferences: evidenceLoop.PaperValidationReferences,
            governedReportReferences: evidenceLoop.GovernedReportReferences) with
        {
            ActorId = scope.Actor.Trim()
        };
    }

    /// <summary>Validates the W6 evidence loop shared by the browser request and persisted run.</summary>
    public static StrategyRunEvidenceLoop RequireEvidenceLoop(CoveredCallBacktestRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!StrategyRunEvidenceLoop.TryCreateRequired(
                CoveredCallBacktestService.StrategyId,
                request.OperatorAcceptanceCriteria,
                request.RetainedEvidenceReferences,
                request.AccountingRecordReferences,
                request.ApprovalReferences,
                request.PaperValidationReferences,
                request.GovernedReportReferences,
                out var evidenceLoop,
                out var validationError))
        {
            throw new ArgumentException(validationError, nameof(request));
        }

        return evidenceLoop;
    }

    /// <summary>Maps an operator request to strategy <see cref="OptionsOverwriteParams"/>.</summary>
    public static OptionsOverwriteParams ToParams(CoveredCallBacktestRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.MinStrike <= 0m)
            throw new ArgumentException("MinStrike must be greater than zero.", nameof(request));
        if (request.OverwriteRatio is <= 0 or > 1.0)
            throw new ArgumentException("OverwriteRatio must be in (0, 1].", nameof(request));
        if (request.MaxDelta is < 0 or > 1.0)
            throw new ArgumentException("MaxDelta must be in [0, 1].", nameof(request));
        if (request.MinDte < 0)
            throw new ArgumentException("MinDte must be non-negative.", nameof(request));
        if (request.MaxDte is < 0)
            throw new ArgumentException("MaxDte must be non-negative when supplied.", nameof(request));
        if (request.MinIvPercentile is < 0 or > 100)
            throw new ArgumentException("MinIvPercentile must be in [0, 100].", nameof(request));
        if (request.MaxSpreadPct < 0)
            throw new ArgumentException("MaxSpreadPct must be non-negative.", nameof(request));
        if (request.TakeProfitCapture is <= 0 or > 1.0)
            throw new ArgumentException("TakeProfitCapture must be in (0, 1].", nameof(request));
        if (request.RollDelta is <= 0 or > 1.0)
            throw new ArgumentException("RollDelta must be in (0, 1].", nameof(request));
        if (request.ExDivWindowDays < 0)
            throw new ArgumentException("ExDivWindowDays must be non-negative.", nameof(request));

        var parameters = new OptionsOverwriteParams
        {
            MinStrike = request.MinStrike,
            OverwriteRatio = request.OverwriteRatio,
            MaxDelta = request.MaxDelta,
            MinDte = request.MinDte,
            MaxDte = request.MaxDte,
            MinIvPercentile = request.MinIvPercentile,
            MinOpenInterest = request.MinOpenInterest,
            MinVolume = request.MinVolume,
            MaxSpreadPct = request.MaxSpreadPct,
            TakeProfitCapture = request.TakeProfitCapture,
            RollDelta = request.RollDelta,
            ExDivWindowDays = request.ExDivWindowDays,
            ScoringMode = request.ScoringMode == OverwriteScoringModeDto.Basic
                ? OverwriteScoringMode.Basic
                : OverwriteScoringMode.Relative,
            DepthBonusWeight = request.DepthBonusWeight,
            RiskFreeRate = request.RiskFreeRate,
            DividendYield = request.DividendYield,
            AmericanExerciseSteps = request.AmericanExerciseSteps
        };
        parameters.ValidatePricing();
        return parameters;
    }

    /// <summary>Maps the strategy's metrics record to its DTO mirror.</summary>
    public static CoveredCallMetricsDto ToMetrics(OptionsOverwriteMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        return new CoveredCallMetricsDto(
            Cagr: metrics.Cagr,
            AnnualizedVolatility: metrics.AnnualizedVolatility,
            SharpeRatio: metrics.SharpeRatio,
            SortinoRatio: metrics.SortinoRatio,
            CalmarRatio: metrics.CalmarRatio,
            MaxDrawdownPct: metrics.MaxDrawdownPct,
            WinRate: metrics.WinRate,
            AssignmentRate: metrics.AssignmentRate,
            AverageHoldingDays: metrics.AverageHoldingDays,
            TotalOptionTrades: metrics.TotalOptionTrades,
            AssignedTrades: metrics.AssignedTrades,
            TotalPremiumCollected: metrics.TotalPremiumCollected,
            TotalOptionPnl: metrics.TotalOptionPnl,
            UpCapture: metrics.UpCapture,
            DownCapture: metrics.DownCapture,
            MonthlyVar1Pct: metrics.MonthlyVar1Pct,
            MonthlyVar5Pct: metrics.MonthlyVar5Pct,
            MonthlyCVar5Pct: metrics.MonthlyCVar5Pct,
            ReturnSkewness: metrics.ReturnSkewness,
            ReturnKurtosis: metrics.ReturnKurtosis,
            AnnualizedTurnover: metrics.AnnualizedTurnover)
        {
            AnnualizedRiskAvailable = metrics.HasAnnualizedRisk
        };
    }

    /// <summary>Maps an equity curve tuple to its DTO mirror.</summary>
    public static IReadOnlyList<CoveredCallEquityPoint> ToEquityCurve(
        IReadOnlyList<(DateOnly Date, decimal StrategyEquity, decimal UnderlyingEquity)> curve)
    {
        ArgumentNullException.ThrowIfNull(curve);
        var result = new CoveredCallEquityPoint[curve.Count];
        for (var i = 0; i < curve.Count; i++)
        {
            var (date, strat, under) = curve[i];
            result[i] = new CoveredCallEquityPoint(date, strat, under);
        }
        return result;
    }

    /// <summary>Maps a completed trade record to its DTO.</summary>
    public static CoveredCallTradeDto ToTrade(OptionsOverwriteTradeRecord trade)
    {
        ArgumentNullException.ThrowIfNull(trade);
        return new CoveredCallTradeDto(
            Strike: trade.Strike,
            Expiration: trade.Expiration,
            Contracts: trade.Contracts,
            Multiplier: trade.Multiplier,
            EntryDate: trade.EntryDate,
            EntryCredit: trade.EntryCredit,
            ExitDate: trade.ExitDate,
            ExitDebit: trade.ExitDebit,
            ExitReason: trade.ExitReason.ToString(),
            EntryImpliedVolatility: trade.EntryImpliedVolatility,
            NetPnlPerContract: trade.NetPnlPerContract,
            TotalNetPnl: trade.TotalNetPnl,
            HoldingDays: trade.HoldingDays,
            IsWin: trade.IsWin,
            WasAssigned: trade.WasAssigned);
    }

    /// <summary>Maps an open position to its DTO.</summary>
    public static CoveredCallOpenPositionDto ToOpenPosition(ShortCallPosition pos)
    {
        ArgumentNullException.ThrowIfNull(pos);
        return new CoveredCallOpenPositionDto(
            PositionId: pos.PositionId,
            Strike: pos.Strike,
            Expiration: pos.Expiration,
            Contracts: pos.Contracts,
            Multiplier: pos.Multiplier,
            EntryDate: pos.EntryDate,
            EntryCredit: pos.EntryCredit,
            MarkToClose: pos.MarkToClose,
            CurrentDelta: pos.CurrentDelta,
            CurrentDte: pos.CurrentDte,
            UnrealisedPnl: pos.UnrealisedPnl,
            PremiumCaptured: pos.PremiumCaptured);
    }

    /// <summary>Assembles the public-facing result for a completed run.</summary>
    public static CoveredCallRunResult ToResult(
        string runId,
        CoveredCallBacktestRequest request,
        CoveredCallOverwriteStrategy strategy,
        OptionsOverwriteMetrics metrics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(strategy);

        ArgumentNullException.ThrowIfNull(metrics);

        var trades = strategy.CompletedTrades.Select(ToTrade).ToArray();
        var openPositions = strategy.OpenPositions.Select(ToOpenPosition).ToArray();

        return new CoveredCallRunResult(
            RunId: runId,
            UnderlyingSymbol: request.UnderlyingSymbol,
            From: request.From,
            To: request.To,
            Label: request.Label,
            Metrics: ToMetrics(metrics),
            EquityCurve: ToEquityCurve(metrics.EquityCurve),
            Trades: trades,
            OpenPositionsAtEnd: openPositions);
    }

    /// <summary>Projects the same option-inclusive equity and risk metrics used by the Covered Call review.</summary>
    public static BacktestResult ToCanonicalResult(BacktestResult native, OptionsOverwriteMetrics overlay)
    {
        var equityCurve = overlay.EquityCurve.Select(static point =>
            new CoveredCallEquityObservation(point.Date, point.StrategyEquity)).ToArray();
        var nativeMetrics = native.Metrics;
        var initial = nativeMetrics.InitialCapital;
        var final = equityCurve.Length == 0 ? initial : equityCurve[^1].Equity;
        var netPnl = final - initial;
        var coverage = new List<string>(native.EngineMetadata?.CoverageWarnings ?? [])
        {
            "Covered Call return and risk use the modeled short-call overlay. Cash, positions, fills, TCA and ledger entries cover the underlying account only.",
            "Combined closed-trade, attribution and money-weighted return metrics are unavailable. Covered Call research retains separate modeled option trades.",
            "Option inputs can include current snapshots applied to historical dates. Consult the retained provider provenance for input limitations."
        };
        if (equityCurve.Length < 2 || overlay.TotalOptionTrades == 0)
        {
            coverage.Add("Insufficient option trades or equity observations for promotion evaluation.");
        }
        if (!overlay.HasAnnualizedRisk)
        {
            coverage.Add("Annualized return, Sharpe and Calmar are unavailable for this equity series.");
        }

        return native with
        {
            Metrics = nativeMetrics with
            {
                FinalEquity = final,
                GrossPnl = netPnl + nativeMetrics.TotalCommissions + nativeMetrics.TotalMarginInterest - nativeMetrics.TotalShortRebates,
                NetPnl = netPnl,
                TotalReturn = initial > 0m ? netPnl / initial : 0m,
                AnnualizedReturn = (decimal)overlay.Cagr,
                SharpeRatio = overlay.SharpeRatio,
                SortinoRatio = overlay.SortinoRatio,
                CalmarRatio = overlay.CalmarRatio,
                MaxDrawdown = overlay.MaxDrawdown,
                MaxDrawdownPercent = (decimal)overlay.MaxDrawdownPct,
                MaxDrawdownRecoveryDays = overlay.MaxDrawdownRecoveryDays,
                ProfitFactor = double.NaN,
                WinRate = double.NaN,
                TotalTrades = 0,
                WinningTrades = 0,
                LosingTrades = 0,
                Xirr = double.NaN,
                SymbolAttribution = new Dictionary<string, SymbolAttribution>()
            },
            EngineMetadata = (native.EngineMetadata ?? new BacktestEngineMetadata("MeridianNative")) with
            {
                ResultKind = BacktestResultKinds.SummaryOnly,
                CoverageWarnings = coverage
            },
            CoveredCallPerformance = new CoveredCallPerformance(equityCurve, overlay.TotalOptionTrades, overlay.HasAnnualizedRisk)
        };
    }

    /// <summary>Maps an <see cref="OptionCandidateInfo"/> + filter outcome into a UI row.</summary>
    public static CoveredCallChainRow ToChainRow(OptionCandidateInfo candidate, bool meetsAllFilters, string? rejectReason) =>
        new(
            Strike: candidate.Strike,
            Expiration: candidate.Expiration,
            DaysToExpiration: candidate.DaysToExpiration,
            Bid: candidate.Bid,
            Ask: candidate.Ask,
            Delta: candidate.Delta,
            ImpliedVolatility: candidate.ImpliedVolatility,
            OpenInterest: candidate.OpenInterest,
            Volume: candidate.Volume,
            MeetsAllFilters: meetsAllFilters,
            RejectReason: rejectReason)
        {
            DeltaAvailable = candidate.DeltaAvailable,
            OpenInterestAvailable = candidate.OpenInterestAvailable,
            VolumeAvailable = candidate.VolumeAvailable,
            Multiplier = candidate.Multiplier,
            SpreadFraction = double.IsFinite(candidate.SpreadPct) ? candidate.SpreadPct : null
        };
}
