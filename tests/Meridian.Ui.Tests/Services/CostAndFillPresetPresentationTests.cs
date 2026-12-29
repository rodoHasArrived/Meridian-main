using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services;
using Xunit;

namespace Meridian.Ui.Tests.Services;

public sealed class CostAndFillPresetPresentationTests
{
    private static readonly CostAndFillSettingsDto UsEquities = new(
        "PerShare", 0.005m, 1m, null, 5m, 0.1m, 0.05m, "NextBar", "Conservative");

    [Fact]
    public void Settings_RoundTripThroughTheEditorForm_WithTheVolumeCapAsAPercentage()
    {
        var form = CostAndFillPresetPresentation.ToForm(UsEquities);

        form.VolumeCapPercent.Should().Be("5");
        form.CommissionMaximum.Should().BeEmpty("a missing maximum means uncapped");
        form.CommissionRate.Should().Be("0.005");
        var result = CostAndFillPresetPresentation.Parse(form);
        result.IsValid.Should().BeTrue();
        result.Settings.Should().Be(UsEquities);
    }

    [Fact]
    public void Parse_ReportsEveryProblemTheServerWouldRefuse_InOnePass()
    {
        var form = CostAndFillPresetPresentation.ToForm(UsEquities) with
        {
            CommissionMinimum = "10",
            CommissionMaximum = "5",
            SlippageBasisPoints = "-1",
            VolumeCapPercent = "150",
            MarketImpactCoefficient = "abc",
        };

        var result = CostAndFillPresetPresentation.Parse(form);

        result.IsValid.Should().BeFalse();
        result.Problems.Should().Equal(
            "Market impact coefficient must be a number.",
            "Commission maximum cannot be below the minimum.",
            "Slippage cannot be negative.",
            "Volume cap must be between 0 (no cap) and 100%.");
    }

    [Fact]
    public void Parse_RefusesBlankNumbersAndUnknownEnumNames()
    {
        var form = CostAndFillPresetPresentation.ToForm(UsEquities) with
        {
            SlippageBasisPoints = "  ",
            FillTiming = "WheneverConvenient",
        };

        CostAndFillPresetPresentation.Parse(form).Problems.Should().Equal(
            "Slippage must be a number.",
            "Choose a known fill timing.");
    }

    [Theory]
    [InlineData("PerShare", 0.005, 1, null, "$0.005 per share, $1.00 minimum")]
    [InlineData("PerShare", 0.005, 1, 20.0, "$0.005 per share, $1.00 minimum, $20.00 maximum")]
    [InlineData("Percentage", 2, 1, null, "2 bps of notional, $1.00 minimum")]
    [InlineData("Free", 0, 0, null, "None")]
    public void FormatCommission_DescribesCostsTheWayTheBrowserDoes(
        string kind, double rate, double minimum, double? maximum, string expected)
    {
        var settings = UsEquities with
        {
            CommissionKind = kind,
            CommissionRate = (decimal)rate,
            CommissionMinimum = (decimal)minimum,
            CommissionMaximum = (decimal?)maximum,
        };

        CostAndFillPresetPresentation.FormatCommission(settings).Should().Be(expected);
    }

    [Fact]
    public void FormatCommission_NamesThePinnedBrokerSchedule()
    {
        var settings = UsEquities with
        {
            CommissionKind = "BrokerSchedule",
            CommissionScheduleId = "lean.interactive-brokers.fixed",
            CommissionScheduleVersion = "lean-0ab297a8e6fe"
        };

        CostAndFillPresetPresentation.FormatCommission(settings)
            .Should().Be("Broker fee schedule lean.interactive-brokers.fixed (version lean-0ab297a8e6fe)");
        CostAndFillPresetPresentation.FormatCommission(settings with { CommissionScheduleId = null })
            .Should().Be("Broker fee schedule (not recorded)");
    }

    [Fact]
    public void Formatting_NamesFillsVolumeCapAndChanges()
    {
        CostAndFillPresetPresentation.FormatFills(UsEquities).Should().Be("Next bar, conservative limit and stop fills");
        CostAndFillPresetPresentation.FormatVolumeCap(0.05m).Should().Be("Up to 5% of each bar's volume");
        CostAndFillPresetPresentation.FormatVolumeCap(0m).Should().Be("No volume cap");
        CostAndFillPresetPresentation.FormatChange(new CostAndFillPresetVersionDto(
                2, UsEquities, "controller", new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero), "Broker slippage study"))
            .Should().Be("2026-12-02 09:00 UTC by controller: Broker slippage study");
    }

    [Fact]
    public void DescribeFailure_ExplainsConcurrentEditsAndPassesThroughServerReasons()
    {
        CostAndFillPresetPresentation.DescribeFailure(409,
                """{"code":"stale_version","error":"Preset 'x' is at version 2, not 1."}""", "fallback")
            .Should().Be(CostAndFillPresetPresentation.StaleVersionText);
        CostAndFillPresetPresentation.DescribeFailure(409,
                """{"code":"duplicate_name","error":"A preset named 'High friction' already exists."}""", "fallback")
            .Should().Be("A preset named 'High friction' already exists.");
        CostAndFillPresetPresentation.DescribeFailure(403, string.Empty, "fallback")
            .Should().Be("Changing cost and fill presets requires the ModifyConfig permission.");
        CostAndFillPresetPresentation.DescribeFailure(500, "not json", "fallback").Should().Be("not json");
    }
}
