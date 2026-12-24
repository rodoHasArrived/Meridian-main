using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Xunit;

namespace Meridian.Backtesting.Tests;

public sealed class StrategyBuilderWalkForwardDiagnosticsTests
{
    private static readonly DateOnly Start = new(2025, 1, 6);

    [Fact]
    public void HoldOnly_TiedGainsAndOffsettingLoss_OmitsFirstMaximumAndPreservesPrecision()
    {
        var study = StrategyBuilderWalkForwardDiagnostics.Measure(
            [Period(0, 0.005m), Period(1, -0.005m), Period(2, 0.005m), Period(3, 0m)], false, null);

        study.Basis.Should().Be(StrategyBuilderObjective.NetPnl);
        study.MeasuredWindows.Should().Be(4);
        study.PositiveWindows.Should().Be(2);
        study.Total.Should().Be(0.005m);
        study.StrongestIndex.Should().Be(0);
        study.WithoutStrongest.Should().Be(0m);
        study.DependsOnStrongest.Should().BeTrue();
        study.Windows.Select(row => row.WithoutWindow).Should().Equal(0m, 0.010m, 0m, 0.005m);
    }

    [Fact]
    public void OneMeasuredPeriod_NoOmissionOrClaimOfDependence()
    {
        var study = StrategyBuilderWalkForwardDiagnostics.Measure([Period(0, -50m, 20m)], true, null);

        study.Total.Should().Be(20m, "rules lost 50 against a baseline loss of 70");
        study.StrongestIndex.Should().BeNull();
        study.WithoutStrongest.Should().BeNull();
        study.DependsOnStrongest.Should().BeFalse();
        study.Windows.Single().WithoutWindow.Should().BeNull();
    }

    [Fact]
    public void MissingBaselineAndUnusablePeriods_SeparateMeasuredZeroFromMissingAmounts()
    {
        var noSelection = Period(2, 0) with { SelectedParameters = null, TrainObjective = null, Test = null };
        var failed = Period(3, 0) with { Test = new(new Dictionary<string, double>(), Error: "No replay") };
        var study = StrategyBuilderWalkForwardDiagnostics.Measure(
            [Period(0, 60, 0), Period(1, 20), noSelection, failed, Period(4, 0, 0, days: 0)], true, null);

        study.Windows.Select(row => row.Status).Should().Equal(
            StrategyBuilderWindowStatus.Measured, StrategyBuilderWindowStatus.MissingBaseline,
            StrategyBuilderWindowStatus.NoSelection, StrategyBuilderWindowStatus.TestFailed, StrategyBuilderWindowStatus.NoTradingDays);
        study.Windows[0].Result.Should().Be(0m);
        study.Windows[1].NetPnl.Should().Be(20m);
        study.Windows.Skip(1).Should().OnlyContain(row => row.Result == null);
        study.MeasuredWindows.Should().Be(1);
        study.PairedObjectives.Should().Be(2, "both observed tests have a net P&L score");
        study.Total.Should().BeNull();
        study.Windows.Should().OnlyContain(row => row.WithoutWindow == null);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void RetainedStudy_IsConsistentOnlyWithTheEmbargoItWasRunWith(int embargo)
    {
        var from = Start;
        var to = Start.AddDays(40);
        var windows = Meridian.Backtesting.WalkForward.WalkForwardService.BuildWindows(from, to, 10, 7, embargoDays: embargo);
        var parameters = new Dictionary<string, double> { ["n"] = 1 };
        var periods = windows.Select(w => new StrategyBuilderWalkForwardWindow(w.Index, w.TrainFrom, w.TrainTo, w.TestFrom, w.TestTo,
            parameters, 1, new(parameters, 1, new(100, 101, 1, 0.01m, 0, null, 0, 0, null, 0, 0, 0, 5), null))).ToArray();
        var diagnostics = StrategyBuilderWalkForwardDiagnostics.Measure(periods, false, null);
        var (train, test) = diagnostics.PairedMeans();
        var study = new StrategyBuilderWalkForwardEvidence(10, 7, 0, false, StrategyBuilderObjective.NetPnl,
            [new StrategyBuilderParameterRange("n", [1])], windows.Count, windows.Count,
            diagnostics.Windows.Sum(row => row.NetPnl), null, 0, null, train, test)
        { Diagnostics = diagnostics, EmbargoDays = embargo };
        var assumptions = new StrategyBuilderBacktestRequest(null, from, to);

        diagnostics.IsConsistent(study, false, assumptions).Should().BeTrue();
        diagnostics.IsConsistent(study with { EmbargoDays = embargo + 1 }, false, assumptions)
            .Should().BeFalse("windows recorded under one embargo do not match a study that claims another");
    }

    private static StrategyBuilderWalkForwardWindow Period(int index, decimal net, decimal? contribution = null, int days = 5)
    {
        var start = Start.AddDays(index * 7);
        var parameters = new Dictionary<string, double>();
        return new(index, start, start.AddDays(6), start.AddDays(7), start.AddDays(13), parameters, 100,
            new(parameters, (double)net, new(100, 100 + net, net, net / 100m, 0, null, 0, 0, null, 0, 0, 0, days), contribution));
    }
}
