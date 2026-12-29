using System.Windows;
using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Hosts position review and position-related drilldowns.
/// </summary>
public partial class PositionBlotterPage : Page
{
    private readonly PositionBlotterViewModel _viewModel;

    public PositionBlotterPage()
        : this(TryResolveOperatingContextService())
    {
    }

    public PositionBlotterPage(WorkstationOperatingContextService? operatingContextService)
        : this(new PositionBlotterViewModel(
            ApiClientService.Instance,
            Services.NavigationService.Instance,
            operatingContextService))
    {
    }

    internal PositionBlotterPage(PositionBlotterViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
    }

    private static WorkstationOperatingContextService? TryResolveOperatingContextService()
    {
        try
        {
            return App.Services?.GetService(typeof(WorkstationOperatingContextService)) as WorkstationOperatingContextService;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => PageLoadedCoreAsync(sender, e), nameof(OnPageLoaded)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task PageLoadedCoreAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.ActivateAsync();
        }
        catch (OperationCanceledException)
        {
            // Navigation cancelled the in-flight load before it completed; benign during teardown.
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Page load cancelled during navigation.",
                ("page", GetType().Name));
        }
    }

    private void OnPageIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        _viewModel.SetPageVisible(e.NewValue is true);

    // A docked page also unloads when another tab is selected, and the same page loads again when the
    // operator returns. So this pauses the view model and does not dispose it.
    private void OnPageUnloaded(object sender, RoutedEventArgs e) =>
        _viewModel.Deactivate();
}
