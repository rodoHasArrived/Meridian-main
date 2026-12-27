using System.Text.Json;

namespace Meridian.Mcp.Tools;

/// <summary>
/// Read-only repository orientation over the committed navigation dataset
/// (<c>docs/ai/generated/repo-navigation.json</c>). Every answer names the dataset's
/// <c>generatedAt</c> stamp so callers can judge freshness, and a request with no match says
/// so instead of guessing.
/// </summary>
[McpServerToolType]
public sealed class RepoNavigationTools(RepoNavigationCatalog catalog)
{
    internal const int MaxQueryLength = 2000;
    private const int MaxTargetFiles = 50;
    private const int MaxListed = 8;

    [McpServerTool(Name = "route_task", ReadOnly = true, Idempotent = true)]
    [Description("Route a development task to its owning subsystem, task route, start projects, authoritative docs and recommended skill, from the generated navigation dataset. Matching uses literal words and phrases. Name the domain terms (e.g. 'backfill provider rate limit') and read the returned docs before editing.")]
    public string RouteTask(
        [Description("The task in plain words, up to 2000 characters.")] string task,
        [Description("Optional repository-relative paths the task will touch. Each distinct path inside a subsystem's projects adds strong evidence for it.")] string[]? targetFiles = null,
        CancellationToken ct = default)
    {
        if (Validate(task, "task") is { } invalid)
            return invalid;
        if (targetFiles is { Length: > MaxTargetFiles })
            return $"Too many target files ({targetFiles.Length}); pass at most {MaxTargetFiles}.";
        if (!catalog.TryLoad(out var root, out var error))
            return error;

        ct.ThrowIfCancellationRequested();
        var subsystems = RepoNavigationCatalog.ScoreSubsystems(root, task, targetFiles ?? []);
        var bestSubsystemId = subsystems.Count > 0 ? RepoNavigationCatalog.Text(subsystems[0].Subsystem, "id") : null;
        var routes = RepoNavigationCatalog.ScoreRoutes(root, task, bestSubsystemId, targetFiles ?? []);

        var sb = Header("Task route", root);
        if (subsystems.Count == 0 && routes.Count == 0)
        {
            sb.AppendLine("No subsystem or task route matched. Nothing was inferred.");
            sb.AppendLine();
            sb.AppendLine("Next: call `find_subsystem` with a narrower domain term, or read `mdc://repo-navigation/quick-start`.");
            return sb.ToString();
        }

        if (subsystems.Count > 0)
        {
            var (best, score) = subsystems[0];
            sb.AppendLine($"**Subsystem:** {Title(best)} (`{RepoNavigationCatalog.Text(best, "id")}`, score {score})");
            if (subsystems.Count > 1)
                sb.AppendLine($"Also matched: {string.Join(", ", subsystems.Skip(1).Take(3).Select(s => $"`{RepoNavigationCatalog.Text(s.Subsystem, "id")}` ({s.Score})"))}");
            sb.AppendLine();
        }

        if (routes.Count == 0)
        {
            sb.AppendLine("No task route matched; use the subsystem's projects and `find_authoritative_docs`.");
            return sb.ToString();
        }

        var (route, routeScore) = routes[0];
        sb.AppendLine($"**Route:** {Title(route)} (`{RepoNavigationCatalog.Text(route, "id")}`, score {routeScore})");
        if (RepoNavigationCatalog.Text(route, "description") is { } description)
            sb.AppendLine(description);
        sb.AppendLine();
        List(sb, "Start projects", RepoNavigationCatalog.Strings(route, "startProjects"));
        List(sb, "Start paths", RepoNavigationCatalog.Strings(route, "startPaths").Select(path => $"`{path}`").ToArray());
        // Start symbols are objects (name, path, reason) in the catalog, not strings.
        List(sb, "Start symbols", RepoNavigationCatalog.Items(route, "startSymbols")
            .Where(symbol => RepoNavigationCatalog.Text(symbol, "name") is not null)
            .Select(symbol => $"`{RepoNavigationCatalog.Text(symbol, "name")}` (`{RepoNavigationCatalog.Text(symbol, "path")}`) — {RepoNavigationCatalog.Text(symbol, "reason")}")
            .ToArray());
        List(sb, "Read first", RepoNavigationCatalog.Strings(route, "authoritativeDocs"));
        if (RepoNavigationCatalog.Text(route, "recommendedSkill") is { } skill)
            sb.AppendLine($"**Recommended skill:** `{skill}`");
        if (RepoNavigationCatalog.Text(route, "recommendedAgent") is { } agent)
            sb.AppendLine($"**Recommended agent:** `{agent}`");
        if (routes.Count > 1)
            sb.AppendLine($"\nOther routes: {string.Join(", ", routes.Skip(1).Take(3).Select(r => $"`{RepoNavigationCatalog.Text(r.Route, "id")}` ({r.Score})"))}");
        return sb.ToString();
    }

