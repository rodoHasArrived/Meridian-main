namespace Meridian.Mcp.Resources;

/// <summary>
/// Exposes provider scaffold files as MCP resources selected by provider component type.
/// </summary>
[McpServerResourceType]
public sealed class TemplateResources(RepoPathService repo)
{
    [McpServerResource(UriTemplate = "mdc://templates/{type}", Name = "provider_template",
        Title = "Provider Implementation Template",
        MimeType = "text/plain")]
    [Description("Scaffold template for a new Meridian provider. type: streaming | historical | symbol-search | factory | config | constants")]
    public string GetTemplate(string type)
    {
        if (!ProviderTemplateCatalog.TryGetFileName(type, out var fileName))
            return $"Unknown template type '{type}'. Available: {string.Join(", ", ProviderTemplateCatalog.Types)}";

        var path = Path.Combine(repo.TemplatesPath, fileName);
        return File.Exists(path) ? File.ReadAllText(path) : $"Template file not found: {path}";
    }
}
