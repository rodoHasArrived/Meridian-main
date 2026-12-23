using System.Windows;
using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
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
    private WorkstationOperatingContextService? _operatingContext;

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

        _operatingContext = TryResolveOperatingContext();
        _viewModel = new AggregatePortfolioViewModel(ApiClientService.Instance, _authenticationSession);
        _viewModel.LossStudy.FundAccountId = WorkstationOperatingContextScopeResolver.ResolveFundAccountIdString(_operatingContext?.CurrentContext);
        if (_operatingContext is not null)
            _operatingContext.ActiveContextChanged += OnActiveContextChanged;
        DataContext = _viewModel;
        _ = _viewModel.InitializeAsync();
    }

    private void OnActiveContextChanged(object? sender, WorkstationOperatingContextChangedEventArgs e)
        => Dispatcher.InvokeAsync(() =>
        {
            if (_viewModel is not null)
                _viewModel.LossStudy.FundAccountId = WorkstationOperatingContextScopeResolver.ResolveFundAccountIdString(_operatingContext?.CurrentContext);
        });

    private static WorkstationOperatingContextService? TryResolveOperatingContext()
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

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (_operatingContext is not null)
            _operatingContext.ActiveContextChanged -= OnActiveContextChanged;
        _operatingContext = null;
        _viewModel?.Dispose();
        _viewModel = null;
        DataContext = null;
    }
}
