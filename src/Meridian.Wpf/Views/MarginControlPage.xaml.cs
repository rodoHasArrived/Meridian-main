using System;
using System.Windows;
using System.Windows.Controls;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Hosts provider-reported margin beside Meridian's diagnostic shadow estimate and end-of-day
/// certification of exact account snapshots, over the same routes as the browser Margin Control Center.
/// </summary>
public partial class MarginControlPage : Page
{
    private readonly MarginControlViewModel _viewModel;

    public MarginControlPage(MarginControlViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _viewModel;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
        => _viewModel.Activate();

    // Deactivate, not Dispose: the shell's Frame can restore this instance from navigation history.
    private void OnPageUnloaded(object sender, RoutedEventArgs e)
        => _viewModel.Deactivate();
}
