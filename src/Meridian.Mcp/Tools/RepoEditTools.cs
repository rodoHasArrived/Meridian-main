using System.Diagnostics;
using System.Text.Json;

namespace Meridian.Mcp.Tools;

/// <summary>
/// Exposes scoped repository edit previews and applies saved plans through the deterministic edit tool.
/// </summary>
[McpServerToolType]
public sealed class RepoEditTools(
    RepoPathService repo,
    RepoEditPlanRegistry plans,
    ILogger<RepoEditTools> logger)
{
    private const int TimeoutMs = 120_000;

    [McpServerTool(Name = "preview_repo_edit")]
    [Description("Create a deterministic preview plan for a scoped repository edit. The recipeJson and scope JSON are passed to build/scripts/ai/ai-edit-tool.py; no files are mutated.")]
    public async Task<string> PreviewRepoEditAsync(
        [Description("Recipe JSON with kind, include, exclude, find/replace or anchors, maxFiles, and maxEdits.")] string recipeJson,
        [Description("Scope JSON with paths relative to the repository root, for example {\"paths\":[\"src/Meridian.Mcp\"]}.")] string scope,
        CancellationToken ct = default)
    {
        ValidateJson(recipeJson, nameof(recipeJson));
        ValidateJson(scope, nameof(scope));
        EnsureToolExists();

        var planDirectory = repo.ResolveInsideRoot(Path.Combine(".codex", "tmp", "ai-edit-plans"));
        Directory.CreateDirectory(planDirectory);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
        var planPath = Path.Combine(planDirectory, $"repo-edit-{stamp}-{Guid.NewGuid():N}.json");

        var result = await RunToolAsync(
            "plan",
            args =>
            {
                args.Add("--recipe-json");
                args.Add(recipeJson);
                args.Add("--scope-json");
                args.Add(scope);
                args.Add("--output");
                args.Add(planPath);
                args.Add("--summary");
            },
            ct);

        if (result.ExitCode == 0 && File.Exists(planPath))
            plans.Record(planPath);

        return FormatToolResult("Repository Edit Preview", result, planPath);
    }

    [McpServerTool(Name = "apply_repo_edit")]
    [Description("Apply a repository edit plan that preview_repo_edit wrote in this server session and that is unchanged since. Each plan applies once. ai-edit-tool.py then verifies original SHA-256 hashes and fails on drift.")]
    public async Task<string> ApplyRepoEditAsync(
        [Description("Plan path returned by preview_repo_edit. Must resolve inside the repository root.")] string planPath,
        CancellationToken ct = default)
    {
        EnsureToolExists();
        var safePlanPath = repo.ResolveInsideRoot(planPath);
        if (!File.Exists(safePlanPath))
            return $"Plan file not found inside repository root: {planPath}";

        switch (plans.TryConsume(safePlanPath))
        {
            case PlanCheck.NotPreviewed:
                logger.LogWarning("Refused to apply a repository edit plan that no preview produced in this session.");
                return $"Plan was not produced by preview_repo_edit in this server session, or was already applied: {planPath}. Run preview_repo_edit and apply the plan it returns.";
            case PlanCheck.ChangedSincePreview:
                logger.LogWarning("Refused to apply a repository edit plan that changed after preview.");
                return $"Plan file changed after preview_repo_edit wrote it: {planPath}. Run preview_repo_edit again and apply the new plan.";
        }

        var result = await RunToolAsync(
            "apply",
            args =>
            {
                args.Add("--plan");
                args.Add(safePlanPath);
                args.Add("--summary");
            },
            ct);

        return FormatToolResult("Repository Edit Apply", result, safePlanPath);
    }

    [McpServerTool(Name = "explain_repo_edit_plan")]
    [Description("Summarize an ai-edit-tool.py plan: touched files, edit count, risk flags, and suggested validation. Does not mutate files.")]
    public async Task<string> ExplainRepoEditPlanAsync(
        [Description("Plan path returned by preview_repo_edit. Must resolve inside the repository root.")] string planPath,
        CancellationToken ct = default)
    {
        EnsureToolExists();
        var safePlanPath = repo.ResolveInsideRoot(planPath);
        if (!File.Exists(safePlanPath))
            return $"Plan file not found inside repository root: {planPath}";

        var result = await RunToolAsync(
            "explain",
            args =>
            {
                args.Add("--plan");
                args.Add(safePlanPath);
            },
            ct);

        return FormatToolResult("Repository Edit Plan Explanation", result, safePlanPath);
    }

    private void EnsureToolExists()
    {
        if (!File.Exists(repo.AiEditToolPath))
            throw new FileNotFoundException("AI edit tool was not found.", repo.AiEditToolPath);
    }

    private static void ValidateJson(string value, string name)
    {
        try
        {
            using var _ = JsonDocument.Parse(value);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"{name} must be valid JSON.", name, ex);
        }
    }

    private async Task<ToolRunResult> RunToolAsync(
        string mode,
        Action<ICollection<string>> configureArguments,
        CancellationToken ct)
    {
        logger.LogInformation("Running AI edit tool in {Mode} mode.", mode);

        var psi = new ProcessStartInfo(PythonLauncher.Executable)
        {
            WorkingDirectory = repo.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(repo.AiEditToolPath);
        psi.ArgumentList.Add("--root");
        psi.ArgumentList.Add(repo.Root);
        psi.ArgumentList.Add(mode);
        configureArguments(psi.ArgumentList);

        var processResult = await ToolProcessRunner.RunAsync(
            psi,
            TimeSpan.FromMilliseconds(TimeoutMs),
            ct).ConfigureAwait(false);
        return new ToolRunResult(
            processResult.ExitCode,
            processResult.StandardOutput,
            processResult.StandardError);
    }

    private static string FormatToolResult(string title, ToolRunResult result, string planPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## {title}\n");
        sb.AppendLine($"**Plan path:** `{planPath}`");
        sb.AppendLine($"**Exit code:** {result.ExitCode}\n");

        if (!string.IsNullOrWhiteSpace(result.Stdout))
        {
            sb.AppendLine("### Output\n");
            sb.AppendLine(result.Stdout.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(result.Stderr))
        {
            sb.AppendLine("### Stderr\n```");
            sb.AppendLine(result.Stderr.Trim());
            sb.AppendLine("```");
        }

        return sb.ToString();
    }

    private sealed record ToolRunResult(int ExitCode, string Stdout, string Stderr);
}
