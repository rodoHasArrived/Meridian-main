using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Desktop Strategy → Workspaces: linked, dockable panels over the same registry, saved document and
/// context rules as the browser workstation.
/// </summary>
public partial class PanelWorkspacePage : Page
{
    /// <summary>One store for the file. A page kept in the navigation history must not write back an older copy.</summary>
    private static readonly Lazy<PanelWorkspaceStore> Store = new(static () => new(new PanelWorkspaceHostClient(ApiClientService.Instance)));

    private readonly PanelWorkspaceViewModel _viewModel;

    public PanelWorkspacePage()
        : this(new PanelWorkspaceViewModel(
            Store.Value,
            new PanelContentLoader(ApiClientService.Instance),
            ResolveShellAccountId,
            static (pageTag, parameter) => global::Meridian.Wpf.Services.NavigationService.Instance.NavigateTo(pageTag, parameter),
            CommandPaletteService.Instance))
    {
    }

    internal PanelWorkspacePage(PanelWorkspaceViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.TaskOpened += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusTask);
    }

    private static string? ResolveShellAccountId()
    {
        try
        {
            var context = App.Services?.GetService(typeof(WorkstationOperatingContextService)) as WorkstationOperatingContextService;
            return WorkstationOperatingContextScopeResolver.ResolveFundAccountIdString(context?.CurrentContext);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _viewModel.OnActivated();
            // Also on return: another Workspaces page may have saved since.
            await _viewModel.InitializeAsync();
        }
        catch (OperationCanceledException)
        {
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug("Page load cancelled during navigation.", ("page", GetType().Name));
        }
        catch (Exception ex)
        {
            global::Meridian.Wpf.Services.LoggingService.Instance.LogError("Workspaces page failed to load.", ex);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnDeactivated();

    private void OnPagePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || !_viewModel.IsOpen)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_viewModel.IsTaskOpen)
        {
            if (key != Key.Escape || OpenDropDown())
                return;
            _viewModel.CancelTaskCommand.Execute(null);
            e.Handled = true;
        }
        else if (key == Key.F6 && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            _viewModel.MoveFocus(backwards: Keyboard.Modifiers == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (key == Key.M && Keyboard.Modifiers == (ModifierKeys.Alt | ModifierKeys.Shift) && _viewModel.FocusedPanelId is { } panelId)
        {
            _viewModel.ToggleMaximized(panelId);
            e.Handled = true;
        }
        else if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = _viewModel.Restore();
        }
    }

    /// <summary>Escape closes an open list or calendar before it closes the task around it.</summary>
    private bool OpenDropDown() => ContextDimension.IsDropDownOpen || ContextTarget.IsDropDownOpen || PanelLink.IsDropDownOpen
        || DateFromPicker.IsDropDownOpen || DateToPicker.IsDropDownOpen;

    private void FocusTask()
    {
        Control target = _viewModel.CurrentTask switch
        {
            PanelWorkspaceTask.AddPanel => PanelSearch,
            PanelWorkspaceTask.Name => WorkspaceNameBox,
            _ => ContextDimension
        };
        target.Focus();
        if (target is TextBox text)
            text.SelectAll();
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        MoreMenu.PlacementTarget = MoreButton;
        MoreMenu.DataContext = _viewModel;
        MoreMenu.IsOpen = true;
    }
}
