using Meridian.Backtesting.Research;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Enums;
using Meridian.Execution.PaperMatching;
using static Meridian.Backtesting.Research.ExecutionArm;

namespace Meridian.Backtesting.Tests;

public sealed class ExecutionExperimentTests
{
    private static readonly DateTimeOffset Test = DateTimeOffset.UnixEpoch.AddDays(50);
    private static readonly ExecutionAssumptions Costs = new(TimeSpan.Zero, TimeSpan.Zero, 0m, 1m, 1, 0.01m);
    private static readonly ExecutionDesign Design = new("synthetic/1", TimeSpan.FromMinutes(1), 5,
        new(BlockLength: 3, Replications: 999, Seed: 45));
    private static readonly ConformalSplit Split = new("signal/1", DateTimeOffset.UnixEpoch, Test);

    private static ConformalCalibration Fit(int count = 40) => ConformalCalibration.Fit(Split,
        Enumerable.Range(1, count).Select(i => new CalibrationObservation(
            new(Split.ModelVersion, Test.AddDays(-i), 0, 1), Test.AddDays(-i).AddMinutes(10), 1)).Reverse().ToArray());

    private static ExecutionSession Session(int day, decimal move, decimal prediction, decimal scale = 1,
        long shares = 100, int depth = 200)
    {
        var start = Test.AddDays(day);
        var mark = 100m + move / 100m;
        ExecutionFrame Frame(DateTimeOffset at, decimal mid) => new(new LOBSnapshot(at, "XYZ",
            [new(OrderBookSide.Bid, 0, mid - 0.01m, depth)], [new(OrderBookSide.Ask, 0, mid + 0.01m, depth)]),
            at, null);
        return new(new("XYZ", 100_000, 0, 100, start.AddMinutes(10), mark, 0.01m, 500),
            start, start.AddMinutes(5), 100, shares, 0.60m, new(Split.ModelVersion, start, prediction, scale),
            [Frame(start.AddSeconds(1), 100), Frame(start.AddMinutes(5).AddSeconds(1), mark)]);
    }

