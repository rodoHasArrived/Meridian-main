using System;
using System.Windows;
using System.Windows.Controls;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Hosts working orders with their origin and the read-only pause/stop preview for registered strategies.
/// </summary>
public partial class WorkingOrdersPage : Page
{
    private readonly WorkingOrdersViewModel _viewModel;

    public WorkingOrdersPage(WorkingOrdersViewModel viewModel)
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
