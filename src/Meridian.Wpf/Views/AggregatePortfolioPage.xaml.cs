using System.Windows;
using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Code-behind for <see cref="AggregatePortfolioPage"/>.
/// Thin code-behind — all state lives in <see cref="AggregatePortfolioViewModel"/>.
/// </summary>
public partial class AggregatePortfolioPage : Page
{
    private readonly DesktopAuthenticationSession? _authenticationSession;
    private AggregatePortfolioViewModel? _viewModel;

    public AggregatePortfolioPage() : this(null) { }

    public AggregatePortfolioPage(DesktopAuthenticationSession? authenticationSession)
    {
        _authenticationSession = authenticationSession;
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            return;

        _viewModel = new AggregatePortfolioViewModel(ApiClientService.Instance, _authenticationSession);
        DataContext = _viewModel;
        _ = _viewModel.InitializeAsync();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel?.Dispose();
        _viewModel = null;
        DataContext = null;
    }
}
