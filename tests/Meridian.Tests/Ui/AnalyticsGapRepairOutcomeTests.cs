using FluentAssertions;
using Meridian.Contracts.Backfill;
using Meridian.Ui.Shared.Endpoints;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class AnalyticsGapRepairOutcomeTests
{
    private static readonly DateOnly From = new(2026, 11, 2);
    private static readonly DateOnly To = new(2026, 11, 6);

    private static BackfillResult Result(params SymbolValidationSignal[] signals) =>
        new(true, "composite", signals.Select(s => s.Symbol).ToArray(), From, To,
            signals.Sum(s => s.BarsWritten), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            SymbolValidationSignals: signals);

    [Fact]
    public void PassWithBars_IsRepaired_WithRecordsFromTheSymbol()
    {
        var detail = AnalyticsEndpoints.DescribeRepairOutcome("SPY", Result(SymbolValidationSignal.Pass("SPY", 5, From, To)));

        detail.Repaired.Should().BeTrue();
        detail.RecordsRecovered.Should().Be(5);
        detail.Error.Should().BeNull();
    }

    [Fact]
    public void ZeroBarsWarning_InASuccessfulRun_IsNotReportedAsRepaired()
    {
        var detail = AnalyticsEndpoints.DescribeRepairOutcome(
            "SPY",
            Result(SymbolValidationSignal.Warn("SPY", From, To, "Provider returned zero bars for the requested date range")));

        detail.Repaired.Should().BeFalse();
        detail.AlreadyCovered.Should().BeFalse();
        detail.Error.Should().Contain("zero bars");
    }

    [Fact]
    public void CheckpointSkip_IsAlreadyCovered_NotRepairedOrFailed()
    {
        var detail = AnalyticsEndpoints.DescribeRepairOutcome(
            "SPY",
            Result(SymbolValidationSignal.PassSkipped("SPY", 250, To)));

        detail.Repaired.Should().BeFalse();
        detail.AlreadyCovered.Should().BeTrue();
    }

    [Fact]
    public void MissingSignal_IsNotReportedAsRepaired()
    {
        var detail = AnalyticsEndpoints.DescribeRepairOutcome("QQQ", Result(SymbolValidationSignal.Pass("SPY", 5, From, To)));

        detail.Repaired.Should().BeFalse();
        detail.Error.Should().Contain("no result");
    }
}
