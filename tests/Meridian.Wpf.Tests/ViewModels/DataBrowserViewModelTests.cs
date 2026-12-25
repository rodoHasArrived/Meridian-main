using System.Threading;
using System.Threading.Tasks;
using Meridian.Ui.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class DataBrowserViewModelTests
{
    [Fact]
    public void BuildCsv_QuotesSpecialCharactersAndUsesInvariantNumbers()
    {
        // Unescaped fields let a source with a comma or quote shift every later column, and a
        // culture with a comma decimal or group separator would split a number across two columns.
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            var csv = DataBrowserViewModel.BuildCsv(
            [
                new DataBrowserRecord(new("BRK.B", "Trade", "Source, \"A\"", new DateOnly(2026, 11, 9), "jsonl", 4096, 1200)),
                new DataBrowserRecord(new("SPY", "Quote", "polygon", null, "parquet", null, null)),
            ]);

            var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            lines.Should().HaveCount(3);
            lines[1].Should().Be("2026-11-09,BRK.B,Trade,\"Source, \"\"A\"\"\",jsonl,1200,4096");
            lines[2].Should().Be(",SPY,Quote,polygon,parquet,,", "an unknown value is not zero");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Files_ComeOnlyFromTheHost_AndMissingFactsStayMissing()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = new DataBrowserViewModel(new StubCatalog(new([], false, null)), _ => { });

            viewModel.RefreshResults();
            viewModel.PagedRecords.Should().BeEmpty("nothing is shown before the host answers");
            viewModel.FilteredCountText.Should().Be("Not loaded");

            viewModel.LoadAsync().GetAwaiter().GetResult();
            viewModel.PagedRecords.Should().BeEmpty();
            viewModel.FilteredCountText.Should().Be("0 files");
            viewModel.EmptyStateTitle.Should().Be("No stored files yet");

            var uncounted = Loaded().PagedRecords.Single(record => record.Symbol == "IWM");
            uncounted.EventCountText.Should().Be("Not counted");
            uncounted.DateText.Should().Be("Unknown");
        });
    }

    [Fact]
    public void FailedRead_ClearsTheEarlierList_AndGivesTheReason()
    {
        WpfTestThread.Run(() =>
        {
            var catalog = new StubCatalog(new(Files, true, null));
            var viewModel = new DataBrowserViewModel(catalog, _ => { });
            viewModel.LoadAsync().GetAwaiter().GetResult();
            viewModel.HasRows.Should().BeTrue();
            viewModel.TruncationText.Should().Contain("files only");

            catalog.Result = StoredFileCatalogResult.Failed("The data query workbench is disabled.");
            viewModel.LoadAsync().GetAwaiter().GetResult();

            viewModel.HasRows.Should().BeFalse();
            viewModel.TruncationText.Should().BeEmpty();
            viewModel.FilteredCountText.Should().Be("Not loaded");
            viewModel.EmptyStateTitle.Should().Be("Stored files could not be loaded");
            viewModel.EmptyStateDetail.Should().StartWith("The data query workbench is disabled.");
        });
    }

    [Fact]
    public void UnknownCounts_SortLastInBothDirections()
    {
        WpfTestThread.Run(() =>
        {
            foreach (var sort in new[] { "EventsAsc", "EventsDesc", "TimestampAsc", "TimestampDesc" })
            {
                var viewModel = Loaded();
                viewModel.SortField = sort;
                viewModel.RefreshResults();
                viewModel.PagedRecords[^1].Symbol.Should().Be("IWM", sort);
            }
        });
    }

    [Fact]
    public void SearchMiss_ShowsRecoveryStateAndResetRestoresRows()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = Loaded();

            viewModel.RefreshResults();
            viewModel.PagedRecords.Should().NotBeEmpty();
            viewModel.HasRows.Should().BeTrue();
            viewModel.HasActiveFilters.Should().BeFalse();
            viewModel.ResetFiltersCommand.CanExecute(null).Should().BeFalse();

            viewModel.SymbolFilter = "NOT_A_SYMBOL";

            viewModel.PagedRecords.Should().BeEmpty();
            viewModel.FilteredCountText.Should().Be("0 files");
            viewModel.HasRows.Should().BeFalse();
            viewModel.HasActiveFilters.Should().BeTrue();
            viewModel.HasFilterRecoveryAction.Should().BeTrue();
            viewModel.EmptyStateTitle.Should().Be("No files match the current filters");
            viewModel.EmptyStateDetail.Should().Contain("Reset filters");
            viewModel.ResetFiltersCommand.CanExecute(null).Should().BeTrue();

            viewModel.ResetFiltersCommand.Execute(null);

            viewModel.SymbolFilter.Should().BeEmpty();
            viewModel.SelectedDataType.Should().Be("All");
            viewModel.SelectedSource.Should().Be("All");
            viewModel.PagedRecords.Should().NotBeEmpty();
            viewModel.HasRows.Should().BeTrue();
            viewModel.HasActiveFilters.Should().BeFalse();
            viewModel.HasFilterRecoveryAction.Should().BeFalse();
            viewModel.ResetFiltersCommand.CanExecute(null).Should().BeFalse();
        });
    }

    [Fact]
    public void FilterInputs_RefreshResultsAndUpdateActiveFilterCount()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = Loaded();

            viewModel.RefreshResults();
            viewModel.PagedRecords.Should().NotBeEmpty();

            viewModel.SelectedDataType = "Trade";

            viewModel.ActiveFilterCount.Should().Be(1);
            viewModel.PagedRecords.Should().NotBeEmpty();
            viewModel.PagedRecords.Should().OnlyContain(record => record.DataType == "Trade");

            var retainedSymbol = viewModel.PagedRecords[0].Symbol;
            viewModel.SymbolFilter = retainedSymbol;

            viewModel.ActiveFilterCount.Should().Be(2);
            viewModel.PagedRecords.Should().OnlyContain(record =>
                record.DataType == "Trade" &&
                record.Symbol.Contains(retainedSymbol, StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void TimePeriodSelection_AppliesDateRangeAndResetRestoresAllTime()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = Loaded();
            var expectedFrom = DateTime.Today.AddDays(-1);

            viewModel.RefreshResults();
            viewModel.SelectedTimePeriodKey.Should().Be(DataBrowserTimePeriodOption.AllTimeKey);
            viewModel.TimePeriodScopeText.Should().Be("All stored files");
            viewModel.ActiveFilterCount.Should().Be(0);
            viewModel.PagedRecords.Should().NotBeEmpty();

            viewModel.SelectedTimePeriodKey = "1D";

            viewModel.FromDate.Should().Be(expectedFrom);
            viewModel.ToDate.Should().BeNull();
            viewModel.SelectedTimePeriodKey.Should().Be("1D");
            viewModel.TimePeriodScopeText.Should().Be("1 Day");
            viewModel.ActiveFilterCount.Should().Be(1);
            viewModel.PagedRecords.Should().OnlyContain(record => record.Date >= DateOnly.FromDateTime(expectedFrom));
            viewModel.ResetFiltersCommand.CanExecute(null).Should().BeTrue();

            viewModel.ResetFiltersCommand.Execute(null);

            viewModel.SelectedTimePeriodKey.Should().Be(DataBrowserTimePeriodOption.AllTimeKey);
            viewModel.FromDate.Should().BeNull();
            viewModel.ToDate.Should().BeNull();
            viewModel.TimePeriodScopeText.Should().Be("All stored files");
            viewModel.ActiveFilterCount.Should().Be(0);
        });
    }

    [Fact]
    public void ManualDateRange_MarksTimePeriodAsCustom()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = Loaded();
            var fromDate = DateTime.Today.AddDays(-10);
            var toDate = DateTime.Today.AddDays(-2);

            viewModel.FromDate = fromDate;
            viewModel.ToDate = toDate;

            viewModel.SelectedTimePeriodKey.Should().Be(DataBrowserTimePeriodOption.CustomKey);
            viewModel.TimePeriodScopeText.Should().Be($"{fromDate:MMM d} to {toDate:MMM d}");
            viewModel.ActiveFilterCount.Should().Be(1);
        });
    }

    [Fact]
    public void SelectedRecord_ProjectsDetailStateAndCopiesJsonPayload()
    {
        WpfTestThread.Run(() =>
        {
            string? copiedJson = null;
            var viewModel = Loaded(json => copiedJson = json);

            viewModel.RefreshResults();
            viewModel.CopySelectedRecordJsonCommand.CanExecute(null).Should().BeFalse();

            var selected = viewModel.PagedRecords[0];
            viewModel.SelectedRecord = selected;

            viewModel.HasSelectedRecord.Should().BeTrue();
            viewModel.CanCopySelectedRecord.Should().BeTrue();
            viewModel.CopySelectedRecordJsonCommand.CanExecute(null).Should().BeTrue();
            viewModel.SelectedRecordSymbol.Should().Be(selected.Symbol);
            viewModel.SelectedRecordSource.Should().Be(selected.Source);
            viewModel.SelectedRecordDataType.Should().Be(selected.DataType);
            viewModel.SelectedRecordDateText.Should().Be(selected.DateText);
            viewModel.SelectedRecordEventCountText.Should().Be(selected.EventCountText);
            viewModel.SelectedRecordSizeText.Should().Be(selected.SizeText);
            viewModel.SelectedRecordAutomationName.Should().Contain(selected.Symbol);

            var json = viewModel.BuildSelectedRecordJson();
            json.Should().Contain($"\"Symbol\": \"{selected.Symbol}\"");
            json.Should().Contain($"\"Date\": \"{selected.DateText}\"");

            viewModel.CopySelectedRecordJsonCommand.Execute(null);

            copiedJson.Should().Be(json);
        });
    }

    [Fact]
    public void RefreshResults_WhenSelectedRecordLeavesPage_ClearsDetailPanelState()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = Loaded();

            viewModel.RefreshResults();
            viewModel.SelectedRecord = viewModel.PagedRecords[0];
            viewModel.HasSelectedRecord.Should().BeTrue();

            viewModel.SymbolFilter = "NOT_A_SYMBOL";

            viewModel.PagedRecords.Should().BeEmpty();
            viewModel.SelectedRecord.Should().BeNull();
            viewModel.HasSelectedRecord.Should().BeFalse();
            viewModel.CanCopySelectedRecord.Should().BeFalse();
            viewModel.CopySelectedRecordJsonCommand.CanExecute(null).Should().BeFalse();
            viewModel.SelectedRecordSymbol.Should().Be("--");
        });
    }

    [Fact]
    public void DataBrowserPageSource_BindsRecoveryStateAndResetCommand()
    {
        var xaml = File.ReadAllText(GetRepositoryFilePath(@"src\Meridian.Wpf\Views\DataBrowserPage.xaml"));
        var codeBehind = File.ReadAllText(GetRepositoryFilePath(@"src\Meridian.Wpf\Views\DataBrowserPage.xaml.cs"));

        xaml.Should().Contain("DataBrowserSearchBox");
        xaml.Should().Contain("DataBrowserDataTypeCombo");
        xaml.Should().Contain("DataBrowserSourceCombo");
        xaml.Should().Contain("DataBrowserTimePeriodCombo");
        xaml.Should().Contain("ItemsSource=\"{Binding TimePeriods}\"");
        xaml.Should().Contain("SelectedValue=\"{Binding SelectedTimePeriodKey");
        xaml.Should().Contain("{Binding FilteredCountText, Mode=OneWay}");
        xaml.Should().Contain("{Binding TimePeriodScopeText, Mode=OneWay}");
        xaml.Should().Contain("DataBrowserEmptyStatePanel");
        xaml.Should().Contain("DataBrowserResetFiltersButton");
        xaml.Should().Contain("SelectedItem=\"{Binding SelectedRecord, Mode=TwoWay}\"");
        xaml.Should().Contain("DataBrowserDetailPanel");
        xaml.Should().Contain("{Binding HasSelectedRecord, Converter={StaticResource BoolToVisibilityConverter}}");
        xaml.Should().Contain("{Binding SelectedRecordSymbol}");
        xaml.Should().Contain("{Binding SelectedRecordDateText}");
        xaml.Should().Contain("{Binding CopySelectedRecordJsonCommand}");
        xaml.Should().Contain("DataBrowserCopySelectedRecordJsonButton");
        xaml.Should().Contain("{Binding HasRows, Converter={StaticResource BoolToVisibilityConverter}}");
        xaml.Should().Contain("{Binding EmptyStateTitle}");
        xaml.Should().Contain("{Binding EmptyStateDetail}");
        xaml.Should().Contain("{Binding ResetFiltersCommand}");
        xaml.Should().Contain("{Binding HasFilterRecoveryAction");
        xaml.Should().NotContain("Click=\"ResetFilters_Click\"");
        xaml.Should().NotContain("TimePeriodCombo_SelectionChanged");
        xaml.Should().NotContain("SelectionChanged=\"ResultsGrid_SelectionChanged\"");
        xaml.Should().NotContain("Click=\"CopyJson_Click\"");
        codeBehind.IndexOf("_viewModel.RestoreFilters", StringComparison.Ordinal).Should()
            .BeInRange(0, codeBehind.IndexOf("await LoadFilesAsync", StringComparison.Ordinal), "saved filters are restored before the read");
        codeBehind.Should().NotContain("ResetFilters_Click");
        codeBehind.Should().NotContain("DetailPanel.Visibility");
        codeBehind.Should().NotContain("DetailSymbol.Text");
        codeBehind.Should().NotContain("JsonSerializer.Serialize");
    }

    [Fact]
    public void SavedFilters_AreRestoredBeforeTheRead_SoWhatTheOperatorTypesMeanwhileStays()
    {
        WpfTestThread.Run(() =>
        {
            var saved = new Dictionary<string, string?>
            {
                ["SymbolFilter"] = "SPY",
                ["SelectedDataType"] = "Quote",
                ["SelectedSource"] = "gone",
                ["SortField"] = "SymbolAsc",
                ["PageSize"] = "50",
                ["SelectedTimePeriodKey"] = "Custom",
                ["FromDate"] = "2026-01-02"
            };
            var pending = new TaskCompletionSource<StoredFileCatalogResult>();
            var viewModel = new DataBrowserViewModel(new StubCatalog(StoredFileCatalogResult.Failed("unused")) { Pending = pending }, _ => { });

            viewModel.RestoreFilters(saved.GetValueOrDefault);
            var load = viewModel.LoadAsync();

            viewModel.SymbolFilter.Should().Be("SPY");
            viewModel.SortField.Should().Be("SymbolAsc");
            viewModel.PageSize.Should().Be(50);
            viewModel.FromDate.Should().Be(new DateTime(2026, 1, 2));
            viewModel.SelectedTimePeriodKey.Should().Be(DataBrowserTimePeriodOption.CustomKey);

            viewModel.SymbolFilter = "QQQ";
            var left = new Dictionary<string, string?>();
            viewModel.SaveFilters((key, value) => left[key] = value);
            left["SelectedDataType"].Should().Be("Quote", "leaving before the list arrives keeps the saved choice");

            pending.SetResult(new(Files, false, null));
            load.GetAwaiter().GetResult();
            viewModel.RestoreFilters(saved.GetValueOrDefault);

            viewModel.SymbolFilter.Should().Be("QQQ");
            viewModel.SelectedDataType.Should().Be("Quote");
            viewModel.SelectedSource.Should().Be("All", "the list no longer offers the saved source");
            viewModel.PagedRecords.Should().ContainSingle().Which.Symbol.Should().Be("QQQ");
        });
    }

    [Fact]
    public void ResetWhileLoading_AlsoDropsTheSavedChoices()
    {
        WpfTestThread.Run(() =>
        {
            var pending = new TaskCompletionSource<StoredFileCatalogResult>();
            var viewModel = new DataBrowserViewModel(new StubCatalog(StoredFileCatalogResult.Failed("unused")) { Pending = pending }, _ => { });
            viewModel.RestoreFilters(key => key is "SymbolFilter" ? "SPY" : key is "SelectedDataType" ? "Trade" : null);
            var load = viewModel.LoadAsync();

            viewModel.ResetFiltersCommand.Execute(null);
            pending.SetResult(new(Files, false, null));
            load.GetAwaiter().GetResult();

            viewModel.HasActiveFilters.Should().BeFalse();
            viewModel.PagedRecords.Should().HaveCount(3);
        });
    }

    private static readonly StoredFileEntry[] Files =
    [
        new("SPY", "Trade", "alpaca", DateOnly.FromDateTime(DateTime.Today), "jsonl", 2048, 120),
        new("QQQ", "Quote", "polygon", DateOnly.FromDateTime(DateTime.Today.AddDays(-5)), "jsonl", 1024, 60),
        new("IWM", "Quote", "polygon", null, "parquet", null, null)
    ];

    private static DataBrowserViewModel Loaded(Action<string>? copy = null)
    {
        var viewModel = new DataBrowserViewModel(new StubCatalog(new(Files, false, null)), copy ?? (_ => { }));
        viewModel.LoadAsync().GetAwaiter().GetResult();
        return viewModel;
    }

    private sealed class StubCatalog(StoredFileCatalogResult result) : IStoredFileCatalogClient
    {
        public StoredFileCatalogResult Result { get; set; } = result;

        /// <summary>When set, the read stays open until the test completes it.</summary>
        public TaskCompletionSource<StoredFileCatalogResult>? Pending { get; init; }

        public Task<StoredFileCatalogResult> LoadAsync(CancellationToken ct = default) => Pending?.Task ?? Task.FromResult(Result);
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
}
