using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services;

namespace Meridian.Ui.Tests.Services;

public sealed class HoldingsLossStudyPresentationTests
{
    private static readonly HoldingsLossMeasureDto Now = new(300, 412.5, 0.0125, 600, new DateOnly(2026, 3, 9), 5_000);

    [Fact]
    public void Parse_ReadsTradesTheSameWayAsTheBrowser()
    {
        var result = HoldingsLossStudyPresentation.Parse(HoldingsLossStudyForm.Default with { Trades = "aapl -50, MSFT 20.5\nSPY +1", BarSource = " polygon " });

        result.Problems.Should().BeEmpty();
        result.Request!.Trades.Should().Equal(
            new HoldingsLossTradeDto("AAPL", -50m), new HoldingsLossTradeDto("MSFT", 20.5m), new HoldingsLossTradeDto("SPY", 1m));
        result.Request.Sessions.Should().Be(250);
        result.Request.Confidence.Should().Be(0.95m);
        result.Request.BarSource.Should().Be("polygon");
    }

    [Theory]
    [InlineData("AAPL", "is not a trade")]
    [InlineData("AAPL 0", "is not a trade")]
    [InlineData("AAPL 1e3", "is not a trade")]
    [InlineData("AAPL 5, aapl 6", "more than once")]
    public void Parse_RefusesAnUnreadableTradeRatherThanDroppingIt(string trades, string problem)
    {
        var result = HoldingsLossStudyPresentation.Parse(HoldingsLossStudyForm.Default with { Trades = trades });

        result.Request.Should().BeNull();
        result.Problems.Should().ContainSingle().Which.Should().Contain(problem);
    }

    [Fact]
    public void Build_WordsAGainAndAMissingPartInsteadOfShowingAMinusOrZero()
    {
        var view = HoldingsLossStudyPresentation.Build(
            Study() with
            {
                Proposed = Now with { ExpectedShortfall = -10 },
                Holdings =
                [
                    Holding("OLD", part: null) with { MarketValue = null, Excluded = "No stored prices." },
                    Holding("AAPL", part: 412.5) with { ValuedAt = HoldingsLossStudyTokens.ValuedAtStoredClose, ValuedOn = new DateOnly(2026, 12, 21) }
                ]
            },
            chosenSource: null);

        view.Measures[0].Now.Should().Be("412.50 USD, 1.25% of portfolio value");
        view.Measures[0].After.Should().Be("Gain of 10.00 USD");
        view.Measures[0].Change.Should().Be("-422.50 USD");
        view.Holdings.Select(row => row.Symbol).Should().Equal("AAPL", "OLD");
        view.Holdings[0].Value.Should().Be("1,000.00 USD (close of 2026-12-21)");
        view.Holdings[1].Should().BeEquivalentTo(new { Value = "No current value", Part = "Not measured", PriceHistory = "Left out: No stored prices." });
    }

    [Fact]
    public void Build_StatesPartialCoverageShortHistoryAndMissingCurrency()
    {
        var view = HoldingsLossStudyPresentation.Build(
            Study() with
            {
                Status = HoldingsLossStudyTokens.StatusPartial,
                Reading = HoldingsLossStudyTokens.ReadingSmallSample,
                Currency = null,
                CoveredGrossShare = 0.8,
                Sessions = 99,
                SkippedSessions = 1,
                Holdings = [Holding("OLD", null) with { Excluded = "No stored prices." }]
            },
            null);

        view.Coverage.Should().Contain("few bad days").And.Contain("You asked for 250 days; stored history covers 100.")
            .And.Contain("1 day skipped").And.Contain("does not state its currency").And.Contain("80% of gross holdings")
            .And.Contain("say nothing about OLD");
        view.Measures[1].Now.Should().Be("300.00");
    }

    [Fact]
    public void Build_WithNoFigures_ShowsNoMeasures()
    {
        var view = HoldingsLossStudyPresentation.Build(
            Study() with { Status = HoldingsLossStudyTokens.StatusUnavailable, Current = null, Summary = "No figure." }, null);

        view.HasFigures.Should().BeFalse();
        view.Measures.Should().BeEmpty();
        view.Coverage.Should().BeEmpty();
    }

