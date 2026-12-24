using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Desktop Settings → Investigations: the operator's investigations kept on the host by the browser
/// workstation, with the host's change check for each page. Read-only.
/// </summary>
public partial class InvestigationsPage : Page
{
    private readonly InvestigationsViewModel _viewModel;

    public InvestigationsPage()
    {
        InitializeComponent();
        _viewModel = new InvestigationsViewModel(ApiClientService.Instance);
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
            global::Meridian.Wpf.Services.LoggingService.Instance.LogError("Investigations page failed to load.", ex);
        }
    }
}
