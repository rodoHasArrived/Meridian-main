using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Desktop Portfolio → Obligations: the shared obligation agenda across loans, bond income,
/// dividends and intercompany deadlines.
/// </summary>
public partial class ObligationAgendaPage : Page
{
    private readonly ObligationAgendaViewModel _viewModel;

    public ObligationAgendaPage()
    {
        InitializeComponent();
        _viewModel = new ObligationAgendaViewModel(ApiClientService.Instance);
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
            global::Meridian.Wpf.Services.LoggingService.Instance.LogError("Obligation agenda page failed to load.", ex);
        }
    }
}