    [Fact]
    public void FlatPathChargesSpreadAndFeesOnceAndReportsNoIncrementalValue()
    {
        var tape = Enumerable.Range(0, 41).Select(i => Session(i, 0, i % 2 == 0 ? 50 : -50)).ToArray();
        var result = ExecutionExperiment.Run(tape, Design, Fit(), Costs);
        Assert.Equal(40, result.Sessions.Count);
        Assert.Equal(8, result.Summary.Count);
        Assert.All(result.Summary.Values, s =>
        {
            Assert.Equal(2m, s.MeanShortfallBps);
            Assert.Equal(0m, s.SampleVarianceBpsSquared);
            Assert.Equal(1m, s.CompletionRate);
            Assert.Equal(1m, s.FilledFraction);
            Assert.Equal(400_040m, s.Turnover);
        });
        Assert.Equal(0, result.Balance.MatchedFillDiscrepancies);
        var effects = result.Attribution;
        Assert.Equal(0, effects.Total.Mean);
        Assert.Equal(0, effects.SignalShare);
        Assert.Equal(0, effects.AgainstPlacebo.Mean);
        Assert.Equal(0, effects.AgainstMatched.Mean);
        Assert.Equal(StrategyInferenceStatus.ConstantDifferences, effects.AgainstMatched.Status);
        Assert.Null(effects.AgainstMatched.Lower);
        Assert.True(result.Runtime > TimeSpan.Zero);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(-100)]
    public void DetectsInjectedSignalAgainstMatchedAndLaggedSchedulesAndReconcilesExactly(int shares)
    {
        var tape = Enumerable.Range(0, 101).Select(i =>
        {
            var bps = (i % 2 == 0 ? 1 : -1) * (20 + i % 7);
            return Session(i, bps, bps, shares: shares);
        }).ToArray();
        var design = Design with { ReferenceTilt = 0.10m };
        var result = ExecutionExperiment.Run(tape, design, Fit(), Costs);
        var effects = result.Attribution;
        Assert.Equal(effects, ExecutionExperiment.Run(tape, design, Fit(), Costs).Attribution);
        Assert.Equal(effects.Total.Mean, effects.Activity.Mean + effects.Signal.Mean + effects.Interaction.Mean);
        Assert.Equal(effects.Total.Mean, effects.ActivityShare + effects.SignalShare);
        Assert.Equal(result.Summary[Twap].MeanShortfallBps - result.Summary[Adaptive].MeanShortfallBps,
            effects.Total.Mean);
        Assert.True(effects.Signal.Mean > 0);
        Assert.True(effects.Interaction.Mean > 0);
        Assert.Equal(StrategyInferenceStatus.Measured, effects.AgainstMatched.Status);
        Assert.True(effects.AgainstMatched.Lower > 0);
        Assert.True(effects.AgainstPlacebo.Lower > 0);
        Assert.True(effects.AgainstPlacebo.Upper > effects.AgainstPlacebo.Lower);
        Assert.All(result.Sessions, row =>
        {
            var arms = row.Trials;
            Assert.Equal(row.Start.AddDays(-1), row.PlaceboSource);
            Assert.Equal(100, arms[Adaptive].FirstRequested + arms[ShiftedPlacebo].FirstRequested);
            Assert.Equal(Math.Abs(arms[Adaptive].FirstRequested - 50), Math.Abs(arms[MatchedControl].FirstRequested - 50));
            Assert.Equal(60, arms[Vwap].FirstRequested);
            Assert.Equal(arms[Adaptive].FirstRequested, arms[Mpc].FirstRequested);
            Assert.Equal(arms[Adaptive].FirstRequested, arms[Conformal].FirstRequested);
            Assert.All(arms.Values, trial => Assert.Equal(100m, trial.Evidence.Orders.Sum(o => o.Requested)));
        });
    }

    [Fact]
    public void VolatilityBreakIsIncludedInCoverageAndGateReducesTailWithoutLosingCompletion()
    {
        var tape = Enumerable.Range(0, 101).Select(i =>
            i <= 90 ? Session(i, 20, 20) : Session(i, 200, -20, 100)).ToArray();
        var result = ExecutionExperiment.Run(tape, Design, Fit(), Costs);
        var intervals = result.Intervals;
        Assert.Equal(100, intervals.Eligible);
        Assert.Equal(90, intervals.Accepted);
        Assert.Equal(90, intervals.Covered);
        Assert.Equal(21.8m, intervals.MeanWidthBps);
        Assert.Equal(0.9m, intervals.Coverage!.Mean);
        Assert.True(intervals.Coverage.Lower < 0.90 && intervals.Coverage.Upper > 0.90);
        var gated = result.Summary[Conformal];
        var raw = result.Summary[Adaptive];
        Assert.Equal(102m, gated.P95ShortfallBps);
        Assert.Equal(152m, raw.P95ShortfallBps);
        Assert.True(gated.SampleVarianceBpsSquared < raw.SampleVarianceBpsSquared);
        Assert.True(result.Attribution.GateSavings.Lower > 0);
        Assert.Equal(1m, gated.CompletionRate);
        Assert.Equal(raw.CompletionRate, gated.CompletionRate);
    }

