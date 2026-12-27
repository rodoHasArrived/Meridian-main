using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Backtesting.Tests;

public sealed class CanonicalBacktestResultNormalizerTests
{
    [Theory]
    [InlineData("{}", false, false, false)]
    [InlineData("""{"Portfolio":{"StartingCapital":"100000"},"Statistics":{"Total Return":"0%","Sharpe Ratio":"0.00"}}""", true, true, true)]
    [InlineData("""{"Statistics":{"Total Return":"5%","Sharpe Ratio":"NaN"}}""", false, true, false)]
    [InlineData("""{"Portfolio":{"StartingCapital":null},"Statistics":{"Total Return":"missing","Sharpe Ratio":"1.20"}}""", false, false, true)]
    public void FromLeanResult_RetainsFieldPresenceBeforeCompatibilityDefaults(
        string report, bool hasCapital, bool hasReturn, bool hasSharpe)
    {
        using var doc = JsonDocument.Parse(report);
        var result = CanonicalBacktestResultNormalizer.FromLeanResult(doc.RootElement, "lean-presence", "Synthetic");
        var metadata = JsonSerializer.Deserialize<BacktestEngineMetadata>(JsonSerializer.Serialize(result.EngineMetadata));
        metadata!.ImportedMetrics.Should().Be(new ImportedMetricCoverage(hasCapital, hasReturn, hasSharpe));
    }

    [Fact]
    public void FromLeanResult_NormalizesSummaryMetricsAndCoverageMetadata()
    {
        using var doc = JsonDocument.Parse("""
        {
          "Period": { "Start": "2026-01-02T00:00:00Z", "End": "2026-01-31T00:00:00Z" },
          "Portfolio": { "StartingCapital": "250000" },
          "Statistics": {
            "Total Return": "12.5%",
            "Sharpe Ratio": "1.34",
            "Total Trades": "42"
          }
        }
        """);

        var result = CanonicalBacktestResultNormalizer.FromLeanResult(
            doc.RootElement,
            backtestId: "lean-42",
            algorithmName: "Mean Reversion");

        result.EngineMetadata.Should().NotBeNull();
        result.EngineMetadata!.EngineId.Should().Be("Lean");
        result.EngineMetadata.ExternalRunId.Should().Be("lean-42");
        result.EngineMetadata.ResultKind.Should().Be(BacktestResultKinds.SummaryOnly);
        result.EngineMetadata.CoverageWarnings.Should().ContainSingle()
            .Which.Should().Contain("summary metrics only");
        result.Request.From.Should().Be(new DateOnly(2026, 1, 2));
        result.Request.To.Should().Be(new DateOnly(2026, 1, 31));
        result.Metrics.InitialCapital.Should().Be(250_000m);
        result.Metrics.FinalEquity.Should().Be(281_250m);
        result.Metrics.TotalReturn.Should().Be(0.125m);
        result.Metrics.SharpeRatio.Should().Be(1.34d);
        result.Metrics.TotalTrades.Should().Be(42);
        result.Fills.Should().BeEmpty();
        result.CashFlows.Should().BeEmpty();
    }

    // Independent expectation: 50% over exactly 1,095 calendar days (2024-03-01 -> 2027-03-01)
    // compounds to 1.5^(365/1095) - 1 = 1.5^(1/3) - 1 = 0.1447142425533... a year (computed with
    // 40-digit decimal arithmetic outside the code under test). Before, the import reported the
    // 50% total as the annual return. Tolerance 1e-9: the annual rate is a statistic computed in
    // double, not a posted monetary amount.
    [Fact]
    public void FromLeanResult_AnnualizesTotalReturnOverThePeriodWhenLeanOmitsCompoundingAnnualReturn()
    {
        using var doc = JsonDocument.Parse("""
        {
          "Period": { "Start": "2024-03-01T00:00:00Z", "End": "2027-03-01T00:00:00Z" },
          "Portfolio": { "StartingCapital": "100000" },
          "Statistics": { "Total Return": "50%" }
        }
        """);

        var result = CanonicalBacktestResultNormalizer.FromLeanResult(doc.RootElement, "lean-3y", "Three Years");

        result.Metrics.TotalReturn.Should().Be(0.5m);
        result.Metrics.AnnualizedReturn.Should().BeApproximately(0.1447142426m, 0.000000001m);
    }

