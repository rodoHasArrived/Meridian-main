using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Endpoints;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class StrategyRunAssumptionDiffTests
{
    private static readonly BacktestRequest DefaultRequest = new(
        From: new DateOnly(2026, 3, 2),
        To: new DateOnly(2026, 3, 31),
        Symbols: ["SPY"],
        InitialCash: 100_000m,
        DataRoot: "./data");

    private static StrategyRunExecutionAssumptionsDto Assumptions(ExecutionRealismDescriptor descriptor) => new(
        StrategyRunExecutionAssumptionsOrigin.Recorded,
        descriptor.DefaultExecutionModel.ToString(),
        descriptor.FillTiming.ToString(),
        descriptor.FillConservatism.ToString(),
        descriptor.CommissionKind.ToString(),
        descriptor.CommissionRate,
        descriptor.CommissionMinimum,
        descriptor.CommissionMaximum == decimal.MaxValue ? null : descriptor.CommissionMaximum,
        descriptor.SlippageBasisPoints,
        descriptor.MaxParticipationRate,
        descriptor.MarketImpactCoefficient,
        descriptor.AdjustForCorporateActions,
        descriptor.DelistingPolicy.ToString(),
        descriptor.DelistingHaircutPercent,
        descriptor.DelistingGraceDays,
        descriptor.RiskFreeRate,
        descriptor.AnnualMarginRate,
        descriptor.AnnualShortRebateRate);

    [Fact]
    public void BuildAssumptionChanges_ListsOnlySettingsThatDifferWithDisplayValues()
    {
        var quantLab = Assumptions(DefaultRequest.ToRealismDescriptor());
        var designer = Assumptions(DefaultRequest.ToRealismDescriptor() with
        {
            SlippageBasisPoints = 0m,
            CommissionKind = BacktestCommissionKind.Free
        });

        var changes = StrategyRunComparisonService.BuildAssumptionChanges(quantLab, designer);

        changes.Should().NotBeNull();
        changes!.Select(change => change.Key).Should().Equal("commissionKind", "slippageBasisPoints");
        changes.Should().ContainEquivalentOf(new ExecutionAssumptionChange("slippageBasisPoints", "Slippage", "5 bps", "0 bps"));
        changes.Should().ContainEquivalentOf(new ExecutionAssumptionChange("commissionKind", "Commission type", "PerShare", "Free"));
    }

    [Fact]
    public void BuildAssumptionChanges_IdenticalRunsHaveNoChangesAndNoWarning()
    {
        var assumptions = Assumptions(DefaultRequest.ToRealismDescriptor());

        var changes = StrategyRunComparisonService.BuildAssumptionChanges(assumptions, assumptions);

        changes.Should().NotBeNull().And.BeEmpty();
        StrategyRunComparisonService.DescribeAssumptionDifference(assumptions, assumptions, changes).Should().BeNull();
    }

    [Fact]
    public void MissingAssumptions_CannotBeRuledOutAndSayWhichRunLacksThem()
    {
        var assumptions = Assumptions(DefaultRequest.ToRealismDescriptor());

        StrategyRunComparisonService.BuildAssumptionChanges(assumptions, null).Should().BeNull();
        StrategyRunComparisonService.DescribeAssumptionDifference(assumptions, null, null)
            .Should().StartWith("The target run has no recorded cost and fill assumptions");
        StrategyRunComparisonService.DescribeAssumptionDifference(null, assumptions, null)
            .Should().StartWith("The base run has no recorded cost and fill assumptions");
        StrategyRunComparisonService.DescribeAssumptionDifference(null, null, null)
            .Should().StartWith("Neither run recorded cost and fill assumptions");
    }

    [Fact]
    public void UncappedCommissionMaximum_IsShownAsUncapped()
    {
        var uncapped = Assumptions(DefaultRequest.ToRealismDescriptor());
        var capped = uncapped with { CommissionMaximum = 25m };

        var change = StrategyRunComparisonService.BuildAssumptionChanges(uncapped, capped)!.Single();

        change.Should().Be(new ExecutionAssumptionChange("commissionMaximum", "Commission maximum", "Uncapped", "25"));
    }

    [Fact]
    public void DifferentSlippageScaling_IsReportedAndAnUnstatedMultiplierReadsAsTheDefault()
    {
        var unstated = Assumptions(DefaultRequest.ToRealismDescriptor());

        StrategyRunComparisonService.BuildAssumptionChanges(unstated, unstated with { SlippageVolatilityMultiplier = 50m })
            .Should().BeEmpty();
        StrategyRunComparisonService.BuildAssumptionChanges(unstated, unstated with { SlippageVolatilityMultiplier = 0m })!
            .Single().Should().Be(new ExecutionAssumptionChange("slippageVolatilityMultiplier", "Slippage volatility multiplier", "50", "0"));
    }

    [Fact]
    public void DifferentBrokerFeeSchedules_AreReportedAsAssumptionChanges()
    {
        var common = Assumptions(DefaultRequest.ToRealismDescriptor()) with
        {
            CommissionKind = nameof(BacktestCommissionKind.BrokerSchedule)
        };
        var baseline = common with { CommissionScheduleId = "lean-ibkr-us-equity", CommissionScheduleVersion = "1" };
        var target = common with { CommissionScheduleId = "lean-alpaca-us-equity", CommissionScheduleVersion = "2" };

        var changes = StrategyRunComparisonService.BuildAssumptionChanges(baseline, target);

        changes.Should().NotBeNull();
        changes!.Should().Equal(
            new ExecutionAssumptionChange("commissionScheduleId", "Broker fee schedule", "lean-ibkr-us-equity", "lean-alpaca-us-equity"),
            new ExecutionAssumptionChange("commissionScheduleVersion", "Broker fee schedule version", "1", "2"));
        StrategyRunComparisonService.DescribeAssumptionDifference(baseline, target, changes).Should().NotBeNull();
    }

    [Fact]
    public async Task BuildDiffAsync_RunsWithDifferentSlippage_ReportChangesAndWarning()
    {
        var store = new StrategyRunStore();
        var baseline = StrategyRunEntry.Start("momentum", "Momentum", RunType.Backtest) with
        {
            ExecutionRealism = DefaultRequest.ToRealismDescriptor()
        };
        var target = StrategyRunEntry.Start("momentum", "Momentum", RunType.Backtest) with
        {
            ExecutionRealism = DefaultRequest.ToRealismDescriptor() with { SlippageBasisPoints = 0m }
        };
        await store.RecordRunAsync(baseline);
        await store.RecordRunAsync(target);
        var comparisons = new StrategyRunComparisonService(
            new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService()));

        var diff = await comparisons.BuildDiffAsync(new RunDiffRequest(baseline.RunId, target.RunId));

        diff.Should().NotBeNull();
        diff!.AssumptionChanges.Should().ContainSingle()
            .Which.Should().Be(new ExecutionAssumptionChange("slippageBasisPoints", "Slippage", "5 bps", "0 bps"));
        diff.CompatibilityWarnings.Should().Contain(warning =>
            warning.StartsWith("Runs used different cost and fill assumptions (slippage 5 bps → 0 bps)", StringComparison.Ordinal));
    }
}
