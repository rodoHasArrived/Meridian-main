using Meridian.Contracts.Workstation.PanelWorkspaces;

namespace Meridian.Ui.Services.Services.PanelWorkspaces;

public enum PanelEdge
{
    Left,
    Right,
    Top,
    Bottom
}

/// <summary>Where a context value is set: the workspace, one linked group, or one panel.</summary>
public sealed record PanelContextTarget(PanelContextSource Level, string? Id = null)
{
    public static PanelContextTarget Workspace { get; } = new(PanelContextSource.Workspace);

    public static PanelContextTarget Group(string id) => new(PanelContextSource.Group, id);

    public static PanelContextTarget Panel(string id) => new(PanelContextSource.Panel, id);
}

/// <summary>What a client with windows shows: the panels docked in the page, and those in windows of their own.</summary>
/// <param name="Docked">Null when nothing is docked.</param>
public sealed record PanelArrangement(PanelLayoutNode? Docked, IReadOnlyList<PanelFloatingWindow> Windows)
{
    /// <summary>Every tab group on screen, in reading order.</summary>
    public IEnumerable<PanelTabsNode> Tabs => PanelWorkspaceEditor.ListTabs(Docked).Concat(Windows.SelectMany(static window => PanelWorkspaceEditor.ListTabs(window.Layout)));

    public PanelTabsNode? FindTabsOf(string panelId) => Tabs.FirstOrDefault(tabs => tabs.PanelIds.Contains(panelId));
}

/// <summary>
/// Pure edits to a panel workspace, matching the browser's <c>operations.ts</c>. Each returns a new
/// document, or the same one when nothing changes.
/// </summary>
/// <remarks>
/// Selections only ever reach the emitting panel's own group, and an independent panel tells no one.
/// Nothing here changes the workstation's own operating scope.
/// </remarks>
public static class PanelWorkspaceEditor
{
    private static readonly string[] GroupNames = ["Group A", "Group B", "Group C", "Group D", "Group E", "Group F"];

    private static PanelWorkspaceCatalog Catalog => PanelWorkspaceCatalog.Current;

    public static PanelWorkspaceDocument Create(string workspaceId, string name, PanelWorkspaceTemplate? template = null)
    {
        IReadOnlyList<PanelGroup> groups = template is null
            ? [new("group-a", GroupNames[0], PanelContextScope.Empty)]
            : PanelWorkspaceCodec.ReadTemplateGroups(template);
        IReadOnlyList<PanelInstance> panels = template is null ? [] : PanelWorkspaceCodec.ReadTemplatePanels(template, groups);
        return new(
            Catalog.DocumentSchemaVersion,
            workspaceId,
            name,
            template?.Description,
            template?.Id,
            PanelContextScope.Empty,
            groups,
            panels,
            template is null ? null : PanelWorkspaceCodec.ReadTemplateLayout(template, panels),
            MaximizedPanelId: null,
            InspectorCollapsed: false);
    }

    /// <summary>Puts back the template's panels, arrangement and groups, keeping the context already chosen.</summary>
    public static PanelWorkspaceDocument ResetToTemplate(PanelWorkspaceDocument document)
    {
        if (Catalog.FindTemplate(document.TemplateId) is not { } template)
            return document;
        var fresh = Create(document.WorkspaceId, document.Name, template);
        return fresh with
        {
            Description = document.Description,
            Context = document.Context,
            Groups = [.. fresh.Groups.Select(group => document.Groups.FirstOrDefault(entry => entry.Id == group.Id) is { } current
                ? group with { Context = current.Context }
                : group)]
        };
    }

    // --- Panels ------------------------------------------------------------------------

    public static (PanelWorkspaceDocument Document, string? PanelId) AddPanel(
        PanelWorkspaceDocument document, string type, string? groupId, string? besidePanelId = null)
    {
        if (Catalog.FindPanel(type) is null || document.Panels.Count >= PanelWorkspaceCodec.MaxPanels)
            return (document, null);
        var index = 1;
        while (document.Panels.Any(panel => panel.Id == $"{type}-{index}"))
            index++;
        var panelId = $"{type}-{index}";
        var neighbour = besidePanelId is null ? ListTabs(document.Layout).FirstOrDefault() : FindTabsOf(document.Layout, besidePanelId);
        var layout = document.Layout is not null && neighbour is not null
            ? MapTabs(document.Layout, neighbour.Id, tabs => tabs with { PanelIds = [.. tabs.PanelIds, panelId], ActivePanelId = panelId, Collapsed = false })
            : new PanelTabsNode("tabs-1", [panelId], panelId);
        return (document with
        {
            Panels = [.. document.Panels, new PanelInstance(panelId, type, null, groupId, PanelContextScope.Empty)],
            Layout = layout,
            MaximizedPanelId = null
        }, panelId);
    }