    [Fact]
    public void MissingStaleAndUnavailableEvidenceRetainsTwapWithoutDroppingSessions()
    {
        var tape = Enumerable.Range(0, 6).Select(i => Session(i, 10, 10)).ToArray();
        tape[1] = tape[1] with { Forecast = null };
        tape[2] = tape[2] with { Forecast = tape[2].Forecast! with { AvailableAt = tape[2].Start.AddHours(-1) } };
        tape[3] = tape[3] with { Forecast = tape[3].Forecast! with { AvailableAt = tape[3].Start.AddSeconds(1) } };
        tape[4] = tape[4] with { Forecast = tape[4].Forecast! with { Scale = 0 } };
        var result = ExecutionExperiment.Run(tape, Design, Fit(), Costs);
        Assert.Equal(5, result.Sessions.Count);
        Assert.Equal(1, result.Intervals.Eligible);
        Assert.Equal(StrategyInferenceStatus.EvidenceWarning, result.Intervals.Coverage!.Status);
        Assert.All(result.Sessions.Take(4), r => Assert.Equal(50, r.Trials[Conformal].FirstRequested));
        Assert.Equal(75, result.Sessions.Last().Trials[Conformal].FirstRequested);
        var insufficient = ExecutionExperiment.Run(tape, Design, Fit(4), Costs);
        Assert.Null(insufficient.Intervals.Coverage);
        Assert.All(insufficient.Sessions, r => Assert.Equal(50, r.Trials[Conformal].FirstRequested));
        Assert.Equal(ForecastGateReason.InsufficientCalibration, insufficient.Sessions.Last().Gate.Reason);
        Assert.Equal(StrategyInferenceStatus.InsufficientObservations, result.Attribution.Total.Status);
    }

    [Fact]
    public void ThinDepthAndMissingFramesKeepOpportunityCostAndDoNotChangeControlSelection()
    {
        var tape = Enumerable.Range(0, 41).Select(i => Session(i, 100, 100, depth: 100)).ToArray();
        tape[1] = tape[1] with { Frames = [] };
        tape[2] = tape[2] with { Frames = [tape[2].Frames[0]] };
        var baseline = ExecutionExperiment.Run(tape, Design, Fit(), Costs);
        var thin = ExecutionExperiment.Run(tape, Design, Fit(), Costs with { QueueAhead = 0.5m });
        Assert.Equal(baseline.Sessions.Select(r => r.Trials[MatchedControl].FirstRequested),
            thin.Sessions.Select(r => r.Trials[MatchedControl].FirstRequested));
        Assert.Equal(100m, thin.Sessions[0].Trials[Adaptive].ShortfallBps);
        Assert.Equal(0m, thin.Sessions[0].Trials[Adaptive].Turnover);
        Assert.Equal(75, thin.Sessions[2].Trials[Adaptive].Filled);
        Assert.Equal(51.5m, thin.Sessions[2].Trials[Adaptive].ShortfallBps);
        Assert.Equal(0m, thin.Summary[Adaptive].CompletionRate);
        Assert.True(thin.Summary[Adaptive].FilledFraction < baseline.Summary[Adaptive].FilledFraction);
        Assert.Equal(40, thin.Sessions.Count);
    }

    [Fact]
    public void InvalidTimingControlsAndCancellationAreRejected()
    {
        var a = Session(0, 5, 5);
        var b = Session(1, 5, 5);
        foreach (var invalid in new[] { a, b with { Shares = 99 }, b with { Second = b.Start },
            b with { FirstVolumeWeight = 1m }, b with { Scenario = b.Scenario with { Symbol = "ABC" } } })
            Assert.Throws<ArgumentException>(() => ExecutionExperiment.Run([a, invalid], Design, Fit(), Costs));
        foreach (var invalid in new[] { Design with { PlaceboLag = 0 }, Design with { PlaceboLag = 2 },
            Design with { Inference = new(0) }, Design with { AdaptiveTilt = 0.5m } })
            Assert.Throws<ArgumentOutOfRangeException>(() => ExecutionExperiment.Run([a, b], invalid, Fit(), Costs));
        Assert.Throws<OperationCanceledException>(() =>
            ExecutionExperiment.Run([a, b], Design, Fit(), Costs, new CancellationToken(true)));
    }

