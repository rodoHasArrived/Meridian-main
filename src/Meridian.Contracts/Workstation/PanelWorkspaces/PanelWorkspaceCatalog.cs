using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation.PanelWorkspaces;

/// <summary>Context a panel can work with. Ids match the browser's and the saved document's.</summary>
public static class PanelContextDimensions
{
    public const string Instrument = "instrument";
    public const string Portfolio = "portfolio";
    public const string Account = "account";
    public const string Strategy = "strategy";
    public const string DateRange = "dateRange";
    public const string AsOf = "asOf";
    public const string Dataset = "dataset";
}

/// <param name="FinancialScope">
/// True when changing it changes which money, holdings or knowledge date a figure describes.
/// </param>
public sealed record PanelContextDimensionDefinition(string Id, string Label, string Description, bool FinancialScope);

/// <summary>
/// Something a panel offers besides reading: reload itself, or open an existing screen. There is no
/// kind that executes, approves or posts.
/// </summary>
public sealed record PanelActionDefinition(string Id, string Label, string Kind, string? Route = null, string? DesktopPageTag = null)
{
    public const string Refresh = "refresh";
    public const string Navigate = "navigate";
}

/// <summary>What one panel type needs, accepts, publishes and offers.</summary>
/// <param name="ReadPermissions">Any one of these lets the host answer. The host decides; this explains a refusal.</param>
public sealed record PanelCapability(
    string Id,
    string Title,
    string Description,
    string Category,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Hosts,
    string Authority,
    IReadOnlyList<string> RequiredContext,
    IReadOnlyList<string> OptionalContext,
    IReadOnlyList<string> AcceptsSelections,
    IReadOnlyList<string> EmitsSelections,
    IReadOnlyList<PanelActionDefinition> Actions,
    IReadOnlyList<string> ReadPermissions,
    IReadOnlyList<string> Limitations)
{
    public const string ReadOnlyAuthority = "read-only";

    public bool Uses(string dimension) => RequiredContext.Contains(dimension) || OptionalContext.Contains(dimension);
}

/// <summary>A starting arrangement. Its groups, panels and layout use the saved document's own shapes.</summary>
public sealed record PanelWorkspaceTemplate(
    string Id,
    string Name,
    string Description,
    JsonElement Groups,
    JsonElement Panels,
    JsonElement Layout);

/// <summary>
/// The governed panel registry shared by the browser and desktop workstations. A panel type that is
/// not listed cannot be added to a workspace.
/// </summary>
public sealed record PanelWorkspaceCatalog(
    int CatalogVersion,
    int DocumentSchemaVersion,
    IReadOnlyList<PanelContextDimensionDefinition> ContextDimensions,
    IReadOnlyList<PanelCapability> Panels,
    IReadOnlyList<PanelWorkspaceTemplate> Templates)
{
    public const string DesktopHost = "desktop";

    private const string ResourceName = "Meridian.Contracts.PanelWorkspaceCatalog.json";
    private static readonly Lazy<PanelWorkspaceCatalog> Loaded = new(Load);

    public static PanelWorkspaceCatalog Current => Loaded.Value;

    /// <summary>Every dimension id, in the order documents store them.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> DimensionIds { get; } = [.. ContextDimensions.Select(static dimension => dimension.Id)];

    public PanelCapability? FindPanel(string? type) => Panels.FirstOrDefault(panel => panel.Id == type);

    public PanelWorkspaceTemplate? FindTemplate(string? id) => Templates.FirstOrDefault(template => template.Id == id);

    public PanelContextDimensionDefinition Dimension(string id) => ContextDimensions.First(dimension => dimension.Id == id);

    /// <summary>Panels a client can show whose title, description, category or keywords match every word.</summary>
    public IReadOnlyList<PanelCapability> Search(string? query, string host)
    {
        var words = (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return
        [
            .. Panels.Where(panel => panel.Hosts.Contains(host) && words.All(word =>
                string.Join(' ', [panel.Title, panel.Description, panel.Category, .. panel.Keywords]).Contains(word, StringComparison.OrdinalIgnoreCase)))
        ];
    }

    private static PanelWorkspaceCatalog Load()
    {
        using var stream = typeof(PanelWorkspaceCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The panel workspace registry is missing from this build.");
        return JsonSerializer.Deserialize(stream, PanelWorkspaceJsonContext.Default.PanelWorkspaceCatalog)
            ?? throw new InvalidOperationException("The panel workspace registry is empty.");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PanelWorkspaceCatalog))]
internal sealed partial class PanelWorkspaceJsonContext : JsonSerializerContext;