    public static PanelWorkspaceDocument RemovePanel(PanelWorkspaceDocument document, string panelId)
        => FindPanel(document, panelId) is null
            ? document
            : document with
            {
                Panels = [.. document.Panels.Where(panel => panel.Id != panelId)],
                Layout = document.Layout is null ? null : Detach(document.Layout, panelId),
                Windows = WithoutWindow(document.Windows, panelId),
                MaximizedPanelId = document.MaximizedPanelId == panelId ? null : document.MaximizedPanelId
            };

    public static PanelInstance? FindPanel(PanelWorkspaceDocument document, string? panelId)
        => document.Panels.FirstOrDefault(panel => panel.Id == panelId);

    // --- Arrangement -------------------------------------------------------------------

    public static PanelWorkspaceDocument Activate(PanelWorkspaceDocument document, string panelId)
    {
        if (document.Layout is null || FindTabsOf(document.Layout, panelId) is not { } tabs)
            return document;
        var maximized = document.MaximizedPanelId is null ? null : panelId;
        if (document.Windows.FirstOrDefault(window => FindTabsOf(window.Layout, panelId) is not null) is { } window)
        {
            // Its docked place is out of sight, so the tab in front there stays as it is.
            var group = FindTabsOf(window.Layout, panelId)!;
            return group.ActivePanelId == panelId && maximized == document.MaximizedPanelId
                ? document
                : document with
                {
                    MaximizedPanelId = maximized,
                    Windows = [.. document.Windows.Select(entry => ReferenceEquals(entry, window)
                        ? window with { Layout = MapTabs(window.Layout, group.Id, node => node with { ActivePanelId = panelId }) }
                        : entry)]
                };
        }
        return tabs.ActivePanelId == panelId && !tabs.Collapsed && maximized == document.MaximizedPanelId
            ? document
            : document with
            {
                MaximizedPanelId = maximized,
                Layout = MapTabs(document.Layout, tabs.Id, node => node with { ActivePanelId = panelId, Collapsed = false })
            };
    }

    /// <summary>Puts a panel shown in its own window back in the main window, in front.</summary>
    public static PanelWorkspaceDocument Dock(PanelWorkspaceDocument document, string panelId)
        => IsInWindow(document, panelId) ? Activate(document with { Windows = WithoutWindow(document.Windows, panelId) }, panelId) : document;

    public static bool IsInWindow(PanelWorkspaceDocument document, string panelId)
        => document.Windows.Any(window => FindTabsOf(window.Layout, panelId) is not null);

    /// <summary>Adds the panel to another docked tab group, or reorders it inside its own.</summary>
    public static PanelWorkspaceDocument MoveToTabs(PanelWorkspaceDocument document, string panelId, string tabsId, int? index = null)
    {
        var target = ListTabs(document.Layout).FirstOrDefault(tabs => tabs.Id == tabsId);
        var source = FindTabsOf(document.Layout, panelId);
        if (target is null || source is null)
            return document;
        document = Dock(document, panelId);
        var panelIds = target.PanelIds.Where(id => id != panelId).ToList();
        panelIds.Insert(Math.Clamp(index ?? panelIds.Count, 0, panelIds.Count), panelId);
        if (source.Id == tabsId && panelIds.SequenceEqual(target.PanelIds))
            return document;
        var remaining = source.Id == tabsId || document.Layout is null ? document.Layout : Detach(document.Layout, panelId);
        return remaining is null
            ? document
            : document with { Layout = MapTabs(remaining, tabsId, node => node with { PanelIds = panelIds, ActivePanelId = panelId, Collapsed = false }) };
    }

