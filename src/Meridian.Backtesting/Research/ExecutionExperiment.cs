using System.Diagnostics;
using Meridian.Backtesting.Sdk.Strategies.AdvancedCarry;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Services;

namespace Meridian.Backtesting.Research;

/// <summary>Offline paired depth replay. Each arm starts with fresh cash, inventory and book capacity.</summary>
public static class ExecutionExperiment
{
    public static ExecutionExperimentResult Run(IReadOnlyList<ExecutionSession> sessions, ExecutionDesign design,
        ConformalCalibration calibration, ExecutionAssumptions assumptions, CancellationToken ct = default)
    {
        var start = Stopwatch.GetTimestamp();
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(design);
        ArgumentNullException.ThrowIfNull(calibration);
        ArgumentNullException.ThrowIfNull(assumptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(design.DatasetVersion);
        if (design.PlaceboLag < 1 || design.PlaceboLag >= sessions.Count || design.MpcImpactPerShare < 0
            || design.ReferenceTilt < 0 || design.ReferenceTilt >= design.AdaptiveTilt || design.AdaptiveTilt >= 0.5m
            || design.Inference is not { BlockLength: >= 1, Replications: >= 2 and <= 1_000_000, Confidence: > 0 and < 1 })
            throw new ArgumentOutOfRangeException(nameof(design));

        var random = new Random(design.ControlSeed);
        var rows = new List<ExecutionSessionResult>();
        var signals = new decimal?[sessions.Count];
        for (var i = 0; i < sessions.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var session = sessions[i];
            if (session?.Scenario is not { } scenario || session.Frames is null || session.Reference <= 0
                || session.Shares is 0 or long.MinValue || session.Shares % 2 != 0
                || session.FirstVolumeWeight is <= 0 or >= 1 || session.Start >= session.Second
                || session.Second >= scenario.Horizon || (i > 0 && (session.Start <= sessions[i - 1].Scenario.Horizon
                    || !string.Equals(scenario.Symbol, sessions[0].Scenario.Symbol, StringComparison.OrdinalIgnoreCase))))
                throw new ArgumentException("Expected ordered, non-overlapping sessions for one symbol and even parents.",
                    nameof(sessions));
            var gate = calibration.Evaluate(session.Forecast, session.Start, design.MaximumForecastAge,
                design.MaximumHalfWidthBps);
            signals[i] = gate.HasUsablePoint ? session.Forecast!.Point : null;
            // Exclude a fixed warm-up from every arm. Never wrap a future signal to the first session.
            if (i < design.PlaceboLag)
                continue;
            var source = i - design.PlaceboLag;
            var control = random.Next(2) == 0 ? -1 : 1;
            var schedule = Schedule(session, design, signals[i] ?? 0, signals[source] ?? 0, control, gate.Accepted);
            var frames = session.Frames.ToArray();
            var trials = new Dictionary<ExecutionArm, ExecutionTrial>();
            foreach (var (arm, first) in schedule)
            {
                ct.ThrowIfCancellationRequested();
                trials.Add(arm, Replay(session, frames, assumptions, first));
            }

            var actual = (scenario.Mark - session.Reference) * 10_000m / session.Reference;
            rows.Add(new(session.Start, session.Shares, sessions[source].Start, signals[source], signals[i], gate,
                actual, trials.AsReadOnly()));
        }

        var report = ExecutionExperimentStatistics.Summarize(rows.AsReadOnly(), design, calibration, assumptions, ct);
        return report with { Runtime = Stopwatch.GetElapsedTime(start) };
    }

    private static Dictionary<ExecutionArm, long> Schedule(ExecutionSession session, ExecutionDesign design,
        decimal point, decimal lagged, int control, bool accepted)
    {
        var size = Math.Abs(session.Shares);
        var half = size / 2;
        var side = Math.Sign(session.Shares);
        var tilt = (long)decimal.Floor(size * design.AdaptiveTilt);
        if (tilt < 1 || tilt >= half)
            throw new ArgumentException("Adaptive tilt must move at least one share and leave both slices positive.");
        var direction = side * Math.Sign(point);
        var adaptive = half + direction * tilt;
        // Match the two requested child sizes (including a flat signal), randomizing only their order.
        // Never match, select or discard sessions on realized fills.
        return new()
        {
            [ExecutionArm.Twap] = half,
            [ExecutionArm.ReferenceWithSignal] = half + direction * (long)decimal.Floor(size * design.ReferenceTilt),
            [ExecutionArm.MatchedControl] = half + control * Math.Abs(adaptive - half),
            [ExecutionArm.Adaptive] = adaptive,
            [ExecutionArm.ShiftedPlacebo] = half + side * Math.Sign(lagged) * tilt,
            [ExecutionArm.Vwap] = Math.Clamp((long)decimal.Round(size * session.FirstVolumeWeight), 1, size - 1),
            [ExecutionArm.Conformal] = accepted ? adaptive : half,
            [ExecutionArm.Mpc] = MpcFirst(session, side * point, half, half + tilt, design.MpcImpactPerShare)
        };
    }

    // Two-step horizon with no resubmission of missed IOC shares. Once the first size is chosen,
    // conservation fixes the second. Available depth is only observed in replay.
    private static long MpcFirst(ExecutionSession session, decimal adverseBps, long half, long cap, decimal impact)
    {
        var signedHalf = session.Shares / 2;
        var reference = new ExecutionPlan(session.Scenario.Symbol, CarryExecutionAlgorithm.Twap, session.Shares,
            [new(session.Start, signedHalf, null, half), new(session.Second, signedHalf, null, half)], "offline TWAP");
        // Avoid overflow in the intermediate product without rounding small prices to zero.
        var change = session.Reference >= 1m
            ? session.Reference / 10_000m * adverseBps
            : session.Reference * adverseBps / 10_000m;
        ExecutionForecast Forecast(DateTimeOffset at, decimal cost) =>
            new(at, cap, cap, session.Reference, cost, impact);
        var proposal = ExecutionOptimizer.Replan(reference,
            new(session.Start, session.Start, session.Scenario.Horizon, 0, 0,
                [Forecast(session.Start, Math.Max(-change, 0m)), Forecast(session.Second, Math.Max(change, 0m))]),
            new(1, cap, 1m, TimeSpan.Zero));
        if (proposal.Status != ExecutionOptimizationStatus.Optimized || proposal.Next is null)
            throw new InvalidOperationException($"Two-slice planning failed: {proposal.Status}.");
        return Math.Abs(proposal.Next.Quantity);
    }

    private static ExecutionTrial Replay(ExecutionSession session, ExecutionFrame[] frames,
        ExecutionAssumptions assumptions, long first)
    {
        var signed = Math.Sign(session.Shares) * first;
        var replay = ExecutionComparison.Run(session.Scenario, assumptions,
            [new(session.Start, signed, session.Reference), new(session.Second, session.Shares - signed, session.Reference)],
            frames);
        var evidence = replay.Study(new(session.Scenario.Horizon, assumptions.MaximumAge, []), []);
        var cost = evidence.TotalShortfall ?? throw new InvalidOperationException("Incomplete replay cost evidence.");
        var filled = replay.Decisions.Sum(d => Math.Abs(d.SignedFill));
        var turnover = evidence.Orders.Sum(o => o.Fills.Sum(f => f.Notional));
        return new(first, filled, turnover, cost * 10_000m / (Math.Abs(session.Shares) * session.Reference), evidence);
    }
}