    [Fact]
    public void MissingLagSourceAndUnmatchedFillsWithholdInferenceButRetainEveryPair()
    {
        var tape = Enumerable.Range(0, 41).Select(i => Session(i, 10 + i, 20)).ToArray();
        tape[0] = tape[0] with { Forecast = null };
        var result = ExecutionExperiment.Run(tape, Design, Fit(), Costs);
        Assert.Equal(40, result.Sessions.Count);
        Assert.Null(result.Sessions[0].PlaceboPointBps);
        Assert.Equal(1, result.Balance.MissingPlaceboPoints);
        Assert.Equal(1, result.Balance.PlaceboSizeDiscrepancies);
        Assert.Equal(StrategyInferenceStatus.EvidenceWarning, result.Attribution.AgainstPlacebo.Status);
        Assert.Null(result.Attribution.AgainstPlacebo.Lower);
        Assert.Equal(StrategyInferenceStatus.Measured, result.Attribution.AgainstMatched.Status);

        var oneBook = tape.Select(s => s with { Frames = [s.Frames[0]] }).ToArray();
        var partial = ExecutionExperiment.Run(oneBook, Design, Fit(), Costs);
        Assert.True(partial.Balance.MatchedFillDiscrepancies > 0);
        Assert.Equal(40, partial.Sessions.Count);
        Assert.Equal(StrategyInferenceStatus.EvidenceWarning, partial.Attribution.AgainstMatched.Status);
        Assert.Null(partial.Attribution.AgainstMatched.Upper);
    }

    [Fact]
    public void NonTerminatingCostsReconcileAndImpactChangesMpcWithoutChangingOtherArms()
    {
        var tape = Enumerable.Range(0, 32).Select(i => Session(i, 20, -20) with { Reference = 99.99m }).ToArray();
        var design = Design with { MpcImpactPerShare = 0.01m, ReferenceTilt = 0.1m };
        var result = ExecutionExperiment.Run(tape, design, Fit(), Costs);
        var effects = result.Attribution;
        Assert.Equal(effects.Total.Mean, effects.Activity.Mean + effects.Signal.Mean + effects.Interaction.Mean);
        Assert.Equal(effects.Total.Mean, effects.ActivityShare + effects.SignalShare);
        Assert.All(result.Sessions, row =>
        {
            Assert.Equal(45, row.Trials[Mpc].FirstRequested);
            Assert.Equal(25, row.Trials[Adaptive].FirstRequested);
            Assert.Equal(40, row.Trials[ReferenceWithSignal].FirstRequested);
        });
    }

    [Fact]
    public void NumericGapsRetainPairedSessionsAndFallBackWithoutSuppressingTheUngatedPoint()
    {
        var tape = new[] { Session(0, 1, 1), Session(1, 1, 4, decimal.MaxValue),
            Session(2, 1, decimal.MaxValue), Session(3, 1, 1) };
        var fit = ConformalCalibration.Fit(Split with { MinimumSamples = 1, Coverage = 0.5m },
            [new(new(Split.ModelVersion, Test.AddDays(-2), 0m, 1m), Test.AddDays(-1), 2m)]);
        var result = ExecutionExperiment.Run(tape, Design, fit, Costs);
        Assert.Equal(3, result.Sessions.Count);
        Assert.Equal(1, result.Intervals.Eligible);
        Assert.Equal(StrategyInferenceStatus.EvidenceWarning, result.Intervals.Coverage!.Status);
        Assert.All(result.Sessions.Take(2), row =>
        {
            Assert.Equal(ForecastGateReason.UnrepresentableInterval, row.Gate.Reason);
            Assert.Equal(50, row.Trials[Conformal].FirstRequested);
            Assert.Equal(75, row.Trials[Adaptive].FirstRequested);
        });
    }

    [Fact]
    public void RepresentableEndpointsRetainCoverageEvenWhenFullWidthCannotBeReported()
    {
        var tape = new[] { Session(0, 1, 1), Session(1, 1, 0, decimal.MaxValue) };
        var result = ExecutionExperiment.Run(tape, Design, Fit(), Costs);
        Assert.Equal(ForecastGateReason.TooWide, result.Sessions.Single().Gate.Reason);
        Assert.Equal(1, result.Intervals.Covered);
        Assert.Null(result.Intervals.MeanWidthBps);
    }
}
