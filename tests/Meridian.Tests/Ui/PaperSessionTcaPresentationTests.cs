using System.Text.Json;
using FluentAssertions;
using Meridian.Execution.Services;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The desktop transaction-cost view (linked from <c>src/Meridian.Wpf</c>) must read the shared
/// <see cref="SessionTcaReport"/> with the same rules as the browser panel.
/// </summary>
public sealed class PaperSessionTcaPresentationTests
{
    [Fact]
    public void Build_PartialCoverage_LeadsWithReportedRateAndWarnsThatAllFillRateUnderstates()
    {
        var view = PaperSessionTcaPresentationBuilder.Build(Report(
            new SessionTcaCostSummary(5m, 60_000m, 40_000m, 100_000m, 0.5, 4, 2, 2)
            {
                CommissionCoverage = new SessionCommissionCoverage(3, 50_000m, 5m)
            }));

        view.IsEmpty.Should().BeFalse();
        view.IsCoverageWarning.Should().BeTrue();
        view.CoverageTitle.Should().Be("Commission coverage is partial");
        view.CoverageDetail.Should().Be(
            "1 fill of 4 carried no commission amount. The rate over all fills (0.50 bps) understates cost; use the rate over reported fills.");
        view.CostRows[0].Should().Be(new PaperSessionTcaValueRow(
            "Commission rate (reported fills)", "1.00 bps", "Over 50,000.00 of notional"));
        view.CostRows[2].Detail.Should().Be("Buy 60,000.00 · Sell 40,000.00");
        view.CostRows[3].Detail.Should().Be("2 buy · 2 sell");
    }

    [Fact]
    public void Build_NoCommissionEvidence_ReadsUnknownNotZero()
    {
        var view = PaperSessionTcaPresentationBuilder.Build(Report(
            new SessionTcaCostSummary(0m, 1_000m, 0m, 1_000m, 0.0, 2, 2, 0),
            symbols:
            [
                new SessionSymbolTcaSummary("AAPL", 1_000m, 0m, 100m, 0m, 0m, 0.0, 2)
            ]));

        view.IsCoverageWarning.Should().BeTrue();
        view.CoverageTitle.Should().Be("No commission evidence");
        view.CoverageDetail.Should().Be("None of the 2 fills carried a commission amount. Costs are unknown, not zero.");
        view.CostRows[0].Value.Should().Be("No commission reported");
        view.CostRows[0].HasDetail.Should().BeFalse();

        var row = view.SymbolRows.Should().ContainSingle().Subject;
        row.Commission.Should().Be("No commission reported");
        row.Rate.Should().Be("No commission reported");
        row.AvgBuyPrice.Should().Be("100.00");
        row.AvgSellPrice.Should().Be("No fills");
    }

    [Fact]
    public void Build_FullCoverage_IsSuccessAndSymbolRatesShowSampleOnlyWhenPartial()
    {
        var view = PaperSessionTcaPresentationBuilder.Build(Report(
            new SessionTcaCostSummary(3m, 20_000m, 10_000m, 30_000m, 1.0, 3, 2, 1)
            {
                CommissionCoverage = new SessionCommissionCoverage(3, 30_000m, 3m)
            },
            symbols:
            [
                new SessionSymbolTcaSummary("MSFT", 20_000m, 10_000m, 412.12345m, 415.5m, 3m, 1.0, 3)
                {
                    CommissionCoverage = new SessionCommissionCoverage(3, 30_000m, 3m)
                },
                new SessionSymbolTcaSummary("SPY", 0m, 4_000m, 0m, 400m, 1m, 2.5, 2)
                {
                    CommissionCoverage = new SessionCommissionCoverage(1, 2_000m, 1m)
                }
            ]));

        view.IsCoverageWarning.Should().BeFalse();
        view.CoverageTitle.Should().Be("Every fill reported a commission");
        view.CoverageDetail.Should().Be("3 of 3 fills carried a commission amount, including zero.");
        view.SymbolRows[0].AvgBuyPrice.Should().Be("412.1235");
        view.SymbolRows[0].AvgSellPrice.Should().Be("415.50");
        view.SymbolRows[0].Rate.Should().Be("1.00 bps");
        view.SymbolRows[1].AvgBuyPrice.Should().Be("No fills");
        view.SymbolRows[1].Commission.Should().Be("1.00");
        view.SymbolRows[1].Rate.Should().Be("5.00 bps (1 of 2 fills)");
    }

