using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meridian.Contracts.Workstation.PanelWorkspaces;

namespace Meridian.Ui.Services.Services.PanelWorkspaces;

public enum PanelWorkspaceDecodeStatus
{
    Ok,
    Migrated,
    Recovered,
    Rejected
}

public sealed record PanelWorkspaceIssue(string Code, string Path, string Message);

/// <param name="Document">Null only when rejected.</param>
public sealed record DecodedPanelWorkspace(
    PanelWorkspaceDecodeStatus Status,
    PanelWorkspaceDocument? Document,
    IReadOnlyList<PanelWorkspaceIssue> Issues);

/// <summary>Turns a document of version <paramref name="From"/> into the next version.</summary>
public sealed record PanelWorkspaceMigration(int From, Func<JsonElement, JsonElement> Migrate);

/// <summary>
/// Versioned persistence for panel workspaces: decode, migrate, validate and recover. Kept in step
/// with the browser's <c>document.ts</c> by the shared vectors in
/// <c>tests/fixtures/panel-workspaces/conformance.json</c>.
/// </summary>
/// <remarks>
/// A document this build cannot fully understand is refused and left untouched. A document that can
/// be repaired says exactly what changed, and context that cannot be restored is marked unresolved
/// instead of falling back to a different account, date or record.
/// </remarks>
public static partial class PanelWorkspaceCodec
{
    public const int MaxContentLength = 16_000;
    public const int MaxPanels = 24;
    public const int MaxGroups = 6;
    public const int MaxLayoutDepth = 8;
    public const int MaxNameLength = 80;
    public const int MaxDescriptionLength = 240;
    public const double MinPaneShare = 0.05;
    public const int MaxWindowCoordinate = 100_000;

    private const string RecoveredName = "Untitled workspace";

    private static readonly string[] RootFields =
    [
        "schemaVersion", "workspaceId", "name", "description", "templateId", "context", "unresolved",
        "groups", "panels", "layout", "windows", "maximizedPanelId", "inspectorCollapsed"
    ];

    private static readonly string[] GroupFields = ["id", "name", "context", "unresolved"];
    private static readonly string[] PanelFields = ["id", "type", "title", "groupId", "overrides", "unresolved"];
    private static readonly string[] WindowFields = ["left", "top", "width", "height", "maximized", "layout"];
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static PanelWorkspaceCatalog Catalog => PanelWorkspaceCatalog.Current;