    [McpServerTool(Name = "find_subsystem", ReadOnly = true, Idempotent = true)]
    [Description("Match a topic (e.g. 'ledger', 'wpf', 'backfill') to Meridian subsystems with their projects and key contracts, highest keyword score first.")]
    public string FindSubsystem(
        [Description("Topic or domain term, up to 2000 characters.")] string topic,
        CancellationToken ct = default)
    {
        if (Validate(topic, "topic") is { } invalid)
            return invalid;
        if (!catalog.TryLoad(out var root, out var error))
            return error;

        ct.ThrowIfCancellationRequested();
        var matches = RepoNavigationCatalog.ScoreSubsystems(root, topic, []);
        var sb = Header("Subsystems", root);
        if (matches.Count == 0)
        {
            sb.AppendLine($"No subsystem keyword matched '{topic.Trim()}'. Known subsystems: " +
                string.Join(", ", RepoNavigationCatalog.Items(root, "subsystems").Select(s => $"`{RepoNavigationCatalog.Text(s, "id")}`")));
            return sb.ToString();
        }

        foreach (var (subsystem, score) in matches.Take(3))
        {
            sb.AppendLine($"### {Title(subsystem)} (`{RepoNavigationCatalog.Text(subsystem, "id")}`, score {score})");
            if (RepoNavigationCatalog.Text(subsystem, "summary") is { } summary)
                sb.AppendLine(summary);
            List(sb, "Projects", RepoNavigationCatalog.Strings(subsystem, "projects"));
            List(sb, "Key contracts", RepoNavigationCatalog.Strings(subsystem, "keyContracts"));
        }

        return sb.ToString();
    }

    [McpServerTool(Name = "find_entrypoints", ReadOnly = true, Idempotent = true)]
    [Description("List the entrypoints, key contracts and related docs recorded for one project (e.g. 'Meridian.Ledger'), plus catalogued symbols that live in it.")]
    public string FindEntrypoints(
        [Description("Exact project name, e.g. 'Meridian.Application'. Case-insensitive.")] string project,
        CancellationToken ct = default)
    {
        if (Validate(project, "project") is { } invalid)
            return invalid;
        if (!catalog.TryLoad(out var root, out var error))
            return error;

        ct.ThrowIfCancellationRequested();
        var name = project.Trim();
        var sb = Header($"Entrypoints for {name}", root);
        var entry = FindProject(root, "projects", name);
        if (entry is null)
        {
            var indexed = FindProject(root, "projectIndex", name);
            sb.AppendLine(indexed is null
                ? $"Project '{name}' is not in the navigation dataset. Check the name with `find_subsystem` or the Project Index in `docs/ai/generated/repo-navigation.md`."
                : $"Project '{RepoNavigationCatalog.Text(indexed.Value, "name")}' exists at `{RepoNavigationCatalog.Text(indexed.Value, "path")}` but has no curated entrypoints. Start from its project file and `find_related_projects`.");
            return sb.ToString();
        }

        var project1 = entry.Value;
        sb.AppendLine($"`{RepoNavigationCatalog.Text(project1, "path")}` — {RepoNavigationCatalog.Text(project1, "summary")}");
        sb.AppendLine();
        List(sb, "Entrypoints", RepoNavigationCatalog.Strings(project1, "entrypoints"));
        List(sb, "Key contracts", RepoNavigationCatalog.Strings(project1, "keyContracts"));
        List(sb, "Related docs", RepoNavigationCatalog.Strings(project1, "relatedDocs"));
        var projectName = RepoNavigationCatalog.Text(project1, "name");
        List(sb, "Catalogued symbols", RepoNavigationCatalog.Items(root, "symbols")
            .Where(symbol => string.Equals(RepoNavigationCatalog.Text(symbol, "project"), projectName, StringComparison.Ordinal))
            .Select(symbol => $"{RepoNavigationCatalog.Text(symbol, "name")} — {RepoNavigationCatalog.Text(symbol, "path")}")
            .ToArray());
        return sb.ToString();
    }

