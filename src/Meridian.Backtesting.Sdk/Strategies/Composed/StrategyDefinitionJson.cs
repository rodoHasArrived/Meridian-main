using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>Reads and writes <see cref="StrategyDefinition"/> as JSON.</summary>
/// <remarks>
/// Property names are camelCase and matched case-insensitively; comments and trailing commas
/// are accepted so a definition can be annotated by hand. A property the model does not know
/// is an error rather than being ignored, so a misspelt setting cannot silently fall back to
/// its default.
/// </remarks>
public static class StrategyDefinitionJson
{
    /// <summary>Parses a definition.</summary>
    /// <exception cref="StrategyDefinitionException">The text is not a valid definition document.</exception>
    public static StrategyDefinition Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            return JsonSerializer.Deserialize(json, StrategyDefinitionJsonContext.Default.StrategyDefinition)
                ?? throw new StrategyDefinitionException("The strategy definition is empty.");
        }
        catch (JsonException ex)
        {
            throw new StrategyDefinitionException($"The strategy definition is not valid JSON for this model: {ex.Message}");
        }
    }

    /// <summary>Writes validation findings as JSON, for a builder UI or an API response.</summary>
    public static string Serialize(IReadOnlyList<StrategyDefinitionDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        return JsonSerializer.Serialize(diagnostics, StrategyDefinitionJsonContext.Default.IReadOnlyListStrategyDefinitionDiagnostic);
    }

    /// <summary>Writes the builder catalog as JSON.</summary>
    public static string Serialize(StrategyBuilderCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return JsonSerializer.Serialize(catalog, StrategyDefinitionJsonContext.Default.StrategyBuilderCatalog);
    }

    /// <summary>
    /// Writes a definition as indented JSON. The expression semantics version is written in its
    /// canonical form (absent for <c>builder-v1</c>), so the text, and every revision and
    /// research identity hashed from it, depends on the semantics rather than on how it was spelt.
    /// </summary>
    public static string Serialize(StrategyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var semantics = StrategyExpressionSemanticsVersion.Canonical(definition.ExpressionSemantics);
        if (!string.Equals(semantics, definition.ExpressionSemantics, StringComparison.Ordinal))
            definition = definition with { ExpressionSemantics = semantics };
        return JsonSerializer.Serialize(definition, StrategyDefinitionJsonContext.Default.StrategyDefinition);
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true,
    UseStringEnumConverter = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(StrategyDefinition))]
[JsonSerializable(typeof(StrategyBuilderCatalog))]
[JsonSerializable(typeof(IReadOnlyList<StrategyDefinitionDiagnostic>))]
internal sealed partial class StrategyDefinitionJsonContext : JsonSerializerContext;