    [Fact]
    public void FromLeanResult_PrefersLeansReportedCompoundingAnnualReturn()
    {
        using var doc = JsonDocument.Parse("""
        {
          "Period": { "Start": "2024-03-01T00:00:00Z", "End": "2027-03-01T00:00:00Z" },
          "Statistics": { "Total Return": "50%", "Compounding Annual Return": "14.471%" }
        }
        """);

        var result = CanonicalBacktestResultNormalizer.FromLeanResult(doc.RootElement, "lean-car", "CAR");

        result.Metrics.AnnualizedReturn.Should().Be(0.14471m);
    }

    // Lean writes invariant statistics. On a host whose culture uses ',' as the decimal separator,
    // culture-sensitive parsing read "12.5" as 125 (a 125% return) and "1.34" as 134.
    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("en-US")]
    public void FromLeanResult_ParsesStatisticsIndependentOfHostCulture(string culture)
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
            using var doc = JsonDocument.Parse("""
            {
              "Period": { "Start": "2026-01-02T00:00:00Z", "End": "2026-01-31T00:00:00Z" },
              "Portfolio": { "StartingCapital": "250000.50" },
              "Statistics": { "Total Return": "12.5%", "Sharpe Ratio": "1.34", "Total Trades": "1,042" }
            }
            """);

            var result = CanonicalBacktestResultNormalizer.FromLeanResult(doc.RootElement, "lean-culture", "Culture");

            result.Metrics.TotalReturn.Should().Be(0.125m);
            result.Metrics.SharpeRatio.Should().Be(1.34d);
            result.Metrics.InitialCapital.Should().Be(250_000.50m);
            result.Metrics.TotalTrades.Should().Be(1_042);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void FromNative_MarksResultAsFullCanonicalCoverage()
    {
        var request = new BacktestRequest(
            From: new DateOnly(2026, 1, 2),
            To: new DateOnly(2026, 1, 3),
            Symbols: ["AAPL"],
            InitialCash: 100_000m);
        var metrics = new BacktestMetrics(
            InitialCapital: 100_000m,
            FinalEquity: 101_000m,
            GrossPnl: 1_000m,
            NetPnl: 1_000m,
            TotalReturn: 0.01m,
            AnnualizedReturn: 0.01m,
            SharpeRatio: 1d,
            SortinoRatio: 1d,
            CalmarRatio: 1d,
            MaxDrawdown: 0m,
            MaxDrawdownPercent: 0m,
            MaxDrawdownRecoveryDays: 0,
            ProfitFactor: 1d,
            WinRate: 1d,
            TotalTrades: 1,
            WinningTrades: 1,
            LosingTrades: 0,
            TotalCommissions: 1m,
            TotalMarginInterest: 0m,
            TotalShortRebates: 0m,
            Xirr: 0d,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var source = new BacktestResult(
            Request: request,
            Universe: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AAPL" },
            Snapshots: Array.Empty<PortfolioSnapshot>(),
            CashFlows: Array.Empty<CashFlowEntry>(),
            Fills: Array.Empty<FillEvent>(),
            Metrics: metrics,
            Ledger: new Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.FromSeconds(1),
            TotalEventsProcessed: 1);

        var result = CanonicalBacktestResultNormalizer.FromNative(source);

        result.EngineMetadata.Should().Be(new BacktestEngineMetadata("MeridianNative", ResultKind: BacktestResultKinds.Full));
        result.Metrics.Should().BeSameAs(source.Metrics);

        var measuredZero = CanonicalBacktestResultNormalizer.FromNative(source with
        {
            EngineMetadata = new BacktestEngineMetadata("BrokerPaper")
            {
                FinancingCoverageStatus = BacktestFinancingCoverageStatuses.Available,
                RunAttributedMarginInterest = 0m
            }
        });
        measuredZero.EngineMetadata!.FinancingCoverageStatus.Should().Be(BacktestFinancingCoverageStatuses.Available);
        measuredZero.EngineMetadata.RunAttributedMarginInterest.Should().Be(0m);
        result.EngineMetadata!.FinancingCoverageStatus.Should().BeNull("legacy/native coverage is not silently assessed");
    }
}
