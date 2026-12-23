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
    /// <param name="createDocument">Makes the document that shows one panel.</param>
    /// <param name="paneIds">Filled with the shared tab-group id of every pane that is built.</param>
    public static LayoutRoot Build(PanelLayoutNode? layout, Func<string, LayoutDocument> createDocument, IDictionary<ILayoutElement, string> paneIds)
    {
        paneIds.Clear();
        var root = new LayoutPanel { Orientation = Orientation.Horizontal };
        root.Children.Add(layout is null ? new LayoutDocumentPane() : BuildNode(layout, createDocument, paneIds));
        return new LayoutRoot { RootPanel = root };
    }

    /// <summary>
    /// Reads the arrangement on screen. Panels floating in their own window are not placed; the
    /// caller keeps them in the workspace. Null when nothing is docked.
    /// </summary>
    public static PanelLayoutNode? Capture(ILayoutElement element, IDictionary<ILayoutElement, string> paneIds, PanelLayoutNode? previous)
    {
        // A pane made by dragging gets an id no group had before, so a saved id never changes meaning.
        var used = paneIds.Values.Concat(PanelWorkspaceEditor.ListTabs(previous).Select(static tabs => tabs.Id)).ToHashSet(StringComparer.Ordinal);
        return CaptureNode(element, paneIds, used, PanelWorkspaceEditor.ListTabs(previous).ToDictionary(static tabs => tabs.Id, StringComparer.Ordinal));
    }

    /// <summary>Text that is equal when two layouts look the same.</summary>
    /// <param name="withActive">False to ignore which tab is in front.</param>
    public static string Key(PanelLayoutNode? node, bool withActive) => node switch
    {
        PanelTabsNode tabs => $"[{string.Join(',', tabs.PanelIds)}{(withActive ? $"|{tabs.ActivePanelId}" : string.Empty)}]",
        PanelSplitNode split => $"{(split.Horizontal ? 'h' : 'v')}({string.Join(',', split.Children.Select((child, index) => $"{split.Sizes[index].ToString("0.000", CultureInfo.InvariantCulture)}{Key(child, withActive)}"))})",
        _ => string.Empty
    };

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
