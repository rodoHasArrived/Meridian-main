using System.Windows;
using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Page for advanced analytics including gap analysis, cross-provider comparison,
/// latency histograms, anomaly detection, and detailed quality reports.
/// All state is bound directly to <see cref="AdvancedAnalyticsViewModel"/> via XAML.
/// MVVM compliant: code-behind contains only constructor DI wiring and page-load initialization.
/// </summary>
public partial class AdvancedAnalyticsPage : Page
{
    private readonly AdvancedAnalyticsViewModel _viewModel;

    public AdvancedAnalyticsPage(AdvancedAnalyticsServiceBase analyticsService, DesktopAuthenticationSession? authenticationSession = null)
    {
        InitializeComponent();
        _viewModel = new AdvancedAnalyticsViewModel(analyticsService, authenticationSession);
        DataContext = _viewModel;
        Loaded += AdvancedAnalyticsPage_Loaded;
        Unloaded += (_, _) => _viewModel.StopObservingComparisonService();
    }

    private async void AdvancedAnalyticsPage_Loaded(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => AdvancedAnalyticsPage_LoadedCoreAsync(sender, e), nameof(AdvancedAnalyticsPage_Loaded)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task AdvancedAnalyticsPage_LoadedCoreAsync(object sender, RoutedEventArgs e)
    {
        _viewModel.ObserveComparisonService();
        await _viewModel.InitializeAsync();
    }
}
