using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock.Controls;
using AvalonDock.Layout;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Shows a workspace's layout in AvalonDock and reports back what the user drags, splits, resizes,
/// moves to a window of its own or closes. The view model's document stays the only record of the layout.
/// </summary>
public partial class PanelWorkspaceDockHost : UserControl
{
    private readonly Dictionary<ILayoutElement, string> _paneIds = [];
    private readonly HashSet<LayoutDocumentPaneGroup> _watchedWindows = [];
    private readonly HashSet<LayoutDocumentPaneGroup> _openingWindows = [];
    private PanelWorkspaceViewModel? _viewModel;
    private string? _shown;
    private bool _applying;

    /// <summary>
    /// Set once the user presses the mouse here. Without it, a rearrangement is AvalonDock tidying its
    /// own tree, which must not mark the workspace as changed.
    /// </summary>
    private bool _userArranged;
    private bool _captureQueued;

    /// <summary>
    /// A separate window's content is its own native window, so nothing the mouse does there bubbles to
    /// this control. This is how dragging a splitter in one is seen.
    /// </summary>
    static PanelWorkspaceDockHost()
        => EventManager.RegisterClassHandler(typeof(LayoutGridResizerControl), Thumb.DragCompletedEvent, new DragCompletedEventHandler(static (sender, _) =>
        {
            if (VisualTreeHelper.GetParent((DependencyObject)sender) is ILayoutControl { Model.Root: LayoutRoot { Manager.Parent: PanelWorkspaceDockHost host } })
            {
                host._userArranged = true;
                host.QueueCapture();
            }
        }), handledEventsToo: true);

    public PanelWorkspaceDockHost()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as PanelWorkspaceViewModel);
        PreviewMouseDown += (_, _) => _userArranged = true;
    }

    private void Attach(PanelWorkspaceViewModel? viewModel)
    {
        if (_viewModel is not null)
            _viewModel.ArrangementChanged -= OnArrangementChanged;
        _viewModel = viewModel;
        if (viewModel is null)
            return;
        viewModel.ArrangementChanged += OnArrangementChanged;
        Show();
    }

    private void OnArrangementChanged(object? sender, EventArgs e) => Show();

    private void Show()
    {
        if (_viewModel is null || _applying)
            return;
        _applying = true;
        try
        {
            var arrangement = _viewModel.VisibleArrangement;
            var key = PanelDockLayout.Key(arrangement, withActive: false);
            // A document that was reopened holds new panel view models, so the panels are compared too.
            var documents = DockManager.Layout.Descendents().OfType<LayoutDocument>().ToArray();
            var current = documents.All(document => _viewModel.Panels.TryGetValue(document.ContentId ?? string.Empty, out var panel) && ReferenceEquals(document.Content, panel));
            if (key != _shown || !current)
                Rebuild(arrangement, key);
            else
                Update(documents, arrangement);
        }
        finally
        {
            _applying = false;
        }
    }

    private void Rebuild(PanelArrangement arrangement, string key)
    {
        DockManager.Layout.Updated -= OnLayoutUpdated;
        _shown = key;
        _userArranged = false;
        var layout = PanelDockLayout.Build(arrangement, CreateDocument, _paneIds);
        _watchedWindows.Clear();
        WatchWindows(layout);
        _openingWindows.Clear();
        _openingWindows.UnionWith(_watchedWindows);
        DockManager.Layout = layout;
        DockManager.Layout.Updated += OnLayoutUpdated;
    }

    private void Update(IEnumerable<LayoutDocument> documents, PanelArrangement arrangement)
    {
        var active = arrangement.Tabs.Select(static tabs => tabs.ActivePanelId).ToHashSet(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            document.Title = _viewModel!.Panels[document.ContentId].Title;
            if (active.Contains(document.ContentId) && !document.IsSelected)
                document.IsSelected = true;
        }
    }

    private LayoutDocument CreateDocument(string panelId)
    {
        var panel = _viewModel!.Panels[panelId];
        var document = new LayoutDocument { ContentId = panelId, Title = panel.Title, Content = panel, CanClose = true, CanFloat = true };
        document.Closed += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            // Closing also happens when a layout is replaced; only a panel still in this layout was closed by the user.
            if (_viewModel?.Panels.TryGetValue(panelId, out var current) == true && ReferenceEquals(current, panel)
                && !DockManager.Layout.Descendents().OfType<LayoutDocument>().Any(open => open.ContentId == panelId))
                _viewModel.ClosePanel(panelId);
        });
        return document;
    }

    private void OnActiveContentChanged(object? sender, EventArgs e)
    {
        if (!_applying && DockManager.ActiveContent is PanelWorkspacePanelViewModel panel)
            panel.OnFocused();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        WatchWindows(DockManager.Layout);
        QueueCapture();
    }

    private void WatchWindows(LayoutRoot layout)
    {
        foreach (var window in layout.FloatingWindows.OfType<LayoutDocumentFloatingWindow>())
        {
            if (window.RootPanel is { } group && _watchedWindows.Add(group))
                group.FloatingPropertiesUpdated += OnWindowMoved;
        }
    }

    /// <summary>
    /// The user finished moving, resizing or maximizing a window. The layout itself reports nothing for
    /// that. AvalonDock reports the same while a restored window opens, perhaps moved onto a screen that
    /// is still connected, which is not an edit.
    /// </summary>
    private void OnWindowMoved(object? sender, EventArgs e)
    {
        if (sender is not LayoutDocumentPaneGroup group)
            return;
        if (_openingWindows.Contains(group))
        {
            // Opening is over once everything AvalonDock queued for it, at a higher priority, has run.
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => _openingWindows.Remove(group));
            return;
        }

        if (_applying || !DockManager.FloatingWindows.Any(control => control.IsVisible && (control.Model as LayoutDocumentFloatingWindow)?.RootPanel == group))
            return;
        _userArranged = true;
        QueueCapture();
    }

    /// <summary>For a maximized window, the position and size it returns to: its own Width and Height are the screen's.</summary>
    private (Rect Bounds, bool Maximized)? PlaceOf(LayoutFloatingWindow window)
        => DockManager.FloatingWindows.FirstOrDefault(control => control.Model == window) is LayoutFloatingWindowControl { Width: > 0, Height: > 0 } control
            ? (control.WindowState == WindowState.Normal || control.RestoreBounds.IsEmpty
                ? new Rect(control.Left, control.Top, control.Width, control.Height)
                : control.RestoreBounds, control.IsMaximized)
            : null;

    /// <summary>Waits until AvalonDock has finished the whole change before reading it.</summary>
    private void QueueCapture()
    {
        if (_captureQueued || _applying || !_userArranged)
            return;
        _captureQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _captureQueued = false;
            Capture();
        });
    }

    private void Capture()
    {
        // While the page is out of sight its windows are hidden and cannot be read.
        if (_viewModel?.Document is not { MaximizedPanelId: null, Layout: not null } || _applying || !IsLoaded)
            return;
        var before = _viewModel.VisibleArrangement;
        var arrangement = PanelDockLayout.Capture(DockManager.Layout, _paneIds, before, PlaceOf);
        if ((arrangement.Docked is null && arrangement.Windows.Count == 0) || PanelDockLayout.Key(arrangement, withActive: true) == PanelDockLayout.Key(before, withActive: true))
            return;
        _applying = true;
        try
        {
            _viewModel.ApplyArrangement(arrangement);
            // What is on screen is now what the document says.
            _shown = PanelDockLayout.Key(_viewModel.VisibleArrangement, withActive: false);
        }
        finally
        {
            _applying = false;
        }
    }
}
