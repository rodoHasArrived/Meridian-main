using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>One workspace panel. A moved panel gets a new view, so focus is asked for by the view model.</summary>
public partial class PanelWorkspacePanelView : UserControl
{
    private PanelWorkspacePanelViewModel? _viewModel;

    public PanelWorkspacePanelView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        GotKeyboardFocus += (_, _) => _viewModel?.OnFocused();
        PreviewMouseDown += (_, _) => _viewModel?.OnFocused();
    }

    private void Attach()
    {
        Detach();
        if (!IsLoaded)
            return;
        _viewModel = DataContext as PanelWorkspacePanelViewModel;
        if (_viewModel is null)
            return;
        _viewModel.FocusRequested += OnFocusRequested;
        if (_viewModel.IsFocusPending)
            TakeFocus();
    }

    private void Detach()
    {
        if (_viewModel is not null)
            _viewModel.FocusRequested -= OnFocusRequested;
        _viewModel = null;
    }

    private void OnFocusRequested(object? sender, EventArgs e) => TakeFocus();

    private void TakeFocus() => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
    {
        // Another view of the same panel may already have taken it, or this one may be gone.
        if (_viewModel is not { IsFocusPending: true } || !IsVisible)
            return;
        if (Focus())
            _viewModel?.OnFocusTaken();
    });

    private void OnRowsClicked(object sender, MouseButtonEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element is not null; element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
        {
            if (element is not ListViewItem)
                continue;
            // The grid selects on mouse down, so the row under the pointer is the selected one.
            _viewModel?.Publish();
            return;
        }
    }

    private void OnMenuClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
            return;
        var menu = new ContextMenu { PlacementTarget = MenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var entry in _viewModel.BuildMenu())
        {
            if (entry is null)
            {
                menu.Items.Add(new Separator());
                continue;
            }

            var item = new MenuItem { Header = entry.Label.Replace("_", "__", StringComparison.Ordinal), IsEnabled = entry.Run is not null, ToolTip = entry.Detail };
            ToolTipService.SetShowOnDisabled(item, true);
            if (entry.Detail is not null)
                System.Windows.Automation.AutomationProperties.SetHelpText(item, entry.Detail);
            item.Click += (_, _) => entry.Run?.Invoke();
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }
}
