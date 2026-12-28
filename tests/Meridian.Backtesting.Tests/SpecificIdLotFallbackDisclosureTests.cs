using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.Tests;

public sealed class SpecificIdLotFallbackDisclosureTests
{
    private static readonly BiasDisclosureReport Baseline = new(
        FillTiming.NextBar,
        FillConservatism.Conservative,
        DelistingPolicy.LiquidateAtLastPrice,
        BiasDisclosureReport.UniverseSourceExplicit,
        CorporateActionsAdjusted: false,
        [],
        [],
        [],
        [
            new BiasDisclosureItem("fill-timing", BiasSeverity.Info, "Next-bar execution", "Next bar."),
            new BiasDisclosureItem("universe", BiasSeverity.Warning, "Universe", "Discovered.")
        ]);

    [Fact]
    public void RunWithoutFallbacks_LeavesTheDisclosureUntouched()
    {
        BacktestEngine.WithSpecificIdLotFallbackDisclosure(Baseline, []).Should().BeSameAs(Baseline);
    }

    [Fact]
    public void RunWithFallbacks_DisclosesThemUnderTheStableCode()
    {
        var at = new DateTimeOffset(2024, 1, 2, 15, 0, 0, TimeSpan.Zero);
        SpecificIdLotFallback[] fallbacks =
        [
            new("acct-1", "SPY", Guid.NewGuid(), at, SpecificIdFallbackReason.NoTargetLotId),
            new("acct-1", "spy", Guid.NewGuid(), at.AddDays(1), SpecificIdFallbackReason.NoTargetLotId),
            new("acct-1", "AAPL", Guid.NewGuid(), at.AddDays(2), SpecificIdFallbackReason.TargetLotNotOpen)
        ];

        var disclosed = BacktestEngine.WithSpecificIdLotFallbackDisclosure(Baseline, fallbacks);

        var item = disclosed.Items.Should().ContainSingle(entry => entry.Code == "lot-specific-id-fallback-fifo").Subject;
        BacktestEngine.SpecificIdLotFallbackDisclosureCode.Should().Be("lot-specific-id-fallback-fifo");
        item.Severity.Should().Be(BiasSeverity.Caution);
        item.Title.Should().Be("3 SpecificId close(s) relieved FIFO");
        item.Detail.Should().Contain("2 close(s) named no lot and 1 named a lot that was not open")
            .And.Contain("AAPL, SPY")
            .And.NotContain("spy,");
        disclosed.Items.Select(entry => entry.Severity).Should().BeInDescendingOrder();
        disclosed.Items.Should().HaveCount(3).And.Contain(Baseline.Items);
    }
}
