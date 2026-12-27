using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AvalonDock.Layout;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services.Services.PanelWorkspaces;

namespace Meridian.Wpf.Views;

/// <summary>
/// Converts between the shared panel layout and AvalonDock's layout model, so a workspace is saved in
/// the shared form and never as AvalonDock XML.
/// </summary>
internal static class PanelDockLayout
{
    private const int DefaultWindowWidth = 480;
    private const int DefaultWindowHeight = 360;

    /// <param name="createDocument">Makes the document that shows one panel.</param>
    /// <param name="paneIds">Filled with the shared tab-group id of every pane that is built.</param>
    public static LayoutRoot Build(PanelArrangement arrangement, Func<string, LayoutDocument> createDocument, IDictionary<ILayoutElement, string> paneIds)
    {
        paneIds.Clear();
        var root = new LayoutPanel { Orientation = Orientation.Horizontal };
        root.Children.Add(arrangement.Docked is null ? new LayoutDocumentPane() : BuildNode(arrangement.Docked, createDocument, paneIds));
        var layout = new LayoutRoot { RootPanel = root };
        foreach (var window in arrangement.Windows)
        {
            var content = BuildNode(window.Layout, createDocument, paneIds);
            if (content is not LayoutDocumentPaneGroup group)
            {
                group = new LayoutDocumentPaneGroup();
                group.Children.Add(content);
            }

            // AvalonDock places the window from its outermost group, on a screen that is still connected.
            (group.FloatingLeft, group.FloatingTop, group.FloatingWidth, group.FloatingHeight) = (window.Left, window.Top, window.Width, window.Height);
            group.IsMaximized = window.Maximized;
            layout.FloatingWindows.Add(new LayoutDocumentFloatingWindow { RootPanel = group });
        }

        return layout;
    }

    /// <summary>Reads the arrangement on screen, docked and in separate windows.</summary>
    /// <param name="placeOf">Where a window is now, and whether it is maximized. Null uses what the layout model last recorded.</param>
    public static PanelArrangement Capture(
        LayoutRoot root, IDictionary<ILayoutElement, string> paneIds, PanelArrangement previous, Func<LayoutFloatingWindow, (Rect Bounds, bool Maximized)?>? placeOf = null)
    {
        // A pane made by dragging gets an id no group had before, so a saved id never changes meaning.
        var used = paneIds.Values.Concat(previous.Tabs.Select(static tabs => tabs.Id)).ToHashSet(StringComparer.Ordinal);
        var before = previous.Tabs.ToDictionary(static tabs => tabs.Id, StringComparer.Ordinal);
        var docked = CaptureNode(root.RootPanel, paneIds, used, before);
        var windows = new List<PanelFloatingWindow>();
        foreach (var window in root.FloatingWindows.OfType<LayoutDocumentFloatingWindow>())
        {
            if (window.RootPanel is not { } group || CaptureNode(group, paneIds, used, before) is not { } inside)
                continue;
            var (bounds, maximized) = placeOf?.Invoke(window)
                ?? (new Rect(group.FloatingLeft, group.FloatingTop, group.FloatingWidth, group.FloatingHeight), group.IsMaximized);
            windows.Add(new(Pixels(bounds.Left, 0), Pixels(bounds.Top, 0), Pixels(bounds.Width, DefaultWindowWidth), Pixels(bounds.Height, DefaultWindowHeight), inside, maximized));
        }

        return new(docked, windows);
    }

    /// <summary>Text that is equal when two arrangements look the same.</summary>
    /// <param name="withActive">False to ignore which tab is in front.</param>
    public static string Key(PanelArrangement arrangement, bool withActive)
        => string.Join(';', [Key(arrangement.Docked, withActive), .. arrangement.Windows.Select(window =>
            string.Create(CultureInfo.InvariantCulture, $"{window.Left},{window.Top},{window.Width},{window.Height}{(window.Maximized ? "max" : string.Empty)}{Key(window.Layout, withActive)}"))]);

    /// <summary>Text that is equal when two layouts look the same.</summary>
    /// <param name="withActive">False to ignore which tab is in front.</param>
    public static string Key(PanelLayoutNode? node, bool withActive) => node switch
    {
        PanelTabsNode tabs => $"[{string.Join(',', tabs.PanelIds)}{(withActive ? $"|{tabs.ActivePanelId}" : string.Empty)}]",
        PanelSplitNode split => $"{(split.Horizontal ? 'h' : 'v')}({string.Join(',', split.Children.Select((child, index) => $"{split.Sizes[index].ToString("0.000", CultureInfo.InvariantCulture)}{Key(child, withActive)}"))})",
        _ => string.Empty
    };

