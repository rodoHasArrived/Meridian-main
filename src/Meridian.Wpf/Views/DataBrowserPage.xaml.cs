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

    public DataBrowserPage()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _pageLifetime?.Cancel();
        _viewModel.SaveFilters((key, value) =>
            WpfServices.WorkspaceService.Instance.UpdatePageFilterState(PageTag, key, value));
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
        => await WpfServices.AsyncHandlerGuard.RunAsync(LoadPageAsync, nameof(OnPageLoaded)).ConfigureAwait(true);

    private async void Refresh_Click(object sender, RoutedEventArgs e)
        => await WpfServices.AsyncHandlerGuard.RunAsync(LoadFilesAsync, nameof(Refresh_Click)).ConfigureAwait(true);

    private async Task LoadPageAsync()
    {
        _pageLifetime?.Dispose();
        _pageLifetime = new CancellationTokenSource();
        // Before the read, so a slow host cannot overwrite what the operator changes meanwhile.
        _viewModel.RestoreFilters(key => WpfServices.WorkspaceService.Instance.GetPageFilterState(PageTag, key));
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
            // The page was left before the host answered.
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
