using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Meridian.Wpf.ViewModels;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.Views;

/// <summary>
/// Hosts the list of stored market-data files.
/// </summary>
public partial class DataBrowserPage : Page
{
    private const string PageTag = "DataBrowser";
    private readonly DataBrowserViewModel _viewModel = new();
    private CancellationTokenSource? _pageLifetime;
    private bool _filtersRestored;

    public DataBrowserPage()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _pageLifetime?.Cancel();
        // Leaving before the first list arrives must not overwrite the saved filters with defaults.
        if (_filtersRestored)
            SavePageFilterState();
    }

    private void SavePageFilterState()
    {
        var ws = WpfServices.WorkspaceService.Instance;
        ws.UpdatePageFilterState(PageTag, "SymbolFilter", _viewModel.SymbolFilter);
        ws.UpdatePageFilterState(PageTag, "SelectedDataType", _viewModel.SelectedDataType);
        ws.UpdatePageFilterState(PageTag, "SelectedSource", _viewModel.SelectedSource);
        ws.UpdatePageFilterState(PageTag, "SortField", _viewModel.SortField);
        ws.UpdatePageFilterState(PageTag, "PageSize", _viewModel.PageSize.ToString());
        ws.UpdatePageFilterState(PageTag, "SelectedTimePeriodKey", _viewModel.SelectedTimePeriodKey);
        ws.UpdatePageFilterState(PageTag, "FromDate", _viewModel.FromDate?.ToString("yyyy-MM-dd"));
        ws.UpdatePageFilterState(PageTag, "ToDate", _viewModel.ToDate?.ToString("yyyy-MM-dd"));
    }

    private void RestorePageFilterState()
    {
        var ws = WpfServices.WorkspaceService.Instance;

        var symbolFilter = ws.GetPageFilterState(PageTag, "SymbolFilter");
        if (symbolFilter is not null)
            _viewModel.SymbolFilter = symbolFilter;

        // The choices come from the loaded files, so a saved choice that no longer exists is skipped.
        var dataType = ws.GetPageFilterState(PageTag, "SelectedDataType");
        if (dataType is not null && _viewModel.DataTypes.Contains(dataType))
            _viewModel.SelectedDataType = dataType;

        var source = ws.GetPageFilterState(PageTag, "SelectedSource");
        if (source is not null && _viewModel.Sources.Contains(source))
            _viewModel.SelectedSource = source;

        var sortField = ws.GetPageFilterState(PageTag, "SortField");
        if (sortField is not null)
            _viewModel.SortField = sortField;

        if (int.TryParse(ws.GetPageFilterState(PageTag, "PageSize"), out var pageSize) && pageSize > 0)
            _viewModel.PageSize = pageSize;

        var selectedTimePeriodKey = ws.GetPageFilterState(PageTag, "SelectedTimePeriodKey");
        if (!string.IsNullOrWhiteSpace(selectedTimePeriodKey) &&
            !string.Equals(selectedTimePeriodKey, DataBrowserTimePeriodOption.CustomKey, StringComparison.Ordinal))
        {
            _viewModel.SelectedTimePeriodKey = selectedTimePeriodKey;
            return;
        }

        if (DateTime.TryParse(ws.GetPageFilterState(PageTag, "FromDate"), out var fromDate))
            _viewModel.FromDate = fromDate;

        if (DateTime.TryParse(ws.GetPageFilterState(PageTag, "ToDate"), out var toDate))
            _viewModel.ToDate = toDate;

        if (string.Equals(selectedTimePeriodKey, DataBrowserTimePeriodOption.CustomKey, StringComparison.Ordinal))
            _viewModel.SelectedTimePeriodKey = DataBrowserTimePeriodOption.CustomKey;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
        => await WpfServices.AsyncHandlerGuard.RunAsync(LoadPageAsync, nameof(OnPageLoaded)).ConfigureAwait(true);

    private async void Refresh_Click(object sender, RoutedEventArgs e)
        => await WpfServices.AsyncHandlerGuard.RunAsync(LoadFilesAsync, nameof(Refresh_Click)).ConfigureAwait(true);

    private async Task LoadPageAsync()
    {
        _pageLifetime?.Dispose();
        _pageLifetime = new CancellationTokenSource();
        await LoadFilesAsync().ConfigureAwait(true);
    }

    private async Task LoadFilesAsync()
    {
        var ct = _pageLifetime?.Token ?? CancellationToken.None;
        try
        {
            await _viewModel.LoadAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        if (!_filtersRestored && _viewModel.HasLoaded && !ct.IsCancellationRequested)
        {
            _filtersRestored = true;
            RestorePageFilterState();
            _viewModel.RefreshResults();
        }
    }

    private void PreviousPage_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.GoToPreviousPage();
    }

    private void NextPage_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.GoToNextPage();
    }

    private void SortChanged_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SortCombo.SelectedItem is ComboBoxItem item && item.Tag is string sortKey)
        {
            _viewModel.SortField = sortKey;
            _viewModel.RefreshResults();
        }
    }

    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ExportToCsv();
    }
}
