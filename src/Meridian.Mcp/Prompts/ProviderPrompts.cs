using ModelContextProtocol;

namespace Meridian.Mcp.Prompts;

/// <summary>
/// Builds the MCP provider-implementation prompt. The class shape comes from the bundled scaffold
/// for the requested provider type, so the prompt cannot name a base class or attribute the
/// template does not use.
/// </summary>
[McpServerPromptType]
public sealed class ProviderPrompts(RepoPathService repo)
{
    private const int MaxProviderNameLength = 64;
    private const string TemplateDirectory = "docs/examples/provider-template";

    private sealed record ProviderKind(string Interface, string RateLimiting);

    private static readonly Dictionary<string, ProviderKind> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["streaming"] = new(
            "IMarketDataClient",
            "Reconnection and subscription recovery follow the template's base class; streaming clients have no request rate limiter"),
        ["historical"] = new(
            "IHistoricalDataProvider",
            "Rate limiting via `WaitForRateLimitSlotAsync(ct)` before each request, with the limits overridden as in the template"),
        ["symbol-search"] = new(
            "ISymbolSearchProvider",
            "Rate limiting via `RateLimiter.WaitForSlotAsync(ct)` before each request, with the limits overridden as in the template"),
    };

    [McpServerPrompt(Name = "implement_provider")]
    [Description("Context prompt for implementing a new Meridian provider: the class declaration and scaffold for the provider type, the ADRs to read, the provider guide, and a checklist. Fails on an unknown provider type.")]
    public string ImplementProvider(
        [Description("Provider display name, e.g. 'Kraken' or 'Binance'")] string providerName,
        [Description("Provider type: streaming | historical | symbol-search")] string providerType,
        [Description("Brief description of what data this provider supplies")] string description)
    {
        var typeKey = (providerType ?? string.Empty).Trim();
        if (!Kinds.TryGetValue(typeKey, out var kind) || !ProviderTemplateCatalog.TryGetFileName(typeKey, out var templateFile))
        {
            throw PromptText.InvalidArgument(
                $"Unknown provider type '{providerType}'. Use one of: {string.Join(", ", ProviderTemplateCatalog.ProviderTypes)}.");
        }

        var (displayName, className, idSlug) = NormalizeName(providerName);

        var templatePath = Path.Combine(repo.TemplatesPath, templateFile);
        if (!File.Exists(templatePath))
        {
            throw new McpException(
                $"Provider template '{TemplateDirectory}/{templateFile}' was not found, so the class shape cannot be described.");
        }

        var template = File.ReadAllText(templatePath);
        var declaration = ExtractDeclaration(template)
            ?? throw new McpException(
                $"Provider template '{TemplateDirectory}/{templateFile}' no longer declares a 'public sealed class Template…' type.");
        var baseClass = declaration.BaseClass;

        var sb = new StringBuilder();
        sb.AppendLine($"# Implement a new {typeKey.ToLowerInvariant()} provider: {displayName}");
        sb.AppendLine();
        sb.AppendLine($"**Description:** {description}");
        sb.AppendLine();

        sb.AppendLine("## Decision records to read first");
        sb.AppendLine();
        sb.AppendLine("Read each with `get_adr` before writing code:");
        sb.AppendLine();
        sb.AppendLine($"- **ADR-001** — provider abstraction: implement `{kind.Interface}`");
        sb.AppendLine("- **ADR-004** — every `async` method accepts `CancellationToken ct = default` and passes it on");
        sb.AppendLine("- **ADR-005** — attribute-based discovery: keep the attributes the template declares");
        sb.AppendLine("- **ADR-010** — never construct `HttpClient` directly; inject `IHttpClientFactory`");
        sb.AppendLine("- **ADR-023** — whose credentials a host-wide provider may use; read it before wiring stored or tenant credentials");
        sb.AppendLine();

        sb.AppendLine("## Class declaration");
        sb.AppendLine();
        sb.AppendLine($"Taken from `{TemplateDirectory}/{templateFile}` with the provider name substituted:");
        sb.AppendLine();
        PromptText.AppendFenced(sb, Rename(declaration.Text, displayName, className, idSlug), "csharp");
        sb.AppendLine();

        sb.AppendLine($"## Template: `{templateFile}`");
        sb.AppendLine();
        sb.AppendLine($"Copy `{TemplateDirectory}/{templateFile}` to `src/Meridian.Infrastructure/Adapters/{className}/`");
        sb.AppendLine($"and replace every `Template` reference with `{className}`.");
        sb.AppendLine();
        PromptText.AppendFenced(sb, template, "csharp");
        sb.AppendLine();

        if (File.Exists(repo.ProvidersGuideFile))
        {
            sb.AppendLine("## Provider Implementation Guide");
            sb.AppendLine();
            sb.Append(File.ReadAllText(repo.ProvidersGuideFile));
            sb.AppendLine();
        }

        sb.AppendLine("## Implementation Checklist");
        sb.AppendLine();
        sb.AppendLine(baseClass is null
            ? "- [ ] Class is `sealed`"
            : $"- [ ] Class is `sealed` and derives from `{baseClass}`, as the template does");
        sb.AppendLine($"- [ ] Implements `{kind.Interface}` and keeps the template's attributes, with its own id, display name, type, and category");
        sb.AppendLine("- [ ] Every async method has `CancellationToken ct = default` and forwards it to downstream calls");
        sb.AppendLine("- [ ] No credentials in source, logs, or test fixtures; resolve them as `TemplateFactory.cs` does");
        sb.AppendLine("- [ ] HTTP via `IHttpClientFactory` — no direct `HttpClient` construction");
        sb.AppendLine("- [ ] Structured logging with message templates — no string interpolation in log calls");
        sb.AppendLine($"- [ ] {kind.RateLimiting}");
        sb.AppendLine("- [ ] Tests added under `tests/Meridian.Tests/Infrastructure/Providers/` and run with a filter that reports a non-zero test count");
        sb.AppendLine("- [ ] Registered by following the integration checklist at the top of `TemplateFactory.cs` (`get_provider_template` with type `factory`)");
        sb.AppendLine();
        sb.AppendLine("Run `run_provider_audit` after implementation to check compliance.");

        return sb.ToString();
    }

    /// <summary>
    /// Derives the display name, C# identifier, and data-source id from the caller's provider name.
    /// The name is written into a class declaration, so it must reduce to a valid identifier.
    /// </summary>
    private static (string DisplayName, string ClassName, string IdSlug) NormalizeName(string providerName)
    {
        var displayName = (providerName ?? string.Empty).Trim();
        if (displayName.Length is 0 or > MaxProviderNameLength || displayName.Any(char.IsControl))
        {
            throw PromptText.InvalidArgument(
                $"Provider name must be 1 to {MaxProviderNameLength} characters on a single line.");
        }

        var parts = displayName
            .Split(displayName.Where(c => !char.IsAsciiLetterOrDigit(c)).Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries);
        var className = string.Concat(parts.Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
        if (className.Length == 0 || !char.IsAsciiLetter(className[0]))
        {
            throw PromptText.InvalidArgument(
                $"Provider name '{displayName}' must contain ASCII letters or digits and start with a letter, because it becomes a C# class name.");
        }

        return (displayName, className, string.Join('-', parts).ToLowerInvariant());
    }

    /// <summary>
    /// Finds the template's <c>public sealed class Template…</c> line and the attribute lines
    /// directly above it (including indented continuation lines of a multi-line attribute).
    /// </summary>
    private static (string Text, string? BaseClass)? ExtractDeclaration(string template)
    {
        var lines = template.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var classIndex = Array.FindIndex(lines, line => line.StartsWith("public sealed class Template", StringComparison.Ordinal));
        if (classIndex < 0)
            return null;

        var first = classIndex;
        while (first > 0 && (lines[first - 1].StartsWith('[') ||
                             (lines[first - 1].Length > 0 && char.IsWhiteSpace(lines[first - 1][0]) && lines[first - 1].Trim().Length > 0)))
        {
            first--;
        }

        var classLine = lines[classIndex];
        var colon = classLine.IndexOf(':');
        var baseClass = colon < 0
            ? null
            : classLine[(colon + 1)..].Split(',')[0].Trim();

        return (string.Join('\n', lines[first..(classIndex + 1)]), string.IsNullOrEmpty(baseClass) ? null : baseClass);
    }

    private static string Rename(string declaration, string displayName, string className, string idSlug)
    {
        var literalName = displayName.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return declaration
            .Replace("\"template\"", $"\"{idSlug}\"", StringComparison.Ordinal)
            .Replace("\"Template Provider\"", $"\"{literalName}\"", StringComparison.Ordinal)
            .Replace("Template", className, StringComparison.Ordinal);
    }
}
