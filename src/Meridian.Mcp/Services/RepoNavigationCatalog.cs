using System.Text.Json;
using System.Text.RegularExpressions;

namespace Meridian.Mcp.Services;

/// <summary>
/// Read-only view of the committed navigation dataset at
/// <c>docs/ai/generated/repo-navigation.json</c>. The generator
/// (<c>build/scripts/docs/generate-ai-navigation.py</c>) is the source of truth; this class
/// never writes the file and never invents entries that are not in it.
/// </summary>
/// <remarks>
/// Scoring mirrors <c>build/scripts/ai/context_budget.py</c> (subsystem keyword hit x3,
/// target-file path prefix +15; route keyword hit x4, +3 when the route belongs to the best
/// subsystem) so the MCP tools and the Python task-context workflow agree on the same request.
/// Matching uses case-insensitive literal words and phrases with ASCII letter and digit boundaries.
/// </remarks>
public sealed class RepoNavigationCatalog(RepoPathService repo)
{
    public const string RelativePath = "docs/ai/generated/repo-navigation.json";
    private readonly object _gate = new();
    // A detached copy of the root, not the pooled JsonDocument: elements already handed to a
    // caller must stay readable after a regenerated file replaces the cached dataset.
    private (DateTime StampUtc, JsonElement Root)? _cache;

    public string FullPath => Path.Combine(repo.Root, "docs", "ai", "generated", "repo-navigation.json");

    /// <summary>Loads the dataset, or returns an explanation of why it is unavailable.</summary>
    public bool TryLoad(out JsonElement root, out string error)
    {
        root = default;
        error = string.Empty;
        var path = FullPath;
        if (!File.Exists(path))
        {
            error = $"Navigation dataset `{RelativePath}` was not found. Run the generator command in " +
                    "`docs/ai/navigation/README.md#refreshing-the-repo-map`; no navigation answer was produced.";
            return false;
        }

        var stamp = File.GetLastWriteTimeUtc(path);
        lock (_gate)
        {
            if (_cache is { } cached && cached.StampUtc == stamp)
            {
                root = cached.Root;
                return true;
            }

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = $"Navigation dataset `{RelativePath}` is not a JSON object; no navigation answer was produced.";
                    return false;
                }

                root = document.RootElement.Clone();
                _cache = (stamp, root);
                return true;
            }
            catch (JsonException ex)
            {
                error = $"Navigation dataset `{RelativePath}` is not valid JSON ({ex.Message}); no navigation answer was produced.";
                return false;
            }
        }
    }

    public static string GeneratedAt(JsonElement root) => Text(root, "generatedAt") ?? "unknown";

    public static IEnumerable<JsonElement> Items(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
            : [];

    public static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static IReadOnlyList<string> Strings(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToArray()
            : [];

    public static int KeywordHits(string textLower, IEnumerable<string> keywords) =>
        keywords.Select(keyword => keyword.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Count(token => token.Length > 0 &&
                Regex.IsMatch(textLower, $"(?<![a-z0-9]){Regex.Escape(token)}(?![a-z0-9])"));

    /// <summary>Subsystem scores for a request, highest first; only positive scores are returned.</summary>
    public static IReadOnlyList<(JsonElement Subsystem, int Score)> ScoreSubsystems(
        JsonElement root, string task, IReadOnlyList<string> targetFiles)
    {
        var taskLower = task.ToLowerInvariant();
        var targets = targetFiles.Select(NormalizePath).Where(path => path.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        var scored = new List<(JsonElement, int)>();
        foreach (var subsystem in Items(root, "subsystems"))
        {
            if (Text(subsystem, "id") is null)
                continue;

            var score = KeywordHits(taskLower, Strings(subsystem, "keywords")) * 3;
            var prefixes = Strings(subsystem, "projectPaths")
                .Concat(Strings(subsystem, "keyContracts"))
                .Concat(Strings(subsystem, "entrypoints"))
                .Select(NormalizePath)
                .Where(path => path.Length > 0)
                .ToArray();
            foreach (var target in targets)
            {
                if (prefixes.Any(prefix => target == prefix || target.StartsWith(prefix + "/", StringComparison.Ordinal)))
                    score += 15;
            }

            if (score > 0)
                scored.Add((subsystem, score));
        }

        // Stable order on ties keeps the first-declared subsystem first, as Python's max() does.
        return scored.Select((entry, index) => (entry, index))
            .OrderByDescending(pair => pair.entry.Item2).ThenBy(pair => pair.index)
            .Select(pair => pair.entry).ToArray();
    }

    /// <summary>Task-route scores for a request, highest first; only positive scores are returned.</summary>
    public static IReadOnlyList<(JsonElement Route, int Score)> ScoreRoutes(
        JsonElement root, string task, string? subsystemId, IReadOnlyList<string>? targetFiles = null)
    {
        var taskLower = task.ToLowerInvariant();
        var targets = (targetFiles ?? []).Select(NormalizePath).Where(path => path.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        var projectPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in Items(root, "projects").Concat(Items(root, "projectIndex")))
        {
            if (Text(project, "name") is { } name && Text(project, "path") is { } path)
                projectPaths.TryAdd(name, path);
        }

        var scored = new List<(JsonElement, int)>();
        foreach (var route in Items(root, "taskRoutes"))
        {
            if (Text(route, "id") is null)
                continue;

            // A route needs evidence of its own: a keyword, a target under one of its startPaths, or
            // a target under one of its start projects when it also claims the chosen subsystem.
            // Sharing the subsystem alone is not evidence; several routes share one subsystem, and
            // the first declared used to win (a WPF file got the browser route).
            var keywordHits = KeywordHits(taskLower, Strings(route, "keywords"));
            var claimsSubsystem = subsystemId is not null &&
                Strings(route, "subsystems").Contains(subsystemId, StringComparer.Ordinal);
            var pathHits = TargetsUnder(targets, Strings(route, "startPaths"));
            var projectHits = TargetsUnder(targets, Strings(route, "startProjects")
                .Where(projectPaths.ContainsKey).Select(name => projectPaths[name]));
            if (keywordHits == 0 && pathHits == 0 && !(claimsSubsystem && projectHits > 0))
                continue;

            scored.Add((route, keywordHits * 4 + pathHits * 6 + projectHits * 2 + (claimsSubsystem ? 3 : 0)));
        }

        return scored.Select((entry, index) => (entry, index))
            .OrderByDescending(pair => pair.entry.Item2).ThenBy(pair => pair.index)
            .Select(pair => pair.entry).ToArray();
    }

    private static int TargetsUnder(IReadOnlyList<string> targets, IEnumerable<string> paths)
    {
        var prefixes = paths.Select(NormalizePath).Where(path => path.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        return targets.Count(target => prefixes.Any(prefix =>
            target == prefix || target.StartsWith(prefix + "/", StringComparison.Ordinal)));
    }

    /// <summary>Normalizes repository-relative paths and returns an empty string for invalid paths.</summary>
    public static string NormalizePath(string? path)
    {
        var normalized = path?.Trim().Replace('\\', '/') ?? string.Empty;
        if (normalized.StartsWith("//", StringComparison.Ordinal) || normalized.Contains('\0'))
            return string.Empty;

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part != ".").ToArray();
        if (parts.Length == 0 || parts.Contains("..", StringComparer.Ordinal))
            return string.Empty;
        if (parts[0].Length >= 2 && char.IsAsciiLetter(parts[0][0]) && parts[0][1] == ':')
            return string.Empty;

        return string.Join('/', parts);
    }
}
