using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using AvalonDock.Layout;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Shows a workspace's layout in AvalonDock and reports back what the user drags, splits, resizes or
/// closes. The view model's document stays the only record of the layout.
/// </summary>
public partial class PanelWorkspaceDockHost : UserControl
{
    private readonly Dictionary<ILayoutElement, string> _paneIds = [];
    private PanelWorkspaceViewModel? _viewModel;
    private string? _shown;
    private bool _applying;

    /// <summary>
    /// Set once the user presses the mouse here. Without it, a rearrangement is AvalonDock tidying its
    /// own tree, which must not mark the workspace as changed.
    /// </summary>
    private bool _userArranged;
    private bool _captureQueued;

    public PanelWorkspaceDockHost()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as PanelWorkspaceViewModel);
        PreviewMouseDown += (_, _) => _userArranged = true;
        AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => QueueCapture()), handledEventsToo: true);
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
            var layout = _viewModel.VisibleLayout;
            var key = PanelDockLayout.Key(layout, withActive: false);
            // A document that was reopened holds new panel view models, so the panels are compared too.
            var documents = DockManager.Layout.Descendents().OfType<LayoutDocument>().ToArray();
            var current = documents.All(document => _viewModel.Panels.TryGetValue(document.ContentId ?? string.Empty, out var panel) && ReferenceEquals(document.Content, panel));
            if (key != _shown || !current)
                Rebuild(layout, key);
            else
                Update(documents, layout);
        }
        finally
        {
            _applying = false;
        }
    }

    private void Rebuild(PanelLayoutNode? layout, string key)
    {
        DockManager.Layout.Updated -= OnLayoutUpdated;
        _shown = key;
        _userArranged = false;
        DockManager.Layout = PanelDockLayout.Build(layout, CreateDocument, _paneIds);
        DockManager.Layout.Updated += OnLayoutUpdated;
    }

    private void Update(IEnumerable<LayoutDocument> documents, PanelLayoutNode? layout)
    {
        var active = Meridian.Ui.Services.Services.PanelWorkspaces.PanelWorkspaceEditor.ListTabs(layout).Select(static tabs => tabs.ActivePanelId).ToHashSet(StringComparer.Ordinal);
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

    private void OnLayoutUpdated(object? sender, EventArgs e) => QueueCapture();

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
        if (_viewModel?.Document is not { MaximizedPanelId: null, Layout: { } before } || _applying)
            return;
        var arrangement = PanelDockLayout.Capture(DockManager.Layout.RootPanel, _paneIds, before);
        if (arrangement is null || PanelDockLayout.Key(arrangement, withActive: true) == PanelDockLayout.Key(before, withActive: true))
            return;
        _applying = true;
        try
        {
            _viewModel.ApplyArrangement(arrangement);
            // What is on screen is now what the document says, including panels left floating.
            _shown = PanelDockLayout.Key(_viewModel.VisibleLayout, withActive: false);
        }
        finally
        {
            _applying = false;
        }
    }
}