    [Fact]
    public void Build_ExecutionQuality_ShowsSampleCountsOrAbsence()
    {
        var costs = new SessionTcaCostSummary(1m, 10_000m, 0m, 10_000m, 1.0, 4, 4, 0)
        {
            CommissionCoverage = new SessionCommissionCoverage(4, 10_000m, 1m)
        };

        var measured = PaperSessionTcaPresentationBuilder.Build(Report(costs,
            quality: new SessionTcaExecutionQuality(1, 2.3456, 1.5, 3) { BenchmarkedFillCount = 2 }));
        measured.QualityRows[0].Value.Should().Be("+2.35 bps");
        measured.QualityRows[0].Detail.Should().Be(
            "Notional-weighted over 2 of 4 fills from 1 limit order; positive is better than the limit");
        measured.QualityRows[1].Value.Should().Be("1.5 s");
        measured.QualityRows[1].Detail.Should().Be("From order creation, over 3 of 4 fills");

        var absent = PaperSessionTcaPresentationBuilder.Build(Report(costs, quality: SessionTcaExecutionQuality.Empty));
        absent.QualityRows[0].Value.Should().Be("No limit-priced fills");
        absent.QualityRows[0].Detail.Should().Be("Market orders have no limit to compare against");
        absent.QualityRows[1].Value.Should().Be("No order timing retained");
        absent.QualityRows[1].HasDetail.Should().BeFalse();
    }

    [Fact]
    public void Build_EmptyTape_IsExplainedAndCarriesProvenanceAndScope()
    {
        var view = PaperSessionTcaPresentationBuilder.Build(Report(
            new SessionTcaCostSummary(0m, 0m, 0m, 0m, 0.0, 0, 0, 0)));

        view.IsEmpty.Should().BeTrue();
        view.EmptyText.Should().Be("This session has no usable fills yet, so there are no transaction costs to analyse.");
        view.ProvenanceText.Should().StartWith("Computed ")
            .And.EndWith("from the session's retained fill and order history for strategy strat-1.");
        view.ScopeText.Should().Contain("does not name")
            .And.Contain("no arrival-price, VWAP or market-impact benchmark")
            .And.Contain("Paper fills are simulated");
        view.OutlierText.Should().Be("No fill charged more than three times the session's median commission rate.");
    }

    [Fact]
    public void Build_Outliers_AreCountedAndDescribed()
    {
        var view = PaperSessionTcaPresentationBuilder.Build(Report(
            new SessionTcaCostSummary(10m, 10_000m, 0m, 10_000m, 10.0, 2, 2, 0)
            {
                CommissionCoverage = new SessionCommissionCoverage(2, 10_000m, 10m)
            },
            outliers: [new SessionTcaFillOutlier("ord-9", "AAPL", 1_000m, 8m, 80.0, DateTimeOffset.UnixEpoch)]));

        view.OutlierText.Should().Be("1 fill charged more than three times the session's median commission rate.");
        view.OutlierRows.Should().ContainSingle().Which.Text.Should()
            .StartWith("AAPL · order ord-9 · 80.00 bps · commission 8.00 on 1,000.00 · ");
    }

    [Fact]
    public void ServerJson_RoundTripsCoverageAndBenchmarkCountsThroughDesktopOptions()
    {
        var report = Report(
            new SessionTcaCostSummary(5m, 60_000m, 40_000m, 100_000m, 0.5, 4, 2, 2)
            {
                CommissionCoverage = new SessionCommissionCoverage(3, 50_000m, 5m)
            },
            quality: new SessionTcaExecutionQuality(1, 2.0, 1.0, 2) { BenchmarkedFillCount = 2 });

        var json = JsonSerializer.Serialize(report, JsonSerializerOptions.Web);
        var read = JsonSerializer.Deserialize<SessionTcaReport>(json, DesktopJsonOptions.Api)!;

        read.CostSummary.CommissionCoverage.Should().Be(new SessionCommissionCoverage(3, 50_000m, 5m));
        read.CostSummary.CommissionCoverage.ReportedRateBps.Should().Be(1.00m);
        read.ExecutionQuality.BenchmarkedFillCount.Should().Be(2);
        PaperSessionTcaPresentationBuilder.Build(read).CostRows[0].Value.Should().Be("1.00 bps");
    }

    private static SessionTcaReport Report(
        SessionTcaCostSummary costs,
        IReadOnlyList<SessionSymbolTcaSummary>? symbols = null,
        IReadOnlyList<SessionTcaFillOutlier>? outliers = null,
        SessionTcaExecutionQuality? quality = null)
        => new(
            "paper-1",
            "strat-1",
            new DateTimeOffset(2026, 12, 16, 15, 30, 0, TimeSpan.Zero),
            costs,
            symbols ?? [],
            outliers ?? [],
            quality ?? SessionTcaExecutionQuality.Empty);
}