    /// <summary>Splits a tab group and puts the panel on the chosen side of it.</summary>
    public static PanelWorkspaceDocument Split(PanelWorkspaceDocument document, string panelId, string tabsId, PanelEdge edge)
    {
        var source = FindTabsOf(document.Layout, panelId);
        if (document.Layout is null || source is null || (source.Id == tabsId && source.PanelIds.Count < 2))
            return document;
        var remaining = Detach(document.Layout, panelId);
        if (remaining is null || ListTabs(remaining).All(tabs => tabs.Id != tabsId))
            return document;
        var horizontal = edge is PanelEdge.Left or PanelEdge.Right;
        var added = new PanelTabsNode(
            PanelWorkspaceCodec.NextTabsId(ListTabs(document.Layout).Concat(document.Windows.SelectMany(static window => ListTabs(window.Layout))).Select(static tabs => tabs.Id).ToHashSet()),
            [panelId],
            panelId);
        var layout = Insert(remaining);
        return Depth(layout) > PanelWorkspaceCodec.MaxLayoutDepth
            ? document
            : document with { Layout = layout, Windows = WithoutWindow(document.Windows, panelId) };

        PanelLayoutNode[] Pair(PanelTabsNode target)
            => edge is PanelEdge.Left or PanelEdge.Top ? [added, target with { Collapsed = false }] : [target with { Collapsed = false }, added];

        PanelLayoutNode Insert(PanelLayoutNode node)
        {
            if (node is PanelTabsNode tabs)
                return tabs.Id == tabsId ? new PanelSplitNode(horizontal, [0.5, 0.5], Pair(tabs)) : tabs;
            var split = (PanelSplitNode)node;
            var children = split.Children.ToList();
            var index = children.FindIndex(child => child is PanelTabsNode candidate && candidate.Id == tabsId);
            if (index < 0 || split.Horizontal != horizontal)
                return split with { Children = [.. children.Select(Insert)] };

            // Same direction: share the target's space instead of nesting another split.
            var sizes = split.Sizes.ToList();
            var half = sizes[index] / 2;
            var pair = Pair((PanelTabsNode)children[index]);
            children.RemoveAt(index);
            children.InsertRange(index, pair);
            sizes.RemoveAt(index);
            sizes.InsertRange(index, [half, half]);
            return split with { Children = children, Sizes = PanelWorkspaceCodec.NormalizeSizes(sizes) };
        }
    }

    /// <summary>
    /// Gives a panel's tab group more or less of the nearest split it sits in, for resizing without a
    /// pointer. The space comes from the neighbour.
    /// </summary>
    public static PanelWorkspaceDocument Resize(PanelWorkspaceDocument document, string panelId, double change)
    {
        if (document.Layout is null || FindTabsOf(document.Layout, panelId) is not { } tabs)
            return document;
        return document with { Layout = Apply(document.Layout) };

        PanelLayoutNode Apply(PanelLayoutNode node)
        {
            if (node is not PanelSplitNode split)
                return node;
            var index = split.Children.ToList().FindIndex(child => child is PanelTabsNode candidate && candidate.Id == tabs.Id);
            if (index < 0)
                return split with { Children = [.. split.Children.Select(Apply)] };
            var sizes = split.Sizes.ToArray();
            var other = index + 1 < sizes.Length ? index + 1 : index - 1;
            var pair = sizes[index] + sizes[other];
            sizes[index] = Math.Clamp(sizes[index] + change, Math.Min(PanelWorkspaceCodec.MinPaneShare, pair / 2), Math.Max(pair - PanelWorkspaceCodec.MinPaneShare, pair / 2));
            sizes[other] = pair - sizes[index];
            return split with { Sizes = PanelWorkspaceCodec.NormalizeSizes(sizes) };
        }
    }

    public static PanelWorkspaceDocument ToggleMaximized(PanelWorkspaceDocument document, string panelId)
        => document.MaximizedPanelId == panelId
            ? document with { MaximizedPanelId = null }
            : Activate(document, panelId) with { MaximizedPanelId = panelId };

    /// <summary>What is on screen when no panel is maximized.</summary>
    public static PanelArrangement ArrangementOf(PanelWorkspaceDocument document)
        => new(
            document.Windows.SelectMany(static window => ListTabs(window.Layout)).SelectMany(static tabs => tabs.PanelIds)
                .Aggregate(document.Layout, static (node, panelId) => node is null ? null : Detach(node, panelId)),
            document.Windows);