    /// <summary>A window that was never sized reports zero or NaN.</summary>
    private static int Pixels(double value, int fallback)
        => double.IsFinite(value) && (value > 0 || fallback == 0)
            ? (int)Math.Clamp(Math.Floor(value + 0.5), fallback == 0 ? -PanelWorkspaceCodec.MaxWindowCoordinate : 1, PanelWorkspaceCodec.MaxWindowCoordinate)
            : fallback;

    private static ILayoutDocumentPane BuildNode(PanelLayoutNode node, Func<string, LayoutDocument> createDocument, IDictionary<ILayoutElement, string> paneIds)
    {
        if (node is PanelSplitNode split)
        {
            var group = new LayoutDocumentPaneGroup { Orientation = split.Horizontal ? Orientation.Horizontal : Orientation.Vertical };
            for (var index = 0; index < split.Children.Count; index++)
            {
                var child = BuildNode(split.Children[index], createDocument, paneIds);
                var share = new GridLength(split.Sizes[index], GridUnitType.Star);
                SetShare(child, share, split.Horizontal);
                group.Children.Add(child);
            }

            return group;
        }

        var tabs = (PanelTabsNode)node;
        var pane = new LayoutDocumentPane();
        foreach (var panelId in tabs.PanelIds)
            pane.Children.Add(createDocument(panelId));
        pane.SelectedContentIndex = Math.Max(0, tabs.PanelIds.ToList().IndexOf(tabs.ActivePanelId));
        paneIds[pane] = tabs.Id;
        return pane;
    }

    private static PanelLayoutNode? CaptureNode(
        ILayoutElement element, IDictionary<ILayoutElement, string> paneIds, HashSet<string> used, IReadOnlyDictionary<string, PanelTabsNode> previous)
    {
        if (element is LayoutDocumentPane pane)
        {
            var panels = pane.Children.Select(static content => content.ContentId).Where(static id => !string.IsNullOrEmpty(id)).ToArray();
            if (panels.Length == 0)
                return null;
            if (!paneIds.TryGetValue(pane, out var id))
            {
                var number = 1;
                while (!used.Add(id = $"tabs-{number}"))
                    number++;
                paneIds[pane] = id;
            }

            var active = pane.SelectedContent?.ContentId;
            return new PanelTabsNode(id, panels, active is not null && panels.Contains(active) ? active : panels[0], previous.TryGetValue(id, out var before) && before.Collapsed);
        }

        if (element is not ILayoutContainer container)
            return null;
        var horizontal = element is not ILayoutOrientableGroup { Orientation: Orientation.Vertical };
        var children = container.Children
            .Select(child => (Node: CaptureNode(child, paneIds, used, previous), Share: ShareOf(child, horizontal)))
            .Where(static child => child.Node is not null).ToArray();
        return children.Length switch
        {
            0 => null,
            1 => children[0].Node,
            _ => new PanelSplitNode(horizontal, PanelWorkspaceCodec.NormalizeSizes([.. children.Select(static child => child.Share)]), [.. children.Select(static child => child.Node!)])
        };
    }

    private static void SetShare(ILayoutDocumentPane element, GridLength share, bool horizontal)
    {
        // AvalonDock keeps its sizing interface internal, so each kind of pane is set by type.
        switch (element, horizontal)
        {
            case (LayoutDocumentPane pane, true):
                pane.DockWidth = share;
                break;
            case (LayoutDocumentPane pane, false):
                pane.DockHeight = share;
                break;
            case (LayoutDocumentPaneGroup group, true):
                group.DockWidth = share;
                break;
            case (LayoutDocumentPaneGroup group, false):
                group.DockHeight = share;
                break;
        }
    }

    private static double ShareOf(ILayoutElement element, bool horizontal)
    {
        var (width, height) = element switch
        {
            LayoutDocumentPane pane => (pane.DockWidth, pane.DockHeight),
            LayoutDocumentPaneGroup group => (group.DockWidth, group.DockHeight),
            LayoutPanel panel => (panel.DockWidth, panel.DockHeight),
            _ => (GridLength.Auto, GridLength.Auto)
        };
        return (horizontal ? width : height) is { IsStar: true, Value: > 0 } share ? share.Value : 1;
    }
}