    private static IReadOnlyList<string> Dimensions => Catalog.DimensionIds;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:-]{0,79}\z")]
    private static partial Regex IdPattern();

    public static DecodedPanelWorkspace Decode(string content, IReadOnlyList<PanelWorkspaceMigration>? migrations = null, int? currentVersion = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var target = currentVersion ?? Catalog.DocumentSchemaVersion;
        if (content.Length > MaxContentLength)
            return Reject("too-large", "The saved workspace is larger than Meridian accepts.");

        try
        {
            // Depth is bounded by the length limit here and by MaxLayoutDepth when the layout is read.
            using var parsed = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = MaxContentLength });
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Reject("malformed", "The saved workspace is not readable.");

            if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetDouble(out var saved) || saved < 1 || Math.Floor(saved) != saved)
                return Reject("unsupported-version", "The saved workspace does not say which version it is.");
            if (saved > target)
                return Reject("newer-version", "This workspace was saved by a newer version of Meridian. It has not been changed.");

            var issues = new List<PanelWorkspaceIssue>();
            for (var from = (int)saved; from < target; from++)
            {
                if (migrations?.FirstOrDefault(migration => migration.From == from) is not { } step)
                    return Reject("unsupported-version", $"Meridian can no longer read version {from} workspaces.");
                root = step.Migrate(root);
                issues.Add(new("migrated", "schemaVersion", $"Updated from version {from} to {from + 1}."));
            }

            return ReadString(root, "workspaceId") is { } id && IdPattern().IsMatch(id)
                ? Validate(root, id, target, issues)
                : Reject("malformed", "The saved workspace has no usable identity.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // The last two are how System.Text.Json reports text that is not valid Unicode.
            return Reject("malformed", "The saved workspace is not readable.");
        }
    }

    /// <summary>Compact JSON for storage. Fixed key order, so an unchanged workspace encodes identically.</summary>
    public static string Encode(PanelWorkspaceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", document.SchemaVersion);
            writer.WriteString("workspaceId", document.WorkspaceId);
            writer.WriteString("name", document.Name);
            writer.WriteString("description", document.Description);
            writer.WriteString("templateId", document.TemplateId);
            WriteScope(writer, "context", document.Context);

            writer.WriteStartArray("groups");
            foreach (var group in document.Groups)
            {
                writer.WriteStartObject();
                writer.WriteString("id", group.Id);
                writer.WriteString("name", group.Name);
                WriteScope(writer, "context", group.Context);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("panels");
            foreach (var panel in document.Panels)
            {
                writer.WriteStartObject();
                writer.WriteString("id", panel.Id);
                writer.WriteString("type", panel.Type);
                if (panel.Title is not null)
                    writer.WriteString("title", panel.Title);
                writer.WriteString("groupId", panel.GroupId);
                WriteScope(writer, "overrides", panel.Overrides);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("layout");
            WriteLayout(writer, document.Layout);
            if (document.Windows.Count > 0)
            {
                writer.WriteStartArray("windows");
                foreach (var window in document.Windows)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("left", window.Left);
                    writer.WriteNumber("top", window.Top);
                    writer.WriteNumber("width", window.Width);
                    writer.WriteNumber("height", window.Height);
                    if (window.Maximized)
                        writer.WriteBoolean("maximized", true);
                    writer.WritePropertyName("layout");
                    WriteLayout(writer, window.Layout);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteString("maximizedPanelId", document.MaximizedPanelId);
            writer.WriteBoolean("inspectorCollapsed", document.InspectorCollapsed);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>
    /// Shares that add up to 1. Only unusably small panes are lifted; the rest are only rounded, so a
    /// stored layout is stable when it is read again.
    /// </summary>
    public static IReadOnlyList<double> NormalizeSizes(IReadOnlyList<double> sizes)
    {
        var total = sizes.Sum();
        var shares = sizes.Select(size => size / total < MinPaneShare / 2.5 ? MinPaneShare : size / total).ToArray();
        var shareTotal = shares.Sum();
        return [.. shares.Select(share => Math.Floor(share / shareTotal * 10_000 + 0.5) / 10_000)];
    }

    internal static string NextTabsId(IReadOnlySet<string> taken)
    {
        var index = 1;
        while (taken.Contains($"tabs-{index}"))
            index++;
        return $"tabs-{index}";
    }

    internal static IReadOnlyList<PanelGroup> ReadTemplateGroups(PanelWorkspaceTemplate template) => ReadGroups(template.Groups, []);

    internal static IReadOnlyList<PanelInstance> ReadTemplatePanels(PanelWorkspaceTemplate template, IReadOnlyList<PanelGroup> groups)
        => ReadPanels(template.Panels, groups, []);

    internal static PanelLayoutNode? ReadTemplateLayout(PanelWorkspaceTemplate template, IReadOnlyList<PanelInstance> panels)
        => ReadLayout(template.Layout, panels, []);

    private static DecodedPanelWorkspace Validate(JsonElement source, string workspaceId, int schemaVersion, List<PanelWorkspaceIssue> issues)
    {
        ReportUnknown(source, RootFields, string.Empty, issues);
        var name = ReadText(source, "name", MaxNameLength);
        if (name is null)
        {
            name = RecoveredName;
            issues.Add(new("invalid-name", "name", $"The saved name could not be used, so this opened as \"{RecoveredName}\"."));
        }

        string? templateId = null;
        if (HasValue(source, "templateId", out _))
        {
            templateId = Catalog.FindTemplate(ReadString(source, "templateId"))?.Id;
            if (templateId is null)
                issues.Add(new("unknown-template", "templateId", "The template this workspace started from is not available, so it cannot be reset to it."));
        }

        var context = ReadScope(source, "context", string.Empty, issues);
        var groups = ReadGroups(Property(source, "groups"), issues);
        var panels = ReadPanels(Property(source, "panels"), groups, issues);
        var layout = ReadLayout(Property(source, "layout"), panels, issues);
        var windows = ReadWindows(Property(source, "windows"), panels, layout, issues);

        string? maximized = null;
        if (ReadString(source, "maximizedPanelId") is { } savedMaximized)
        {
            maximized = panels.FirstOrDefault(panel => panel.Id == savedMaximized)?.Id;
            if (maximized is null)
                issues.Add(new("layout-repaired", "maximizedPanelId", "The maximized panel is no longer in this workspace."));
        }

        var status = issues.Any(static issue => issue.Code != "migrated") ? PanelWorkspaceDecodeStatus.Recovered
            : issues.Count > 0 ? PanelWorkspaceDecodeStatus.Migrated : PanelWorkspaceDecodeStatus.Ok;
        return new(status, new(
            schemaVersion,
            workspaceId,
            name,
            ReadText(source, "description", MaxDescriptionLength),
            templateId,
            context,
            groups,
            panels,
            layout,
            maximized,
            Property(source, "inspectorCollapsed").ValueKind == JsonValueKind.True)
        { Windows = windows }, issues);
    }

    private static List<PanelGroup> ReadGroups(JsonElement value, List<PanelWorkspaceIssue> issues)
    {
        var groups = new List<PanelGroup>();
        var index = -1;
        foreach (var entry in ReadArray(value, "groups", "invalid-group", issues))
        {
            index++;
            var path = $"groups[{index}]";
            var id = ReadId(entry, "id");
            var name = ReadText(entry, "name", MaxNameLength);
            if (id is null || name is null || groups.Count >= MaxGroups || groups.Any(group => group.Id == id))
            {
                issues.Add(new("invalid-group", path, "A linked group could not be restored."));
                continue;
            }

            ReportUnknown(entry, GroupFields, $"{path}.", issues);
            groups.Add(new(id, name, ReadScope(entry, "context", $"{path}.", issues)));
        }

        return groups;
    }

    private static List<PanelInstance> ReadPanels(JsonElement value, IReadOnlyList<PanelGroup> groups, List<PanelWorkspaceIssue> issues)
    {
        var panels = new List<PanelInstance>();
        var index = -1;
        foreach (var entry in ReadArray(value, "panels", "invalid-panel", issues))
        {
            index++;
            var path = $"panels[{index}]";
            var id = ReadId(entry, "id");
            var type = ReadId(entry, "type");
            if (id is null || type is null || panels.Count >= MaxPanels)
            {
                issues.Add(new("invalid-panel", path, "A panel could not be restored."));
                continue;
            }

            if (panels.Any(panel => panel.Id == id))
            {
                issues.Add(new("duplicate-panel", path, "A repeated panel was left out."));
                continue;
            }

            ReportUnknown(entry, PanelFields, $"{path}.", issues);
            var capability = Catalog.FindPanel(type);
            var scope = ReadScope(entry, "overrides", $"{path}.", issues);
            if (capability is null)
            {
                issues.Add(new("missing-capability", $"{path}.type", $"The \"{type}\" panel is not available in this version. Its place is kept."));
            }
            else
            {
                foreach (var dimension in Dimensions.Where(dimension => scope.Values.ContainsKey(dimension) && !capability.Uses(dimension)))
                    issues.Add(new("unsupported-context", $"{path}.overrides.{dimension}", $"{capability.Title} does not use this context, so its saved value was left out."));
                scope = new(
                    scope.Values.Where(entry => capability.Uses(entry.Key)).ToDictionary(),
                    [.. scope.Unresolved.Where(capability.Uses)]);
            }

            string? groupId = null;
            if (HasValue(entry, "groupId", out _))
            {
                var savedGroup = ReadString(entry, "groupId");
                groupId = groups.FirstOrDefault(group => group.Id == savedGroup)?.Id;
                if (groupId is null)
                {
                    issues.Add(new("unknown-group", $"{path}.groupId", "This panel's linked group is missing. Choose its context again."));
                    // Without its group the panel would silently take the workspace's context instead.
                    scope = scope with
                    {
                        Unresolved = [.. Dimensions.Where(dimension => scope.Unresolved.Contains(dimension)
                            || (!scope.Values.ContainsKey(dimension) && (capability is null || capability.Uses(dimension))))]
                    };
                }
            }

            panels.Add(new(id, type, ReadText(entry, "title", MaxNameLength), groupId, scope));
        }

        return panels;
    }

    // --- Context -----------------------------------------------------------------------

    private static PanelContextScope ReadScope(JsonElement owner, string field, string prefix, List<PanelWorkspaceIssue> issues)
    {
        var values = new Dictionary<string, PanelContextValue>();
        var failed = new HashSet<string>();
        if (HasValue(owner, field, out var context))
        {
            if (context.ValueKind != JsonValueKind.Object)
            {
                failed.UnionWith(Dimensions);
                issues.Add(new("invalid-context", $"{prefix}{field}", "The saved context could not be read. Choose it again."));
            }
            else
            {
                ReportUnknown(context, Dimensions, $"{prefix}{field}.", issues);
                foreach (var dimension in Dimensions)
                {
                    if (!HasValue(context, dimension, out var raw))
                        continue;
                    if (ReadContextValue(dimension, raw) is { } parsed)
                    {
                        values[dimension] = parsed;
                    }
                    else
                    {
                        failed.Add(dimension);
                        issues.Add(new("invalid-context", $"{prefix}{field}.{dimension}", "A saved context value could not be read. Choose it again."));
                    }
                }
            }
        }

        if (Property(owner, "unresolved") is { ValueKind: JsonValueKind.Array } unresolved)
        {
            foreach (var entry in unresolved.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && Dimensions.Contains(entry.GetString()!))
                    failed.Add(entry.GetString()!);
            }
        }

        return new(values, [.. Dimensions.Where(failed.Contains)]);
    }

    private static PanelContextValue? ReadContextValue(string dimension, JsonElement raw)
    {
        if (dimension == PanelContextDimensions.AsOf)
            return ReadDate(raw) is { } date ? new() { Date = date } : null;
        if (raw.ValueKind != JsonValueKind.Object)
            return null;
        if (dimension == PanelContextDimensions.DateRange)
        {
            return ReadDate(Property(raw, "from")) is { } from && ReadDate(Property(raw, "to")) is { } to && from <= to
                ? new() { From = from, To = to }
                : null;
        }

        var label = ReadText(raw, "label", 160);
        var id = ReadText(raw, "id", 160);
        if (label is null || id is null)
            return null;
        switch (dimension)
        {
            case PanelContextDimensions.Instrument:
            case PanelContextDimensions.Account:
                if (!Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty)
                    return null;
                return new()
                {
                    Id = guid.ToString("D"),
                    Label = label,
                    Symbol = dimension == PanelContextDimensions.Instrument ? ReadText(raw, "symbol", 40) : null
                };
            case PanelContextDimensions.Strategy:
                return new() { Id = id, Label = label, RunId = ReadText(raw, "runId", 160) };
            case PanelContextDimensions.Dataset:
                return new() { Id = id, Label = label, Identity = ReadText(raw, "identity", 200) };
            default:
                return new() { Id = id, Label = label };
        }
    }

    private static void WriteScope(Utf8JsonWriter writer, string field, PanelContextScope scope)
    {
        writer.WriteStartObject(field);
        foreach (var dimension in Dimensions)
        {
            if (scope.Find(dimension) is not { } value)
                continue;
            if (value.Date is { } date)
            {
                writer.WriteString(dimension, FormatDate(date));
                continue;
            }

            writer.WriteStartObject(dimension);
            WriteOptional(writer, "id", value.Id);
            WriteOptional(writer, "label", value.Label);
            WriteOptional(writer, "symbol", value.Symbol);
            WriteOptional(writer, "runId", value.RunId);
            WriteOptional(writer, "identity", value.Identity);
            WriteOptional(writer, "from", value.From is { } from ? FormatDate(from) : null);
            WriteOptional(writer, "to", value.To is { } to ? FormatDate(to) : null);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();

        if (scope.Unresolved.Count > 0)
        {
            writer.WriteStartArray("unresolved");
            foreach (var dimension in scope.Unresolved)
                writer.WriteStringValue(dimension);
            writer.WriteEndArray();
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
            writer.WriteString(name, value);
    }

    internal static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // --- Layout --------------------------------------------------------------------------

    private static PanelLayoutNode? ReadLayout(JsonElement value, IReadOnlyList<PanelInstance> panels, List<PanelWorkspaceIssue> issues)
    {
        if (panels.Count == 0)
            return null;
        var reader = new LayoutReader(panels.Select(static panel => panel.Id).ToHashSet(), []);
        var layout = value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : reader.Visit(value, 1);
        if (!reader.Readable || layout is null)
        {
            issues.Add(new("layout-rebuilt", "layout", "The saved arrangement could not be read. Every panel is kept, in one tab group."));
            return new PanelTabsNode("tabs-1", [.. panels.Select(static panel => panel.Id)], panels[0].Id);
        }

        if (reader.Repaired)
            issues.Add(new("layout-repaired", "layout", "Part of the saved arrangement was repaired."));
        foreach (var panel in panels.Where(panel => !reader.Placed.Contains(panel.Id)))
        {
            issues.Add(new("orphan-panel", "layout", "A panel had no place in the saved arrangement and was added to the first tab group."));
            layout = AppendToFirstTabs(layout, panel.Id);
        }

        return layout;
    }

    /// <summary>A window that cannot be restored is left out. Its panels are still placed in the main layout.</summary>
    private static List<PanelFloatingWindow> ReadWindows(
        JsonElement value, IReadOnlyList<PanelInstance> panels, PanelLayoutNode? layout, List<PanelWorkspaceIssue> issues)
    {
        var windows = new List<PanelFloatingWindow>();
        var free = panels.Select(static panel => panel.Id).ToHashSet();
        // Tab group ids are unique across the workspace, so a group can move between windows.
        var tabIds = PanelWorkspaceEditor.ListTabs(layout).Select(static tabs => tabs.Id).ToHashSet();
        var index = -1;
        foreach (var entry in ReadArray(value, "windows", "layout-repaired", issues))
        {
            index++;
            var path = $"windows[{index}]";
            var reader = new LayoutReader(free, tabIds);
            if (ReadCoordinate(entry, "left", -MaxWindowCoordinate) is not { } left || ReadCoordinate(entry, "top", -MaxWindowCoordinate) is not { } top
                || ReadCoordinate(entry, "width", 1) is not { } width || ReadCoordinate(entry, "height", 1) is not { } height
                || reader.Visit(Property(entry, "layout"), 1) is not { } inside || !reader.Readable)
            {
                issues.Add(new("layout-repaired", path, "A separate window could not be restored. Its panels are in the main window."));
                continue;
            }

            ReportUnknown(entry, WindowFields, $"{path}.", issues);
            if (reader.Repaired)
                issues.Add(new("layout-repaired", path, "Part of a separate window was repaired."));
            free.ExceptWith(reader.Placed);
            tabIds.UnionWith(PanelWorkspaceEditor.ListTabs(inside).Select(static tabs => tabs.Id));
            windows.Add(new(left, top, width, height, inside, Property(entry, "maximized").ValueKind == JsonValueKind.True));
        }

        return windows;
    }

    private static int? ReadCoordinate(JsonElement owner, string name, int minimum)
        => Property(owner, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number)
            && Math.Floor(number + 0.5) is var rounded && rounded >= minimum && rounded <= MaxWindowCoordinate
            ? (int)rounded
            : null;

    internal static PanelLayoutNode AppendToFirstTabs(PanelLayoutNode node, string panelId) => node switch
    {
        PanelTabsNode tabs => tabs with { PanelIds = [.. tabs.PanelIds, panelId] },
        PanelSplitNode split => split with { Children = [AppendToFirstTabs(split.Children[0], panelId), .. split.Children.Skip(1)] },
        _ => node
    };

    private sealed class LayoutReader(IReadOnlySet<string> known, IEnumerable<string> usedTabIds)
    {
        private readonly HashSet<string> _tabIds = [.. usedTabIds];

        public HashSet<string> Placed { get; } = [];
        public bool Repaired { get; private set; }
        public bool Readable { get; private set; } = true;

        public PanelLayoutNode? Visit(JsonElement node, int depth)
        {
            if (depth <= MaxLayoutDepth && node.ValueKind == JsonValueKind.Object)
            {
                var type = ReadString(node, "type");
                if (type == "tabs" && Property(node, "panelIds") is { ValueKind: JsonValueKind.Array } panelIds)
                    return VisitTabs(node, panelIds);
                if (type == "split" && Property(node, "children") is { ValueKind: JsonValueKind.Array } children
                    && ReadString(node, "orientation") is "row" or "column")
                    return VisitSplit(node, children, depth);
            }

            Readable = false;
            return null;
        }

        private PanelTabsNode? VisitTabs(JsonElement node, JsonElement savedIds)
        {
            var panelIds = new List<string>();
            foreach (var entry in savedIds.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } id && known.Contains(id) && Placed.Add(id))
                    panelIds.Add(id);
                else
                    Repaired = true;
            }

            if (panelIds.Count == 0)
            {
                Repaired = true;
                return null;
            }

            var tabsId = ReadId(node, "id");
            if (tabsId is null || _tabIds.Contains(tabsId))
            {
                Repaired = true;
                tabsId = NextTabsId(_tabIds);
            }
            _tabIds.Add(tabsId);

            var active = ReadString(node, "activePanelId");
            if (active is null || !panelIds.Contains(active))
            {
                Repaired = true;
                active = panelIds[0];
            }

            return new(tabsId, panelIds, active, Property(node, "collapsed").ValueKind == JsonValueKind.True);
        }

        private PanelLayoutNode? VisitSplit(JsonElement node, JsonElement savedChildren, int depth)
        {
            var count = savedChildren.GetArrayLength();
            var savedSizes = Property(node, "sizes") is { ValueKind: JsonValueKind.Array } sizesElement
                ? sizesElement.EnumerateArray().Select(static size =>
                    size.ValueKind == JsonValueKind.Number && size.TryGetDouble(out var share) && double.IsFinite(share) && share > 0 ? share : double.NaN).ToArray()
                : [];
            var usable = savedSizes.Length == count && !savedSizes.Any(double.IsNaN);
            if (!usable)
                Repaired = true;

            var children = new List<PanelLayoutNode>();
            var sizes = new List<double>();
            var index = 0;
            foreach (var child in savedChildren.EnumerateArray())
            {
                if (Visit(child, depth + 1) is { } parsed)
                {
                    children.Add(parsed);
                    sizes.Add(usable ? savedSizes[index] : 1);
                }
                index++;
            }

            if (children.Count > 1)
                return new PanelSplitNode(ReadString(node, "orientation") == "row", NormalizeSizes(sizes), children);
            Repaired = true;
            return children.FirstOrDefault();
        }
    }

    private static void WriteLayout(Utf8JsonWriter writer, PanelLayoutNode? node)
    {
        switch (node)
        {
            case PanelTabsNode tabs:
                writer.WriteStartObject();
                writer.WriteString("type", "tabs");
                writer.WriteString("id", tabs.Id);
                writer.WriteStartArray("panelIds");
                foreach (var id in tabs.PanelIds)
                    writer.WriteStringValue(id);
                writer.WriteEndArray();
                writer.WriteString("activePanelId", tabs.ActivePanelId);
                if (tabs.Collapsed)
                    writer.WriteBoolean("collapsed", true);
                writer.WriteEndObject();
                break;
            case PanelSplitNode split:
                writer.WriteStartObject();
                writer.WriteString("type", "split");
                writer.WriteString("orientation", split.Horizontal ? "row" : "column");
                writer.WriteStartArray("sizes");
                foreach (var size in split.Sizes)
                    writer.WriteNumberValue(size);
                writer.WriteEndArray();
                writer.WriteStartArray("children");
                foreach (var child in split.Children)
                    WriteLayout(writer, child);
                writer.WriteEndArray();
                writer.WriteEndObject();
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    // --- Primitives ------------------------------------------------------------------------

    private static DecodedPanelWorkspace Reject(string code, string message)
        => new(PanelWorkspaceDecodeStatus.Rejected, null, [new(code, string.Empty, message)]);

    private static JsonElement Property(JsonElement owner, string name)
        => owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) ? value : default;

    private static bool HasValue(JsonElement owner, string name, out JsonElement value)
    {
        value = Property(owner, name);
        return value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    }

    private static string? ReadString(JsonElement owner, string name)
        => Property(owner, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string? ReadId(JsonElement owner, string name)
        => ReadString(owner, name) is { } id && IdPattern().IsMatch(id) ? id : null;

    private static string? ReadText(JsonElement owner, string name, int maximum)
    {
        var text = ReadString(owner, name)?.Trim();
        return text is { Length: > 0 } && text.Length <= maximum && !text.Any(char.IsControl) ? text : null;
    }

    private static DateOnly? ReadDate(JsonElement value)
        => value.ValueKind == JsonValueKind.String
            && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date.Year >= 1900
            ? date
            : null;

    private static IEnumerable<JsonElement> ReadArray(JsonElement value, string path, string code, List<PanelWorkspaceIssue> issues)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray();
        if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            issues.Add(new(code, path, "Part of the saved workspace could not be read."));
        return [];
    }

    private static void ReportUnknown(JsonElement source, IReadOnlyList<string> allowed, string prefix, List<PanelWorkspaceIssue> issues)
    {
        foreach (var name in source.EnumerateObject().Select(static property => property.Name).Distinct().Where(name => !allowed.Contains(name)))
            issues.Add(new("unknown-field", prefix + (name.Length > 60 ? name[..60] : name), "A setting this version does not recognise was left out."));
    }
}
