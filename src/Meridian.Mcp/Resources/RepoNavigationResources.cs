namespace Meridian.Mcp.Resources;

/// <summary>
/// Exposes the committed navigation dataset as MCP resources: the full JSON catalog and a
/// condensed Markdown orientation view.
/// </summary>
[McpServerResourceType]
public sealed class RepoNavigationResources(RepoNavigationCatalog catalog)
{
    [McpServerResource(UriTemplate = "mdc://repo-navigation/catalog", Name = "repo_navigation_catalog",
        Title = "Repository Navigation Catalog",
        MimeType = "application/json")]
    [Description("Full generated navigation dataset (subsystems, projects, task routes, dependency edges). Large; prefer route_task or the quick-start view.")]
    public string GetCatalog()
    {
        if (!catalog.TryLoad(out _, out var error))
            return error;
        return File.ReadAllText(catalog.FullPath);
    }

    [McpServerResource(UriTemplate = "mdc://repo-navigation/quick-start", Name = "repo_navigation_quick_start",
        Title = "Repository Navigation Quick Start",
        MimeType = "text/markdown")]
    [Description("Condensed orientation: each subsystem with its projects, and each task route with its start projects, first doc and recommended skill.")]
    public string GetQuickStart()
    {
        if (!catalog.TryLoad(out var root, out var error))
            return "# Repository Navigation Quick Start\n\n" + error;

        var sb = new StringBuilder();
        sb.AppendLine("# Repository Navigation Quick Start");
        sb.AppendLine($"_Source: `{RepoNavigationCatalog.RelativePath}`, generated {RepoNavigationCatalog.GeneratedAt(root)}._");
        sb.AppendLine();
        sb.AppendLine("## Subsystems");
        foreach (var subsystem in RepoNavigationCatalog.Items(root, "subsystems"))
        {
            sb.AppendLine($"- **{RepoNavigationCatalog.Text(subsystem, "title")}** (`{RepoNavigationCatalog.Text(subsystem, "id")}`): " +
                string.Join(", ", RepoNavigationCatalog.Strings(subsystem, "projects")));
        }

        sb.AppendLine();
        sb.AppendLine("## Task routes");
        sb.AppendLine("| Route | Start projects | Read first | Skill |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var route in RepoNavigationCatalog.Items(root, "taskRoutes"))
        {
            var firstDoc = RepoNavigationCatalog.Strings(route, "authoritativeDocs").FirstOrDefault() ?? "";
            sb.AppendLine($"| `{RepoNavigationCatalog.Text(route, "id")}` | {string.Join(", ", RepoNavigationCatalog.Strings(route, "startProjects"))} | {firstDoc} | {RepoNavigationCatalog.Text(route, "recommendedSkill")} |");
        }

        sb.AppendLine();
        sb.AppendLine("Use `route_task` with the task text for a scored route, `find_related_projects` before changing a shared contract.");
        return sb.ToString();
    }
}