    [Fact]
    public void Build_ComparesProvidersAndMarksTheOneInUse()
    {
        var view = HoldingsLossStudyPresentation.Build(
            Study() with
            {
                Holdings = [Holding("AAPL", 1) with { StoredSources = ["polygon", "alpaca"] }],
                SourceComparison = new HoldingsLossSourceComparisonDto(
                    [new("alpaca", ["Raw"], Now), new("polygon", ["SplitAdjusted"], Now)],
                    ["AAPL"], [], 90, new DateOnly(2026, 5, 1), 12.5, "AAPL", [-0.01, 0.02], null)
            },
            "POLYGON");

        view.Providers.Select(row => (row.Provider, row.Prices, row.InUse)).Should()
            .Equal(("alpaca", "as traded", ""), ("polygon", "split-adjusted", "In use"));
        view.SelectableSources.Should().Equal("alpaca", "polygon");
        view.ProviderNote.Should().Contain("adjust prices differently").And.Contain("2026-05-01, by 12.50 USD, mainly on AAPL: alpaca -1%, polygon 2%.");
    }

    [Theory]
    [InlineData(409, "{\"detail\":\"The portfolio is not available for this scope.\"}", "The portfolio is not available for this scope.")]
    [InlineData(409, "<html>", "could not run")]
    [InlineData(403, "{\"detail\":\"internal\"}", "do not have permission")]
    [InlineData(500, "{\"detail\":\"stack trace\"}", "could not run")]
    public void DescribeFailure_KeepsAHostReasonOnlyWhereOneIsMeantForTheOperator(int status, string body, string expected) =>
        HoldingsLossStudyPresentation.DescribeFailure(status, false, body).Should().Contain(expected);

    [Fact]
    public void Build_UsesOnlySuppliedDailyStatisticsAndPreservesMissingReasons()
    {
        var study = Study() with { Proposed = Now };
        HoldingsLossStudyPresentation.Build(study, null).DistributionNote.Should().Contain("unavailable");
        var current = new HoldingsLossShapeDto(new(0, null), new(Math.Sqrt(3), null),
            new(2 / Math.Sqrt(3), null), new(-2d / 3, null));
        var flat = new HoldingsLossStatisticDto(null, "Zero variance");
        var after = new HoldingsLossShapeDto(new(0, null), new(0, null), flat, flat);
        var d = new HoldingsLossDistributionDto("distribution/1", "Equal sessions, population moments (N)",
            250, study.From!.Value, study.To!.Value, "USD", 1, 0, current, after,
            after with { MeanLoss = new(-1e-14, null), StandardDeviation = new(-Math.Sqrt(3), null) }, null);
        var view = HoldingsLossStudyPresentation.Build(study with { Distribution = d }, null);
        view.DistributionNote.Should().Contain("250 stored sessions").And.Contain("Positive means loss");
        view.DistributionRows[0].Change.Should().Be("0.00 USD");
        view.DistributionRows[1].Should().Be(new HoldingsLossMeasureRow("Standard deviation", "1.73 USD", "0.00 USD", "-1.73 USD"));
        view.DistributionRows[2].Should().Be(new HoldingsLossMeasureRow("Skewness", "1.155", "Zero variance", "Zero variance"));
        view.DistributionRows[3].Now.Should().Be("-0.667");
        var stale = d with { Change = d.Change! with { Skewness = new(42, null) } };
        HoldingsLossStudyPresentation.Build(study with { Distribution = stale }, null)
            .DistributionRows[2].Change.Should().Be("Zero variance");
        foreach (var invalid in new[] { d with { Currency = "EUR" }, d with { Sessions = 249 }, d with { Method = "other" }, d with { Convention = "sample" } })
            HoldingsLossStudyPresentation.Build(study with { Distribution = invalid }, null).DistributionRows.Should().BeEmpty();
    }

    private static HoldingsLossHoldingDto Holding(string symbol, double? part) =>
        new(symbol, 10m, 1_000m, HoldingsLossStudyTokens.ValuedAtMark, null, "polygon", "SplitAdjusted", ["polygon"], null, part, part, null, null);

    private static HoldingsLossStudyDto Study() => new(
        HoldingsLossStudyTokens.StatusStudied, "Studied.", DateTimeOffset.UnixEpoch, "USD", 33_000m, 250, 0.95m,
        HoldingsLossStudyTokens.BasisAdjusted, 1, new DateOnly(2025, 12, 1), new DateOnly(2026, 12, 1), 250, 0, 12.5,
        HoldingsLossStudyTokens.ReadingMeasured, Now, null, null, [Holding("AAPL", 412.5)],
        [new(new DateOnly(2026, 3, 9), -600, null, [new("AAPL", -600, -0.06)], 0)],
        [new(new DateOnly(2026, 3, 9), -600, null), new(new DateOnly(2026, 3, 10), 20, null)],
        null, [], ["Past moves are not a forecast."], "abc");
}