    /// <summary>
    /// Takes the arrangement a docking control reports after the user drags or resizes. Panels it does
    /// not dock, such as those in their own window, keep a place in the main layout: their old tab
    /// group if it is still there, otherwise the first one.
    /// </summary>
    public static PanelWorkspaceDocument WithArrangement(PanelWorkspaceDocument document, PanelArrangement arrangement)
    {
        if (document.Panels.Count == 0 || document.Layout is not { } previous || (arrangement.Docked is null && arrangement.Windows.Count == 0))
            return document;
        // With nothing docked there is no new layout to read, so every panel keeps its last docked place.
        var layout = arrangement.Docked ?? previous;
        var placed = ListTabs(layout).SelectMany(static tabs => tabs.PanelIds).ToHashSet();
        foreach (var panel in document.Panels.Where(panel => !placed.Contains(panel.Id)))
        {
            var home = FindTabsOf(previous, panel.Id);
            var index = home?.PanelIds.ToList().IndexOf(panel.Id) ?? 0;
            layout = home is not null && ListTabs(layout).Any(tabs => tabs.Id == home.Id)
                ? MapTabs(layout, home.Id, tabs => tabs with { PanelIds = [.. tabs.PanelIds.Take(index), panel.Id, .. tabs.PanelIds.Skip(index)] })
                : PanelWorkspaceCodec.AppendToFirstTabs(layout, panel.Id);
        }

        return arrangement.Windows.Select(static window => window.Layout).Append(layout).Any(static node => Depth(node) > PanelWorkspaceCodec.MaxLayoutDepth)
            ? document
            : document with { Layout = layout, Windows = arrangement.Windows };
    }

    private static IReadOnlyList<PanelFloatingWindow> WithoutWindow(IReadOnlyList<PanelFloatingWindow> windows, string panelId)
        => [.. windows.Select(window => (Window: window, Layout: Detach(window.Layout, panelId)))
            .Where(static entry => entry.Layout is not null).Select(static entry => entry.Window with { Layout = entry.Layout! })];

    // --- Linking and context -------------------------------------------------------------

    public static (PanelWorkspaceDocument Document, string? GroupId) AddGroup(PanelWorkspaceDocument document)
    {
        if (document.Groups.Count >= PanelWorkspaceCodec.MaxGroups)
            return (document, null);
        var name = GroupNames.FirstOrDefault(candidate => document.Groups.All(group => group.Name != candidate)) ?? "Group";
        var stem = name.ToLowerInvariant().Replace(' ', '-');
        var id = stem;
        for (var index = 2; document.Groups.Any(group => group.Id == id); index++)
            id = $"{stem}-{index}";
        return (document with { Groups = [.. document.Groups, new(id, name, PanelContextScope.Empty)] }, id);
    }

    /// <summary>
    /// Links a panel to a group, or makes it independent. Leaving a group pins what the panel was
    /// showing onto the panel itself, so the figures on screen keep their scope.
    /// </summary>
    public static PanelWorkspaceDocument SetGroup(PanelWorkspaceDocument document, string panelId, string? groupId)
    {
        if (FindPanel(document, panelId) is not { } panel || panel.GroupId == groupId
            || (groupId is not null && document.Groups.All(group => group.Id != groupId)))
            return document;
        if (groupId is not null)
            return Update(document, panel with { GroupId = groupId });

        var overrides = panel.Overrides;
        var group = document.Groups.FirstOrDefault(entry => entry.Id == panel.GroupId);
        var capability = Catalog.FindPanel(panel.Type);
        if (group is not null && capability is not null)
        {
            var open = Catalog.DimensionIds.Where(dimension => capability.Uses(dimension)
                && !overrides.Values.ContainsKey(dimension) && !overrides.Unresolved.Contains(dimension)).ToList();
            var lost = open.Where(group.Context.Unresolved.Contains).ToList();
            var values = new Dictionary<string, PanelContextValue>(overrides.Values);
            foreach (var dimension in open.Except(lost).Where(group.Context.Values.ContainsKey))
                values[dimension] = group.Context.Values[dimension];
            overrides = new(values, [.. Catalog.DimensionIds.Where(dimension => overrides.Unresolved.Contains(dimension) || lost.Contains(dimension))]);
        }

        return Update(document, panel with { GroupId = null, Overrides = overrides });
    }

    /// <summary>Sets one context value, or clears it when <paramref name="value"/> is null.</summary>
    public static PanelWorkspaceDocument SetContext(PanelWorkspaceDocument document, PanelContextTarget target, string dimension, PanelContextValue? value)
    {
        switch (target.Level)
        {
            case PanelContextSource.Panel:
                return FindPanel(document, target.Id) is { } panel && Catalog.FindPanel(panel.Type)?.Uses(dimension) == true
                    ? Update(document, panel with { Overrides = Apply(panel.Overrides, dimension, value) })
                    : document;
            case PanelContextSource.Group:
                return document with { Groups = [.. document.Groups.Select(group => group.Id == target.Id ? group with { Context = Apply(group.Context, dimension, value) } : group)] };
            default:
                return document with { Context = Apply(document.Context, dimension, value) };
        }
    }

