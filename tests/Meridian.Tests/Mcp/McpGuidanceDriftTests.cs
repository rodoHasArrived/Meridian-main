using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Meridian.Mcp.Tools;
using ModelContextProtocol.Server;
using Xunit;

namespace Meridian.Tests.Mcp;

/// <summary>
/// AI guidance must not send assistants to MCP capabilities the repository host does not
/// register. Guards the failure in which navigation skills named kebab-case tools and
/// <c>mdc://repo-navigation/*</c> resources that no class implemented.
/// </summary>
public sealed partial class McpGuidanceDriftTests
{
    private static readonly string[] GuidanceRoots = [".claude", ".codex/skills", ".agents/skills", ".github/agents", "docs/ai/navigation", "src/Meridian.Mcp"];

    [Fact]
    public void EveryMdcUriInGuidance_MatchesARegisteredResource()
    {
        var templates = ResourceTemplates().Select(TemplateToRegex).ToArray();

        var unregistered = GuidanceFiles()
            .SelectMany(file => MdcUri().Matches(File.ReadAllText(file)).Select(match => (file, uri: match.Value.TrimEnd('.', '/'))))
            .Where(hit => !templates.Any(template => template.IsMatch(hit.uri)))
            .Select(hit => $"{Relative(hit.file)}: {hit.uri}")
            .Distinct()
            .ToArray();

        unregistered.Should().BeEmpty("guidance may cite only mdc:// resources that src/Meridian.Mcp registers");
    }

    [Fact]
    public void GuidanceNeverCitesAKebabCaseAliasOfARegisteredTool()
    {
        var tools = ToolNames().ToHashSet(StringComparer.Ordinal);

        var aliases = GuidanceFiles()
            .SelectMany(file => BacktickedKebab().Matches(File.ReadAllText(file))
                .Select(match => match.Groups[1].Value)
                .Where(token => tools.Contains(token.Replace('-', '_')))
                .Select(token => $"{Relative(file)}: `{token}` (registered as `{token.Replace('-', '_')}`)"))
            .Distinct()
            .ToArray();

        aliases.Should().BeEmpty("an assistant calling the kebab-case name gets 'unknown tool'");
    }

    [Fact]
    public void EveryRegisteredTool_IsNamedInTheMcpReadme()
    {
        // Only the ledger, strategy-run and paper-session classes had a README guard; a new
        // operations, portfolio, capability or repository tool could ship with no routing text.
        var readme = File.ReadAllText(Path.Combine(FindRealRepoRoot(), "src/Meridian.Mcp/README.md"));
        var tools = ToolNames().ToArray();

        tools.Should().NotBeEmpty();
        // A tool is cited either bare (`name`) or with its arguments (`name(arg)`).
        tools.Where(name => !readme.Contains($"`{name}`", StringComparison.Ordinal)
                && !readme.Contains($"`{name}(", StringComparison.Ordinal))
            .Should().BeEmpty("src/Meridian.Mcp/README.md is where an assistant learns which tool answers a question");
    }

    [Fact]
    public void McpReadmeRoutingTables_NameOnlyRegisteredTools()
    {
        var readme = File.ReadAllText(Path.Combine(FindRealRepoRoot(), "src/Meridian.Mcp/README.md"));
        var tools = ToolNames().ToHashSet(StringComparer.Ordinal);

        // The second column of every routing table is the tool to call.
        var routed = RoutingTableTool().Matches(readme).Select(match => match.Groups[1].Value).Distinct().ToArray();

        routed.Should().NotBeEmpty("the README routing tables are the tool-selection contract");
        routed.Where(name => !tools.Contains(name)).Should().BeEmpty("a routing row may only send an assistant to a registered tool");
    }

    [Fact]
    public void NavigationMcpSurfaceTable_ListsOnlyRegisteredCapabilities()
    {
        var readme = File.ReadAllText(Path.Combine(FindRealRepoRoot(), "docs/ai/navigation/README.md"));
        var rows = SurfaceRow().Matches(readme).Select(match => (kind: match.Groups[1].Value, name: match.Groups[2].Value)).ToArray();
        var tools = ToolNames().ToHashSet(StringComparer.Ordinal);
        var resources = ResourceTemplates().ToHashSet(StringComparer.Ordinal);

        rows.Should().NotBeEmpty("the MCP Surface table is the navigation capability contract");
        rows.Where(row => row.kind == "Tool" ? !tools.Contains(row.name) : !resources.Contains(row.name))
            .Should().BeEmpty();
        tools.Should().Contain(["route_task", "find_subsystem", "find_entrypoints", "find_related_projects", "find_authoritative_docs"]);
    }

    internal static string FindRealRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Meridian.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate the Meridian repository root.");
    }

    private static IEnumerable<string> GuidanceFiles()
    {
        var root = FindRealRepoRoot();
        return GuidanceRoots.Select(path => Path.Combine(root, path))
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }

    private static IEnumerable<Type> McpTypes() => typeof(AdrTools).Assembly.GetTypes();

    private static IEnumerable<string> ToolNames() =>
        McpTypes().SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>();

    private static IEnumerable<string> ResourceTemplates() =>
        McpTypes().SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(method => method.GetCustomAttribute<McpServerResourceAttribute>()?.UriTemplate)
            .OfType<string>();

    private static Regex TemplateToRegex(string template) =>
        new("^" + Regex.Replace(Regex.Escape(template.TrimEnd('/')), @"\\\{[^}]+}", "[^/]+") + "$");

    private static string Relative(string file) => Path.GetRelativePath(FindRealRepoRoot(), file).Replace('\\', '/');

    [GeneratedRegex(@"mdc://[A-Za-z0-9_\-/.{}]+")]
    private static partial Regex MdcUri();

    [GeneratedRegex(@"`([a-z]+(?:-[a-z]+)+)`")]
    private static partial Regex BacktickedKebab();

    [GeneratedRegex(@"^\|\s*(Tool|Resource)\s*\|\s*`([^`]+)`", RegexOptions.Multiline)]
    private static partial Regex SurfaceRow();

    [GeneratedRegex(@"^\|[^|`]+\|\s*`([a-z][a-z0-9_]*)`\s*\|", RegexOptions.Multiline)]
    private static partial Regex RoutingTableTool();
}
