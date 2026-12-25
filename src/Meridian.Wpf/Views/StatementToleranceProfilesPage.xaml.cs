using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Desktop Settings → Statement tolerance profiles: a read-only view of the shared tolerance profile
/// catalog the browser Settings screen edits.
/// </summary>
public partial class StatementToleranceProfilesPage : Page
{
    private readonly StatementToleranceProfilesViewModel _viewModel;

    public StatementToleranceProfilesPage()
    {
        InitializeComponent();
        _viewModel = new StatementToleranceProfilesViewModel(new StatementToleranceProfilesApiClient(ApiClientService.Instance));
        DataContext = _viewModel;
    }

    private async void OnPageLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            Loaded -= OnPageLoaded;
            await _viewModel.InitializeAsync();
        }
        catch (System.OperationCanceledException)
        {
            // Navigation cancelled the in-flight load before it completed; benign during teardown.
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Page load cancelled during navigation.",
                ("page", GetType().Name));
        }
        catch (System.Exception ex)
        {
            global::Meridian.Wpf.Services.LoggingService.Instance.LogError("Statement tolerance profiles page failed to load.", ex);
        }
    }
}
