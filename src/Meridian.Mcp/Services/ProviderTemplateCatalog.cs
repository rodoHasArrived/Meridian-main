namespace Meridian.Mcp.Services;

/// <summary>
/// The provider scaffold files under <c>docs/examples/provider-template/</c>, keyed by the type
/// names MCP clients pass. One catalog serves the template tool, resource, and prompt so they
/// cannot disagree about which file a type means.
/// </summary>
internal static class ProviderTemplateCatalog
{
    /// <summary>Canonical type names, in the order they are advertised to clients.</summary>
    public static IReadOnlyList<string> Types { get; } =
        ["streaming", "historical", "symbol-search", "factory", "config", "constants"];

    /// <summary>Types that describe a provider class, as opposed to supporting scaffold files.</summary>
    public static IReadOnlyList<string> ProviderTypes { get; } = ["streaming", "historical", "symbol-search"];

    private static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        ["streaming"] = "TemplateMarketDataClient.cs",
        ["historical"] = "TemplateHistoricalDataProvider.cs",
        ["symbol-search"] = "TemplateSymbolSearchProvider.cs",
        ["symbolsearch"] = "TemplateSymbolSearchProvider.cs",
        ["factory"] = "TemplateFactory.cs",
        ["config"] = "TemplateConfig.cs",
        ["constants"] = "TemplateConstants.cs",
    };

    public static bool TryGetFileName(string? type, out string fileName)
    {
        fileName = string.Empty;
        return !string.IsNullOrWhiteSpace(type) && Files.TryGetValue(type.Trim(), out fileName!);
    }
}
