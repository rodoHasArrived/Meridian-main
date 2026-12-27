using Meridian.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Mcp;

/// <summary>
/// The MCP surface the host serves, in one place so tests can run the same tools, prompts,
/// resources and filters over an in-memory transport.
/// </summary>
public static class McpServerComposition
{
    /// <summary>Registers every tool, prompt and resource in this assembly and the tool failure filter.</summary>
    public static IMcpServerBuilder WithMeridianSurface(this IMcpServerBuilder builder)
    {
        var assembly = typeof(McpServerComposition).Assembly;
        return builder
            .WithToolsFromAssembly(assembly)
            .WithPromptsFromAssembly(assembly)
            .WithResourcesFromAssembly(assembly)
            // Refused arguments and a missing workstation session reach the caller with their explanation.
            .WithRequestFilters(filters => filters.AddCallToolFilter(ToolFailureFilter.Explain));
    }
}
