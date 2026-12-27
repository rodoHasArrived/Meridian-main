using System.IO;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Meridian.Strategies.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class StrategyRunBrowserViewModelTests
{
    // ── Helpers ───────────────────────────────────────────────────────────

    private static StrategyRunBrowserViewModel CreateEmpty()
    {
        var runService = new StrategyRunWorkspaceService(
            new StrategyRunStore(),
            new PortfolioReadService(),
            new LedgerReadService());
        return new StrategyRunBrowserViewModel(
            runService,
            NavigationService.Instance,
            WorkspaceService.Instance);
    }

    private static StrategyRunEntry MakeEntry(
        string strategyName,
        RunType runType = RunType.Backtest)
        => StrategyRunEntry.Start(
            strategyId: strategyName.ToLowerInvariant().Replace(" ", "-"),
            strategyName: strategyName,
            runType: runType);

    // ── Static configuration tests ────────────────────────────────────────

    [Fact]
    public void ModeFilters_ShouldContainAllExpectedValues()
    {
        var vm = CreateEmpty();

        vm.ModeFilters.Should().BeEquivalentTo(
            new[] { "All", "Backtest", "Paper", "Live" },
            options => options.WithStrictOrdering());
    }

    [Fact]
    public void InitialState_ShouldHaveDefaultModeFilterAndNoRuns()
    {
        var vm = CreateEmpty();

        vm.SelectedModeFilter.Should().Be("All");
        vm.Runs.Should().BeEmpty();
        vm.CanOpenSelectedRun.Should().BeFalse();
        vm.SelectionText.Should().Be("No strategy run selected");
        vm.SelectionDetail.Should().Contain("Select a run to stage compare");
        vm.ComparisonPanelDetail.Should().Be("Record at least two strategy runs before comparing results.");
    }

    [Fact]
    public void RunsTable_ShouldExposeDenseWorkbenchColumns()
    {
        var vm = CreateEmpty();

        vm.RunsTable.Title.Should().Be("Strategy runs table");
        vm.RunsTable.EmptyTitle.Should().Be("No strategy runs recorded");
        vm.RunsTable.Rows.Should().BeSameAs(vm.Runs);
        vm.RunsTable.Columns.Select(static column => column.Header).Should().ContainInOrder(
            "Started",
            "Strategy",
            "Mode",
            "Status",
            "Equity",
            "Net P&L",
            "Fills",
            "Run Id");
        vm.RunsTable.Columns[0].StringFormat.Should().Be("{0:g}");
        vm.RunsTable.Columns[4].StringFormat.Should().Be("{0:C2}");
        vm.RunsTable.Columns[5].StringFormat.Should().Be("{0:C2}");
    }

    // ── Filter / search tests ─────────────────────────────────────────────

    [Fact]
    public async Task RefreshAsync_WithNoRuns_ShouldShowEmptyStatusMessage()
    {
        var vm = CreateEmpty();

        await vm.RefreshAsync();

        vm.Runs.Should().BeEmpty();
        vm.StatusText.Should().Contain("No recorded strategy runs");
        vm.IsEmptyStateVisible.Should().BeTrue();
        vm.HasFilterRecoveryAction.Should().BeFalse();
        vm.EmptyStateTitle.Should().Be("No strategy runs recorded yet");
        vm.RunScopeText.Should().Be("No recorded runs");
    }

    [Fact]
    public async Task RefreshAsync_WithRuns_ShouldShowCountInStatusText()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Alpha Strategy"));
        await store.RecordRunAsync(MakeEntry("Beta Strategy"));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();

        vm.Runs.Should().HaveCount(2);
        vm.StatusText.Should().Contain("2 strategy runs");
    }

    [Fact]
    public async Task ApplyFilters_WithModeFilter_ShouldOnlyShowMatchingRuns()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Buy Hold", RunType.Backtest));
        await store.RecordRunAsync(MakeEntry("Paper Run", RunType.Paper));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();
        vm.SelectedModeFilter = "Backtest";

        vm.Runs.Should().ContainSingle(r => r.StrategyName == "Buy Hold");
        vm.Runs.Should().NotContain(r => r.StrategyName == "Paper Run");
    }

    [Fact]
    public async Task ApplyFilters_WithSearchText_ShouldFilterByStrategyName()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Momentum Strategy"));
        await store.RecordRunAsync(MakeEntry("Mean Reversion"));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();
        vm.SearchText = "Momentum";

        vm.Runs.Should().ContainSingle(r => r.StrategyName == "Momentum Strategy");
        vm.Runs.Should().NotContain(r => r.StrategyName == "Mean Reversion");
    }

    [Fact]
    public async Task ApplyFilters_WhenSearchCleared_ShouldShowAllRuns()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Alpha"));
        await store.RecordRunAsync(MakeEntry("Beta"));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();
        vm.SearchText = "Alpha";
        vm.Runs.Should().HaveCount(1);

        vm.SearchText = string.Empty;
        vm.Runs.Should().HaveCount(2);
    }

    [Fact]
    public async Task ApplyFilters_NoMatchOnModeFilter_ShouldShowFilteredStatusMessage()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Backtest Only", RunType.Backtest));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();
        vm.SelectedModeFilter = "Live";

        vm.Runs.Should().BeEmpty();
        vm.StatusText.Should().Contain("No strategy runs match");
        vm.IsEmptyStateVisible.Should().BeTrue();
        vm.HasFilterRecoveryAction.Should().BeTrue();
        vm.EmptyStateTitle.Should().Be("No strategy runs match the current filters");
        vm.EmptyStateDetail.Should().Contain("Reset filters");
        vm.RunScopeText.Should().Be("0 visible of 1 recorded run");
        vm.CanChooseComparisonRun.Should().BeFalse();
        vm.ComparisonGuidanceText.Should().Be("Reset filters to choose comparison runs from the recorded library.");
    }

    [Fact]
    public async Task ClearRunFiltersCommand_RestoresRecordedRunsWhenFiltersHideRows()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Momentum Strategy", RunType.Backtest));
        await store.RecordRunAsync(MakeEntry("Mean Reversion", RunType.Paper));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();

        vm.SearchText = "no-match";

        vm.Runs.Should().BeEmpty();
        vm.HasActiveFilters.Should().BeTrue();
        vm.HasFilterRecoveryAction.Should().BeTrue();
        vm.ClearRunFiltersCommand.CanExecute(null).Should().BeTrue();
        vm.RunScopeText.Should().Be("0 visible of 2 recorded runs");

        vm.ClearRunFiltersCommand.Execute(null);

        vm.SearchText.Should().BeEmpty();
        vm.SelectedModeFilter.Should().Be("All");
        vm.Runs.Should().HaveCount(2);
        vm.IsEmptyStateVisible.Should().BeFalse();
        vm.HasActiveFilters.Should().BeFalse();
        vm.HasFilterRecoveryAction.Should().BeFalse();
        vm.ClearRunFiltersCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task RefreshAsync_WithStrategyNavigationContext_FiltersRunsToRequestedStrategy()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(StrategyRunEntry.Start("alpha-strategy", "Alpha Strategy", RunType.Backtest));
        await store.RecordRunAsync(StrategyRunEntry.Start("beta-strategy", "Beta Strategy", RunType.Backtest));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance)
        {
            Parameter = new StrategyRunsNavigationContext(StrategyId: "alpha-strategy")
        };

        await vm.RefreshAsync();

        vm.Runs.Should().ContainSingle();
        vm.Runs[0].StrategyId.Should().Be("alpha-strategy");
    }

    [Fact]
    public async Task RefreshAsync_WithRunNavigationContext_PreselectsPrimaryAndComparisonRuns()
    {
        var store = new StrategyRunStore();
        var primary = StrategyRunEntry.Start("alpha-strategy", "Alpha Strategy", RunType.Backtest, "run-alpha-1");
        var comparison = StrategyRunEntry.Start("alpha-strategy", "Alpha Strategy", RunType.Backtest, "run-alpha-2");
        await store.RecordRunAsync(primary);
        await store.RecordRunAsync(comparison);

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance)
        {
            Parameter = new StrategyRunsNavigationContext(
                StrategyId: "alpha-strategy",
                PrimaryRunId: primary.RunId,
                ComparisonRunId: comparison.RunId)
        };

        await vm.RefreshAsync();

        vm.SelectedRun?.RunId.Should().Be(primary.RunId);
        vm.ComparisonRun?.RunId.Should().Be(comparison.RunId);
    }

    // ── CanExecute / selection tests ──────────────────────────────────────

    [Fact]
    public void CanOpenSelectedRun_WhenSelectedRunIsNull_ShouldBeFalse()
    {
        var vm = CreateEmpty();

        vm.SelectedRun = null;

        vm.CanOpenSelectedRun.Should().BeFalse();
        vm.OpenDetailCommand.CanExecute(null).Should().BeFalse();
        vm.OpenPortfolioCommand.CanExecute(null).Should().BeFalse();
        vm.OpenLedgerCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task CanOpenSelectedRun_WhenRunIsSelected_ShouldBeTrue()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("My Strategy"));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();

        vm.SelectedRun.Should().NotBeNull();
        vm.CanOpenSelectedRun.Should().BeTrue();
        vm.OpenDetailCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void CanOpenSelectedRun_WhenSingleRunSelected_CommandsReflectCanExecute()
    {
        var vm = CreateEmpty();
        var summary = new Meridian.Contracts.Workstation.StrategyRunSummary(
            RunId: "test-run-1",
            StrategyId: "strat-1",
            StrategyName: "Test Strat",
            Mode: StrategyRunMode.Backtest,
            Engine: StrategyRunEngine.MeridianNative,
            Status: StrategyRunStatus.Completed,
            StartedAt: DateTimeOffset.UtcNow.AddHours(-1),
            CompletedAt: DateTimeOffset.UtcNow,
            DatasetReference: null,
            FeedReference: null,
            PortfolioId: null,
            LedgerReference: null,
            NetPnl: null,
            TotalReturn: null,
            FinalEquity: null,
            FillCount: 0,
            LastUpdatedAt: DateTimeOffset.UtcNow);

        vm.SelectedRun = summary;

        vm.CanOpenSelectedRun.Should().BeTrue();
        vm.OpenDetailCommand.CanExecute(null).Should().BeTrue();
        vm.OpenPortfolioCommand.CanExecute(null).Should().BeTrue();
        vm.OpenLedgerCommand.CanExecute(null).Should().BeTrue();
    }

    [Theory]
    [InlineData(StrategyRunReproducibility.Sealed, "Sealed market data")]
    [InlineData(StrategyRunReproducibility.Mutable, "not reproducible by construction")]
    [InlineData(null, null)]
    public void SelectionContextText_StatesWhetherTheMarketDataWasSealed(string? reproducibility, string? expected)
    {
        var vm = CreateEmpty();

        vm.SelectedRun = MakeSummary("run-a", "Momentum", StrategyRunMode.Backtest, DateTimeOffset.UtcNow) with
        {
            Reproducibility = reproducibility
        };

        if (expected is null)
            vm.SelectionContextText.Should().NotContain("market data");
        else
            vm.SelectionContextText.Should().Contain(expected);
    }

    // ── Comparison flow tests ─────────────────────────────────────────────

    [Fact]
    public void CanCompareRuns_WhenBothRunsSetToDistinctIds_ShouldBeTrue()
    {
        var vm = CreateEmpty();
        var now = DateTimeOffset.UtcNow;

        vm.SelectedRun = MakeSummary("run-a", "Momentum", StrategyRunMode.Backtest, now.AddHours(-2));
        vm.ComparisonRun = MakeSummary("run-b", "Momentum", StrategyRunMode.Paper, now.AddHours(-1));

        vm.CanCompareRuns.Should().BeTrue();
        vm.CompareRunsCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void CanCompareRuns_WhenBothRunsAreSameId_ShouldBeFalse()
    {
        var vm = CreateEmpty();
        var now = DateTimeOffset.UtcNow;
        var summary = MakeSummary("run-same", "Strategy", StrategyRunMode.Backtest, now);

        vm.SelectedRun = summary;
        vm.ComparisonRun = summary;

        vm.CanCompareRuns.Should().BeFalse();
    }

    [Fact]
    public void CanCompareRuns_WhenComparisonRunIsNull_ShouldBeFalse()
    {
        var vm = CreateEmpty();
        vm.SelectedRun = MakeSummary("run-a", "Strategy", StrategyRunMode.Backtest, DateTimeOffset.UtcNow);
        vm.ComparisonRun = null;

        vm.CanCompareRuns.Should().BeFalse();
    }

    [Fact]
    public async Task ComparisonGuidance_WithSingleVisibleRun_ShouldDisableComparisonPicker()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Solo Strategy"));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();

        vm.Runs.Should().ContainSingle();
        vm.SelectedRun.Should().NotBeNull();
        vm.CanChooseComparisonRun.Should().BeFalse();
        vm.ComparisonGuidanceText.Should().Be(
            "Only one visible run is available. Adjust filters or record another run before comparing.");
    }

    [Fact]
    public async Task ComparisonGuidance_WithTwoVisibleRuns_ShouldPromptForSecondRun()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Alpha Strategy"));
        await store.RecordRunAsync(MakeEntry("Beta Strategy", RunType.Paper));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();

        vm.Runs.Should().HaveCount(2);
        vm.CanChooseComparisonRun.Should().BeTrue();
        vm.ComparisonRun.Should().BeNull();
        vm.ComparisonGuidanceText.Should().Be($"Choose a second run to compare with {vm.SelectedRun!.StrategyName}.");
    }

    [Fact]
    public async Task ComparisonGuidance_WhenComparisonRunMatchesPrimary_ShouldRequestDifferentRun()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Alpha Strategy"));
        await store.RecordRunAsync(MakeEntry("Beta Strategy", RunType.Paper));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();

        vm.ComparisonRun = vm.SelectedRun;

        vm.CanCompareRuns.Should().BeFalse();
        vm.CanChooseComparisonRun.Should().BeTrue();
        vm.ComparisonGuidanceText.Should().Be("Choose a different run than the selected primary run.");
    }

    [Fact]
    public async Task ComparisonGuidance_WhenDistinctComparisonRunSelected_ShouldExposeReadyState()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Alpha Strategy"));
        await store.RecordRunAsync(MakeEntry("Beta Strategy", RunType.Paper));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();

        vm.ComparisonRun = vm.Runs.First(run => !string.Equals(run.RunId, vm.SelectedRun!.RunId, StringComparison.Ordinal));

        vm.CanCompareRuns.Should().BeTrue();
        vm.CanChooseComparisonRun.Should().BeTrue();
        vm.ComparisonGuidanceText.Should().Be(
            $"Ready to compare {vm.SelectedRun!.StrategyName} against {vm.ComparisonRun!.StrategyName}.");
        vm.SelectionText.Should().Be("Beta Strategy vs Alpha Strategy");
        vm.ComparisonHeaderAText.Should().Be("Beta Strategy (Paper)");
        vm.ComparisonHeaderBText.Should().Be("Alpha Strategy (Backtest)");
        vm.ComparisonPanelDetail.Should().Contain("Beta Strategy (Paper)");
    }

    [Fact]
    public async Task ComparisonRows_WhenRecoveryTimeWasNotKept_ShouldShowADashNotZeroDays()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Alpha Strategy"));
        await store.RecordRunAsync(MakeEntry("Beta Strategy"));
        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);
        await vm.RefreshAsync();
        vm.ComparisonRun = vm.Runs.First(run => !string.Equals(run.RunId, vm.SelectedRun!.RunId, StringComparison.Ordinal));

        await vm.CompareRunsCommand.ExecuteAsync(null);

        vm.ComparisonRows.Should().ContainSingle(row => row.Label == "DD Recovery")
            .Which.Should().Be(new ComparisonRow("DD Recovery", "—", "—"));
    }

    [Fact]
    public void ComparisonRows_WhenNoComparisonResult_ShouldBeEmpty()
    {
        var vm = CreateEmpty();

        vm.ComparisonRows.Should().BeEmpty();
    }

    [Fact]
    public void IsComparisonVisible_WhenNoResult_ShouldBeFalse()
    {
        var vm = CreateEmpty();

        vm.IsComparisonVisible.Should().BeFalse();
    }

    [Fact]
    public async Task ClearComparisonCommand_ResetsComparisonState()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(MakeEntry("Alpha Strategy"));
        await store.RecordRunAsync(MakeEntry("Beta Strategy"));

        var runService = new StrategyRunWorkspaceService(store, new PortfolioReadService(), new LedgerReadService());
        var vm = new StrategyRunBrowserViewModel(runService, NavigationService.Instance, WorkspaceService.Instance);

        await vm.RefreshAsync();

        vm.SelectedRun = vm.Runs.FirstOrDefault();
        vm.ComparisonRun = vm.Runs.LastOrDefault();

        vm.ClearComparisonCommand.Execute(null);

        vm.ComparisonRun.Should().BeNull();
        vm.IsComparisonVisible.Should().BeFalse();
        vm.ComparisonRows.Should().BeEmpty();
        vm.ComparisonPlaceholderText.Should().Be($"Choose a second run to compare with {vm.SelectedRun!.StrategyName}.");
    }

    [Fact]
    public void StrategyRunsPageSource_BindsFilterRecoveryEmptyState()
    {
        var xaml = File.ReadAllText(GetRepositoryFilePath(@"src\Meridian.Wpf\Views\StrategyRunsPage.xaml"));

        xaml.Should().Contain("StrategyRunsSearchBox");
        xaml.Should().Contain("StrategyRunsModeFilter");
        xaml.Should().Contain("StrategyRunsScopeText");
        xaml.Should().Contain("workstation:DenseDataGridControl");
        xaml.Should().Contain("{Binding RunsTable}");
        xaml.Should().Contain("GridAutomationId=\"StrategyRunsGrid\"");
        xaml.Should().Contain("EmptyAutomationId=\"StrategyRunsSharedEmptyState\"");
        xaml.Should().Contain("{Binding RunScopeText}");
        xaml.Should().Contain("StrategyRunsEmptyStatePanel");
        xaml.Should().Contain("{Binding EmptyStateTitle}");
        xaml.Should().Contain("{Binding EmptyStateDetail}");
        xaml.Should().Contain("StrategyRunsEmptyStateResetFiltersButton");
        xaml.Should().Contain("{Binding ClearRunFiltersCommand}");
        xaml.Should().Contain("{Binding HasFilterRecoveryAction");
        xaml.Should().Contain("StrategyRunsComparisonPickerPanel");
        xaml.Should().Contain("StrategyRunsComparisonPicker");
        xaml.Should().Contain("StrategyRunsComparisonGuidanceText");
        xaml.Should().Contain("StrategyRunsActionStrip");
        xaml.Should().NotContain("StrategyRunsRefreshButton", "the shell Refresh reloads the run browser in place");
        xaml.Should().Contain("StrategyRunsOpenDetailButton");
        xaml.Should().Contain("StrategyRunsSelectionPanel");
        xaml.Should().Contain("StrategyRunsSelectionInspector");
        xaml.Should().Contain("StrategyRunsSelectionContextText");
        xaml.Should().Contain("StrategyRunsSelectionPerformanceText");
        xaml.Should().Contain("StrategyRunsSelectionEvidenceText");
        xaml.Should().Contain("StrategyRunsInspectorTabs");
        xaml.Should().Contain("StrategyRunsOverviewTab");
        xaml.Should().Contain("StrategyRunsEvidenceTab");
        xaml.Should().Contain("StrategyRunsCompareTab");
        xaml.Should().Contain("StrategyRunsArtifactsTab");
        xaml.Should().Contain("StrategyRunsArtifactsDetailText");
        xaml.Should().Contain("StrategyRunsComparisonPanelDetail");
        xaml.Should().Contain("StrategyRunsComparisonPlaceholderText");
        xaml.Should().Contain("{Binding SelectionText}");
        xaml.Should().Contain("{Binding SelectionDetail}");
        xaml.Should().Contain("{Binding SelectedRunPerformanceText}");
        xaml.Should().Contain("{Binding SelectedRunEvidenceText}");
        xaml.Should().Contain("{Binding ComparisonHeaderAText}");
        xaml.Should().Contain("{Binding ComparisonHeaderBText}");
        xaml.Should().Contain("{Binding CanChooseComparisonRun}");
        xaml.Should().Contain("{Binding ComparisonGuidanceText}");
        xaml.Should().Contain("ToolTipService.ShowOnDisabled=\"True\"");
        xaml.Should().NotContain("EmbeddedShellHeroCardStyle");
        xaml.Should().Contain("{DynamicResource CardStyle}");
        xaml.Should().Contain("{DynamicResource SecondaryButtonStyle}");
    }

    private static StrategyRunSummary MakeSummary(
        string runId,
        string strategyName,
        StrategyRunMode mode,
        DateTimeOffset startedAt)
        => new StrategyRunSummary(
            RunId: runId,
            StrategyId: strategyName.ToLowerInvariant().Replace(" ", "-"),
            StrategyName: strategyName,
            Mode: mode,
            Engine: StrategyRunEngine.MeridianNative,
            Status: StrategyRunStatus.Completed,
            StartedAt: startedAt,
            CompletedAt: startedAt.AddHours(1),
            DatasetReference: null,
            FeedReference: null,
            PortfolioId: null,
            LedgerReference: null,
            NetPnl: null,
            TotalReturn: null,
            FinalEquity: null,
            FillCount: 0,
            LastUpdatedAt: startedAt.AddHours(1));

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
}