    /// <summary>
    /// A panel reports what the user selected. Only dimensions its capability declares are accepted,
    /// and they reach its own linked group. An independent panel changes nothing.
    /// </summary>
    public static PanelWorkspaceDocument Publish(PanelWorkspaceDocument document, string panelId, string dimension, PanelContextValue value)
        => FindPanel(document, panelId) is { GroupId: { } groupId } panel && Catalog.FindPanel(panel.Type)?.EmitsSelections.Contains(dimension) == true
            ? SetContext(document, PanelContextTarget.Group(groupId), dimension, value)
            : document;

    /// <summary>Panels that will follow a selection made in this panel.</summary>
    public static IReadOnlyList<PanelInstance> FollowersOf(PanelWorkspaceDocument document, string panelId)
    {
        if (FindPanel(document, panelId) is not { GroupId: not null } panel || Catalog.FindPanel(panel.Type) is not { } emitter)
            return [];
        return
        [
            .. document.Panels.Where(entry => entry.Id != panelId && entry.GroupId == panel.GroupId
                && emitter.EmitsSelections.Any(dimension => !entry.Overrides.Values.ContainsKey(dimension)
                    && Catalog.FindPanel(entry.Type)?.AcceptsSelections.Contains(dimension) == true))
        ];
    }

    // --- Tree helpers -----------------------------------------------------------------------

    public static IEnumerable<PanelTabsNode> ListTabs(PanelLayoutNode? node) => node switch
    {
        PanelTabsNode tabs => [tabs],
        PanelSplitNode split => split.Children.SelectMany(ListTabs),
        _ => []
    };

    public static PanelTabsNode? FindTabsOf(PanelLayoutNode? node, string panelId)
        => ListTabs(node).FirstOrDefault(tabs => tabs.PanelIds.Contains(panelId));

    private static PanelLayoutNode MapTabs(PanelLayoutNode node, string tabsId, Func<PanelTabsNode, PanelTabsNode> update) => node switch
    {
        PanelTabsNode tabs => tabs.Id == tabsId ? update(tabs) : tabs,
        PanelSplitNode split => split with { Children = [.. split.Children.Select(child => MapTabs(child, tabsId, update))] },
        _ => node
    };

    /// <summary>Takes a panel out of the tree, closing the space it leaves.</summary>
    private static PanelLayoutNode? Detach(PanelLayoutNode node, string panelId)
    {
        if (node is PanelTabsNode tabs)
        {
            var index = tabs.PanelIds.ToList().IndexOf(panelId);
            if (index < 0)
                return tabs;
            var panelIds = tabs.PanelIds.Where(id => id != panelId).ToList();
            return panelIds.Count == 0
                ? null
                : tabs with { PanelIds = panelIds, ActivePanelId = tabs.ActivePanelId == panelId ? panelIds[Math.Min(index, panelIds.Count - 1)] : tabs.ActivePanelId };
        }

        var split = (PanelSplitNode)node;
        var kept = split.Children.Zip(split.Sizes, (child, size) => (Node: Detach(child, panelId), Size: size)).Where(static entry => entry.Node is not null).ToList();
        if (kept.Count < 2)
            return kept.Count == 0 ? null : kept[0].Node;
        return split with
        {
            Children = [.. kept.Select(static entry => entry.Node!)],
            Sizes = kept.Count == split.Children.Count ? split.Sizes : PanelWorkspaceCodec.NormalizeSizes([.. kept.Select(static entry => entry.Size)])
        };
    }

    private static int Depth(PanelLayoutNode node) => node is PanelSplitNode split ? 1 + split.Children.Max(Depth) : 1;

    private static PanelWorkspaceDocument Update(PanelWorkspaceDocument document, PanelInstance panel)
        => document with { Panels = [.. document.Panels.Select(entry => entry.Id == panel.Id ? panel : entry)] };

    private static PanelContextScope Apply(PanelContextScope scope, string dimension, PanelContextValue? value)
    {
        var values = new Dictionary<string, PanelContextValue>(scope.Values);
        if (value is null)
            values.Remove(dimension);
        else
            values[dimension] = value;
        return new(values, [.. scope.Unresolved.Where(entry => entry != dimension)]);
    }
}
