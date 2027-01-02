using Meridian.Backtesting.StrategyBuilder;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Services;

namespace Meridian.Backtesting.Research;

/// <summary>
/// Two scheduled opportunities for one signed whole-share parent. The forecast targets the
/// price return before adjusting for trade side (mark / reference - 1) in bps. Volume weights must be known at Start.
/// </summary>
public sealed record ExecutionSession(ExecutionScenario Scenario, DateTimeOffset Start, DateTimeOffset Second,
    decimal Reference, long Shares, decimal FirstVolumeWeight, ScaledForecast? Forecast,
    IReadOnlyList<ExecutionFrame> Frames);

/// <summary>Choose before replay. Both tilts are fractions of the parent moved between the two slices.</summary>
public sealed record ExecutionDesign(string DatasetVersion, TimeSpan MaximumForecastAge, decimal MaximumHalfWidthBps,
    StrategyComparisonSettings Inference, int PlaceboLag = 1, int ControlSeed = 1701,
    decimal AdaptiveTilt = 0.25m, decimal ReferenceTilt = 0m, decimal MpcImpactPerShare = 0m);

public enum ExecutionArm
{
    Twap, ReferenceWithSignal, MatchedControl, Adaptive, ShiftedPlacebo, Vwap, Conformal, Mpc
}

/// <summary>Costs include fees and opportunity cost on every unfilled unit.</summary>
public sealed record ExecutionTrial(long FirstRequested, long Filled, decimal Turnover, decimal ShortfallBps,
    ExecutionStudy Evidence);

public sealed record ExecutionSessionResult(DateTimeOffset Start, long Shares, DateTimeOffset PlaceboSource,
    decimal? PlaceboPointBps, decimal? PointBps, ForecastGate Gate, decimal ActualBps, IReadOnlyDictionary<ExecutionArm, ExecutionTrial> Trials);

public sealed record ExecutionArmSummary(decimal MeanShortfallBps, decimal? SampleVarianceBpsSquared,
    decimal P95ShortfallBps, decimal Turnover, decimal CompletionRate, decimal FilledFraction);

/// <summary>Positive differences mean savings. Bounds are pointwise session-block percentile estimates.</summary>
public sealed record SessionEstimate(decimal Mean, StrategyInferenceStatus Status, double? Lower, double? Upper);

public sealed record ExecutionAttribution(SessionEstimate Activity, SessionEstimate Signal, SessionEstimate Interaction,
    SessionEstimate Total, SessionEstimate AgainstMatched, SessionEstimate AgainstPlacebo, SessionEstimate GateSavings)
{
    public decimal ActivityShare => Activity.Mean + Interaction.Mean / 2m;
    public decimal SignalShare => Total.Mean - ActivityShare;
}

public sealed record IntervalDiagnostics(int Eligible, int Covered, int Accepted, decimal? MeanWidthBps,
    SessionEstimate? Coverage);

/// <summary>All sessions stay in the panel, including failed controls and incomplete orders.</summary>
public sealed record ExecutionBalance(int MissingPoints, int MissingPlaceboPoints, int PlaceboSizeDiscrepancies,
    int PlaceboFillDiscrepancies, int MatchedFillDiscrepancies);

public sealed record ExecutionExperimentResult(ExecutionDesign Design, ConformalCalibration Calibration,
    ExecutionAssumptions Assumptions, IReadOnlyList<ExecutionSessionResult> Sessions,
    IReadOnlyDictionary<ExecutionArm, ExecutionArmSummary> Summary, ExecutionAttribution Attribution,
    IntervalDiagnostics Intervals, ExecutionBalance Balance, TimeSpan Runtime);