    [McpServerTool(Name = "find_related_projects", ReadOnly = true, Idempotent = true)]
    [Description("Show a project's direct project references and the projects that reference it (its consumers), from the generated dependency graph. Use before changing a shared contract.")]
    public string FindRelatedProjects(
        [Description("Exact project name, e.g. 'Meridian.Contracts'. Case-insensitive.")] string project,
        CancellationToken ct = default)
    {
        if (Validate(project, "project") is { } invalid)
            return invalid;
        if (!catalog.TryLoad(out var root, out var error))
            return error;

        ct.ThrowIfCancellationRequested();
        var indexed = FindProject(root, "projectIndex", project.Trim()) ?? FindProject(root, "projects", project.Trim());
        var sb = Header($"Related projects for {project.Trim()}", root);
        if (indexed is null)
        {
            sb.AppendLine($"Project '{project.Trim()}' is not in the navigation dataset; no dependency edges were inferred.");
            return sb.ToString();
        }

        var name = RepoNavigationCatalog.Text(indexed.Value, "name")!;
        var edges = RepoNavigationCatalog.Items(root, "dependencies").ToArray();
        var references = edges.Where(e => RepoNavigationCatalog.Text(e, "from") == name)
            .Select(e => RepoNavigationCatalog.Text(e, "to")!).Distinct().Order(StringComparer.Ordinal).ToArray();
        var consumers = edges.Where(e => RepoNavigationCatalog.Text(e, "to") == name)
            .Select(e => RepoNavigationCatalog.Text(e, "from")!).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (references.Length == 0)
            references = RepoNavigationCatalog.Strings(indexed.Value, "projectReferences").ToArray();

        sb.AppendLine($"`{RepoNavigationCatalog.Text(indexed.Value, "path")}`");
        sb.AppendLine();
        List(sb, $"References ({references.Length})", references, int.MaxValue);
        List(sb, $"Referenced by ({consumers.Length})", consumers, int.MaxValue);
        if (consumers.Length == 0)
            sb.AppendLine("No catalogued project references this one. Test projects and non-catalogued hosts may still consume it.");
        return sb.ToString();
    }

    [McpServerTool(Name = "find_authoritative_docs", ReadOnly = true, Idempotent = true)]
    [Description("Return the documents to read first for a topic: catalogued documents whose keywords match, plus the authoritative docs of the best-matching task route.")]
    public string FindAuthoritativeDocs(
        [Description("Topic or task in plain words, up to 2000 characters.")] string topic,
        CancellationToken ct = default)
    {
        if (Validate(topic, "topic") is { } invalid)
            return invalid;
        if (!catalog.TryLoad(out var root, out var error))
            return error;

        ct.ThrowIfCancellationRequested();
        var topicLower = topic.ToLowerInvariant();
        var documents = RepoNavigationCatalog.Items(root, "documents")
            .Select(doc => (doc, score: RepoNavigationCatalog.KeywordHits(topicLower, RepoNavigationCatalog.Strings(doc, "keywords"))))
            .Where(pair => pair.score > 0)
            .OrderByDescending(pair => pair.score)
            .Take(MaxListed)
            .ToArray();
        var routes = RepoNavigationCatalog.ScoreRoutes(root, topic, null);

        var sb = Header("Authoritative docs", root);
        if (documents.Length == 0 && routes.Count == 0)
        {
            sb.AppendLine("No catalogued document or task route matched. Start from `docs/README.md`.");
            return sb.ToString();
        }

        foreach (var (doc, score) in documents)
            sb.AppendLine($"- `{RepoNavigationCatalog.Text(doc, "path")}` — {RepoNavigationCatalog.Text(doc, "whenToConsult")} (score {score})");
        if (routes.Count > 0)
        {
            sb.AppendLine();
            List(sb, $"Route `{RepoNavigationCatalog.Text(routes[0].Route, "id")}` reads", RepoNavigationCatalog.Strings(routes[0].Route, "authoritativeDocs"));
        }

        return sb.ToString();
    }

    private static string? Validate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return $"Parameter '{name}' is required.";
        return value.Length > MaxQueryLength
            ? $"Parameter '{name}' is {value.Length} characters; the limit is {MaxQueryLength}."
            : null;
    }

    private static JsonElement? FindProject(JsonElement root, string collection, string name) =>
        RepoNavigationCatalog.Items(root, collection)
            .Where(item => string.Equals(RepoNavigationCatalog.Text(item, "name"), name, StringComparison.OrdinalIgnoreCase))
            .Select(item => (JsonElement?)item)
            .FirstOrDefault();

    private static StringBuilder Header(string title, JsonElement root)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## {title}");
        sb.AppendLine($"_Source: `{RepoNavigationCatalog.RelativePath}`, generated {RepoNavigationCatalog.GeneratedAt(root)}. Verify paths before editing._");
        sb.AppendLine();
        return sb;
    }

    private static string Title(JsonElement element) =>
        RepoNavigationCatalog.Text(element, "title") ?? RepoNavigationCatalog.Text(element, "id") ?? "(untitled)";

    private static void List(StringBuilder sb, string label, IReadOnlyList<string> items, int limit = MaxListed)
    {
        if (items.Count == 0)
            return;
        sb.AppendLine($"**{label}:**");
        foreach (var item in items.Take(limit))
            sb.AppendLine($"- {item}");
        if (items.Count > limit)
            sb.AppendLine($"- … {items.Count - limit} more");
    }
}
