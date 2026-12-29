using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Mcp;

/// <summary>
/// The MCP surface the host serves, in one place so tests can run the same tools, prompts,
/// resources and filters over an in-memory transport.
/// </summary>
public static class McpServerComposition
{
    /// <summary>
    /// The tool classes the analyst profile offers. A new class stays out of that profile until it is
    /// listed here, so a repository tool cannot reach an analyst by being added to the assembly.
    /// </summary>
    internal static readonly IEnumerable<Type> ProductReadTools =
    [
        typeof(CapabilityTools),
        typeof(LedgerTools),
        typeof(OperationsTools),
        typeof(PaperSessionTools),
        typeof(PortfolioTools),
        typeof(StrategyRunTools)
    ];

    /// <summary>Registers the services the profile's tools need, and no others.</summary>
    public static IServiceCollection AddMeridianMcpServices(this IServiceCollection services, McpProfile profile)
    {
        services.AddSingleton(_ => LedgerApiClient.CreateHttpClient());
        // Credential settings are evaluated only when a ledger read is invoked; other MCP tools do not
        // require an operator session. Session/tenant authority remains with the API's existing login flow.
        services.AddSingleton(sp => new LedgerApiClient(sp.GetRequiredService<HttpClient>()));

        if (profile == McpProfile.Developer)
        {
            services.AddSingleton<RepoPathService>();
            // Shared across tool invocations so apply_repo_edit can see the plans preview_repo_edit recorded.
            services.AddSingleton<RepoEditPlanRegistry>();
            services.AddSingleton<RepoNavigationCatalog>();
        }

        return services;
    }

    /// <summary>
    /// Registers the profile's tools, prompts and resources and the tool failure filter. The analyst
    /// profile has no prompts or resources: every one of them serves repository content.
    /// </summary>
    public static IMcpServerBuilder WithMeridianSurface(
        this IMcpServerBuilder builder, McpProfile profile = McpProfile.Developer)
    {
        if (profile == McpProfile.Developer)
        {
            var assembly = typeof(McpServerComposition).Assembly;
            builder
                .WithToolsFromAssembly(assembly)
                .WithPromptsFromAssembly(assembly)
                .WithResourcesFromAssembly(assembly);
        }
        else
        {
            // The IEnumerable<Type> overload; a list type would bind to the one that registers a single instance.
            builder.WithTools(ProductReadTools);
        }

        // Refused arguments and a missing workstation session reach the caller with their explanation.
        return builder.WithRequestFilters(filters => filters.AddCallToolFilter(ToolFailureFilter.Explain));
    }
}
