namespace Meridian.Contracts.Workstation.PanelWorkspaces;

/// <summary>
/// One piece of context. Which members are set depends on the dimension: records carry an id and
/// label, a date range carries both ends, and an as-of date carries <see cref="Date"/>.
/// </summary>
public sealed record PanelContextValue
{
    public string? Id { get; init; }
    public string? Label { get; init; }
    /// <summary>Ticker shown beside an instrument. Never used as its identity.</summary>
    public string? Symbol { get; init; }
    /// <summary>One run of a strategy.</summary>
    public string? RunId { get; init; }
    /// <summary>Content identity of a sealed dataset when it was chosen.</summary>
    public string? Identity { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    /// <summary>Records as they stood at the end of this UTC day.</summary>
    public DateOnly? Date { get; init; }
}

/// <summary>Context set at one level, plus dimensions whose saved value could not be restored.</summary>
/// <param name="Unresolved">These block a panel. They never fall through to a wider scope.</param>
public sealed record PanelContextScope(IReadOnlyDictionary<string, PanelContextValue> Values, IReadOnlyList<string> Unresolved)
{
    public static PanelContextScope Empty { get; } = new(new Dictionary<string, PanelContextValue>(), []);

    public PanelContextValue? Find(string dimension) => Values.GetValueOrDefault(dimension);
}

public sealed record PanelGroup(string Id, string Name, PanelContextScope Context);

/// <param name="GroupId">Null for an independent panel, which takes no context from any group.</param>
public sealed record PanelInstance(string Id, string Type, string? Title, string? GroupId, PanelContextScope Overrides);

public abstract record PanelLayoutNode;

public sealed record PanelTabsNode(string Id, IReadOnlyList<string> PanelIds, string ActivePanelId, bool Collapsed = false) : PanelLayoutNode;

/// <param name="Horizontal">True when children sit side by side.</param>
/// <param name="Sizes">Share of the space per child, adding up to 1.</param>
public sealed record PanelSplitNode(bool Horizontal, IReadOnlyList<double> Sizes, IReadOnlyList<PanelLayoutNode> Children) : PanelLayoutNode;

/// <summary>
/// A window the desktop shows some panels in. Its panels also keep a place in the main layout, which
/// is where a client without windows shows them.
/// </summary>
/// <param name="Left">Position and size are in device-independent pixels.</param>
/// <param name="Maximized">Fills its screen. The position and size are then the ones it returns to.</param>
public sealed record PanelFloatingWindow(int Left, int Top, int Width, int Height, PanelLayoutNode Layout, bool Maximized = false);

/// <summary>
/// A saved workspace: which panels, how they are arranged and which context they share. It never
/// holds figures, permissions or actions.
/// </summary>
/// <param name="Layout">Places every panel. Null only when there are no panels.</param>
public sealed record PanelWorkspaceDocument(
    int SchemaVersion,
    string WorkspaceId,
    string Name,
    string? Description,
    string? TemplateId,
    PanelContextScope Context,
    IReadOnlyList<PanelGroup> Groups,
    IReadOnlyList<PanelInstance> Panels,
    PanelLayoutNode? Layout,
    string? MaximizedPanelId,
    bool InspectorCollapsed)
{
    /// <summary>Panels shown in their own windows on the desktop. A panel is in at most one.</summary>
    public IReadOnlyList<PanelFloatingWindow> Windows { get; init; } = [];
}
