using Meridian.Contracts.Api.Quality;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class AdvancedAnalyticsViewModelTests
{
    [Fact]
    public void NewViewModel_DisablesInvalidActionsAndShowsComparisonGuidance()
    {
        var viewModel = new AdvancedAnalyticsViewModel(new FakeAdvancedAnalyticsService());

        viewModel.CanCompareProviders.Should().BeFalse();
        viewModel.CompareProvidersCommand.CanExecute(null).Should().BeFalse();
        viewModel.CompareGuidanceText.Should().Contain("Enter a symbol");
        viewModel.CanRepairGaps.Should().BeFalse();
        viewModel.RequestRepairGapsCommand.CanExecute(null).Should().BeFalse();
        viewModel.IsRepairConfirmationVisible.Should().BeFalse();

        viewModel.CompareSymbol = "aapl";

        viewModel.CanCompareProviders.Should().BeTrue();
        viewModel.CompareProvidersCommand.CanExecute(null).Should().BeTrue();
        viewModel.CompareGuidanceText.Should().Contain("AAPL");
    }

    [Fact]
    public async Task AnalyzeGaps_WithRepairableGaps_ShouldExposeInlineRepairConfirmation()
    {
        var service = new FakeAdvancedAnalyticsService();
        var viewModel = new AdvancedAnalyticsViewModel(service)
        {
            GapSymbol = "msft"
        };

        await viewModel.AnalyzeGapsAsync();

        viewModel.CanRepairGaps.Should().BeTrue();
        viewModel.RequestRepairGapsCommand.CanExecute(null).Should().BeTrue();
        viewModel.IsRepairConfirmationVisible.Should().BeFalse();
        viewModel.RepairConfirmationDetail.Should().Contain("1 bar gap");
        viewModel.RepairConfirmationDetail.Should().Contain("does not recover missing trades or quotes");
        viewModel.GapItems.Select(g => g.RepairableText).Should().Equal("Bar backfill", "Not repairable here");
        viewModel.RepairConfirmationDetail.Should().Contain("MSFT");

        viewModel.RequestRepairGapsCommand.Execute(null);

        viewModel.IsRepairConfirmationVisible.Should().BeTrue();
        viewModel.ConfirmRepairGapsCommand.CanExecute(null).Should().BeTrue();

        viewModel.CancelRepairGapsCommand.Execute(null);

        viewModel.IsRepairConfirmationVisible.Should().BeFalse();
    }

    [Fact]
    public void IsBarBackfillRepairable_TreatsTradeAndQuoteGapsAsNotRepairable()
    {
        AdvancedAnalyticsViewModel.IsBarBackfillRepairable(Gap("HistoricalBar", repairable: true)).Should().BeTrue();
        AdvancedAnalyticsViewModel.IsBarBackfillRepairable(Gap("Trade", repairable: true)).Should().BeFalse();
        AdvancedAnalyticsViewModel.IsBarBackfillRepairable(Gap("BboQuote", repairable: true)).Should().BeFalse();
        AdvancedAnalyticsViewModel.IsBarBackfillRepairable(Gap("HistoricalBar", repairable: false)).Should().BeFalse();
    }

    [Fact]
    public async Task AnalyzeGaps_WhenMonitoringUnavailable_ShowsUnavailableInsteadOfEmptySummary()
    {
        var service = new FakeAdvancedAnalyticsService();
        var viewModel = new AdvancedAnalyticsViewModel(service);
        await viewModel.AnalyzeGapsAsync();
        viewModel.CanRepairGaps.Should().BeTrue();

        service.MonitoringAvailable = false;
        await viewModel.AnalyzeGapsAsync();

        viewModel.IsGapSummaryVisible.Should().BeFalse();
        viewModel.GapItems.Should().BeEmpty();
        viewModel.CanRepairGaps.Should().BeFalse();
        viewModel.RequestRepairGapsCommand.CanExecute(null).Should().BeFalse();
        viewModel.StatusTitle.Should().Be("Gap analysis unavailable");
        viewModel.StatusMessage.Should().Contain("Quality monitoring not available");
    }

    [Fact]
    public async Task ConfirmRepairGapsCommand_ShouldRunRepairAndRefreshGapSummary()
    {
        var service = new FakeAdvancedAnalyticsService();
        var viewModel = new AdvancedAnalyticsViewModel(service);

        await viewModel.AnalyzeGapsAsync();
        viewModel.RequestRepairGapsCommand.Execute(null);

        await viewModel.ConfirmRepairGapsCommand.ExecuteAsync(null);

        service.RepairCalls.Should().Be(1);
        service.AnalyzeCalls.Should().Be(2, "the repair path refreshes the visible gap summary");
        viewModel.IsRepairConfirmationVisible.Should().BeFalse();
        viewModel.StatusTitle.Should().Be("Success");
        viewModel.StatusMessage.Should().Contain("daily bars written for 2 of 2 symbols");
        viewModel.StatusMessage.Should().Contain("5 bars");
        viewModel.StatusMessage.Should().Contain("Trade and quote gaps are not refilled");
        service.LastRepairOptions.Should().NotBeNull();
        service.LastRepairOptions!.Symbols.Should().Equal("AAPL");
        service.LastRepairOptions.From.Should().Be(new DateOnly(2026, 4, 28));
        service.LastRepairOptions.To.Should().Be(new DateOnly(2026, 4, 28));
    }

    [Fact]
    public async Task CompareProvidersCommand_WithSymbol_ShouldPopulateComparisonSummary()
    {
        var service = new FakeAdvancedAnalyticsService();
        var viewModel = new AdvancedAnalyticsViewModel(service)
        {
            CompareSymbol = "spy",
            CompareDate = new DateTime(2026, 4, 28)
        };

        await viewModel.CompareProvidersCommand.ExecuteAsync(null);

        service.LastCompareSymbol.Should().Be("SPY");
        service.LastCompareDate.Should().Be(new DateOnly(2026, 4, 28));
        viewModel.IsComparisonResultsVisible.Should().BeTrue();
        viewModel.ConsistencyScoreText.Should().Be("98.4%");
        viewModel.DiscrepancyCountText.Should().Be("1");
        viewModel.DiscrepancyItems.Should().ContainSingle();
    }

    [Fact]
    public void AdvancedAnalyticsPageSource_ShouldBindActionsThroughViewModelCommands()
    {
        var xaml = File.ReadAllText(GetRepositoryFilePath(@"src\Meridian.Wpf\Views\AdvancedAnalyticsPage.xaml"));
        var codeBehind = File.ReadAllText(GetRepositoryFilePath(@"src\Meridian.Wpf\Views\AdvancedAnalyticsPage.xaml.cs"));

        xaml.Should().Contain("Command=\"{Binding RefreshAllCommand}\"");
        xaml.Should().Contain("Command=\"{Binding DismissStatusCommand}\"");
        xaml.Should().Contain("Command=\"{Binding AnalyzeGapsCommand}\"");
        xaml.Should().Contain("Command=\"{Binding RequestRepairGapsCommand}\"");
        xaml.Should().Contain("Advanced analytics repair confirmation");
        xaml.Should().Contain("{Binding RepairConfirmationTitle}");
        xaml.Should().Contain("{Binding RepairConfirmationDetail}");
        xaml.Should().Contain("Command=\"{Binding ConfirmRepairGapsCommand}\"");
        xaml.Should().Contain("Command=\"{Binding CancelRepairGapsCommand}\"");
        xaml.Should().Contain("Command=\"{Binding CompareProvidersCommand}\"");
        xaml.Should().Contain("{Binding CompareGuidanceText}");
        xaml.Should().Contain("Command=\"{Binding GenerateReportCommand}\"");
        xaml.Should().NotContain("Click=\"Refresh_Click\"");
        xaml.Should().NotContain("Click=\"RepairGaps_Click\"");
        xaml.Should().NotContain("Click=\"CompareProviders_Click\"");

        codeBehind.Should().NotContain("MessageBox.Show");
        codeBehind.Should().NotContain("RepairGaps_Click");
        codeBehind.Should().NotContain("CompareProviders_Click");
        codeBehind.Should().NotContain("GenerateReport_Click");
    }

    private static string GetRepositoryFilePath(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository file '{relativePath}' from '{AppContext.BaseDirectory}'.");
    }

    private static AnalyticsGapRow Gap(
        string eventType,
        bool repairable,
        string symbol = "AAPL",
        DateTimeOffset? start = null,
        DateTimeOffset? end = null)
    {
        var gapStart = start ?? new DateTimeOffset(2026, 4, 28, 11, 0, 0, TimeSpan.Zero);
        var gapEnd = end ?? gapStart.AddHours(1);
        return new AnalyticsGapRow(
            Symbol: symbol,
            EventType: eventType,
            GapStart: gapStart,
            GapEnd: gapEnd,
            Duration: gapEnd - gapStart,
            EstimatedMissedEvents: 0,
            Severity: 4,
            PossibleCause: null,
            Provider: null,
            IsBarBackfillRepairable: repairable);
    }

    private sealed class FakeAdvancedAnalyticsService : AdvancedAnalyticsServiceBase
    {
        public bool MonitoringAvailable { get; set; } = true;
        public int AnalyzeCalls { get; private set; }
        public int RepairCalls { get; private set; }
        public GapRepairOptions? LastRepairOptions { get; private set; }
        public string? LastCompareSymbol { get; private set; }
        public DateOnly? LastCompareDate { get; private set; }

        public override Task<GapAnalysisResult> AnalyzeGapsAsync(GapAnalysisOptions options, CancellationToken ct = default)
        {
            AnalyzeCalls++;

            if (!MonitoringAvailable)
            {
                return Task.FromResult(new GapAnalysisResult
                {
                    Success = true,
                    MonitoringAvailable = false,
                    Message = "Quality monitoring not available"
                });
            }

            var now = new DateTimeOffset(2026, 4, 28, 14, 0, 0, TimeSpan.Zero);
            var symbol = options.Symbol ?? "AAPL";
            return Task.FromResult(new GapAnalysisResult
            {
                Success = true,
                TotalGaps = 2,
                TotalGapDuration = TimeSpan.FromHours(3),
                Gaps =
                [
                    Gap("HistoricalBar", repairable: true, symbol, now.AddHours(-3), now.AddHours(-1)),
                    Gap("trade", repairable: false, symbol, now.AddHours(-1), now)
                ]
            });
        }

        public override Task<AnalyticsGapRepairResult> RepairGapsAsync(GapRepairOptions options, CancellationToken ct = default)
        {
            RepairCalls++;
            LastRepairOptions = options;
            return Task.FromResult(new AnalyticsGapRepairResult
            {
                Success = true,
                GapsAttempted = 2,
                GapsRepaired = 2,
                RecordsRecovered = 5
            });
        }

        public override Task<CrossProviderComparisonResult> CompareProvidersAsync(
            CrossProviderComparisonOptions options,
            CancellationToken ct = default)
        {
            LastCompareSymbol = options.Symbol;
            LastCompareDate = options.Date;

            return Task.FromResult(new CrossProviderComparisonResult
            {
                Success = true,
                OverallConsistencyScore = 98.4,
                Discrepancies =
                [
                    new DataDiscrepancy
                    {
                        Timestamp = new DateTime(2026, 4, 28, 14, 30, 0, DateTimeKind.Utc),
                        DiscrepancyType = "price",
                        Provider1 = "Alpaca",
                        Provider2 = "Polygon",
                        Value1 = "512.10",
                        Value2 = "512.14",
                        Difference = 0.01
                    }
                ]
            });
        }
    }
}
