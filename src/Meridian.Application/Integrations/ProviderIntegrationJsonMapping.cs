using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.Integrations;

namespace Meridian.Application.Integrations;

/// <summary>
/// The single owner of how a provider JSON payload is read into records and how one record is
/// mapped onto canonical target fields.
/// </summary>
/// <remarks>
/// The REST dry run, quarantine replay, sync orchestration, and run-completeness checks all walk the
/// same payloads. A replayed record must resolve the same source paths and land on the same target
/// paths as the run that first received it, so the path rules live here once. Field coercion stays in
/// <see cref="ProviderIntegrationFieldTransforms"/>.
/// <para>
/// <see cref="ProviderIntegrationSchemaDriftService"/> resolves wildcard paths and keeps its own
/// reader on purpose: drift detection fans out across array elements, mapping does not.
/// </para>
/// </remarks>
internal static class ProviderIntegrationJsonMapping
{
    /// <summary>Strips the <c>$.</c> or <c>$['...']</c> root notation from a source path.</summary>
    public static string NormalizeSourcePath(string sourcePath)
    {
        var normalized = sourcePath.Trim();
        if (normalized.StartsWith("$.", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized.StartsWith("$['", StringComparison.Ordinal) &&
            normalized.EndsWith("']", StringComparison.Ordinal))
        {
            normalized = normalized[3..^2];
        }

        return normalized;
    }

    /// <summary>
    /// Returns the records at <paramref name="recordsPath"/>: the elements of an array, a single
    /// object as one record, or nothing when the path is absent or holds a scalar.
    /// </summary>
    public static IReadOnlyList<JsonElement> ExtractRecords(JsonElement responseBody, string recordsPath)
    {
        if (string.IsNullOrWhiteSpace(recordsPath) ||
            StringComparer.Ordinal.Equals(recordsPath.Trim(), "$"))
        {
            if (responseBody.ValueKind == JsonValueKind.Array)
            {
                return responseBody.EnumerateArray().Select(record => record.Clone()).ToArray();
            }

            return responseBody.ValueKind == JsonValueKind.Object ? [responseBody.Clone()] : [];
        }

        var current = responseBody;
        foreach (var part in NormalizeSourcePath(recordsPath).Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current.ValueKind != JsonValueKind.Object ||
                !current.TryGetProperty(part, out current))
            {
                return [];
            }
        }

        if (current.ValueKind == JsonValueKind.Array)
        {
            return current.EnumerateArray().Select(record => record.Clone()).ToArray();
        }

        return current.ValueKind == JsonValueKind.Object ? [current.Clone()] : [];
    }

    /// <summary>
    /// Reads a scalar at <paramref name="sourcePath"/> as text. Numbers keep their raw provider
    /// text so no precision is lost before decimal parsing; objects, arrays, and null read as absent.
    /// </summary>
    public static string? ReadJsonString(JsonElement root, string sourcePath)
    {
        var current = root;
        foreach (var part in NormalizeSourcePath(sourcePath).Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current.ValueKind != JsonValueKind.Object ||
                !current.TryGetProperty(part, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => null
        };
    }

    /// <summary>Whether a mapped record holds a non-blank value at a dotted target field.</summary>
    public static bool HasJsonPath(JsonObject root, string targetField)
    {
        JsonNode? current = root;
        foreach (var part in targetField.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current is not JsonObject currentObject ||
                !currentObject.TryGetPropertyValue(part, out current) ||
                current is null)
            {
                return false;
            }
        }

        return current switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) => !string.IsNullOrWhiteSpace(text),
            _ => true
        };
    }

    /// <summary>
    /// Writes a transformed value at a dotted target field, creating intermediate objects. Decimals
    /// and booleans keep their JSON type; any other value is written as its text.
    /// </summary>
    public static void SetJsonPath(JsonObject root, string targetField, object value)
    {
        var parts = targetField.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return;
        }

        var current = root;
        for (var index = 0; index < parts.Length - 1; index++)
        {
            if (current[parts[index]] is not JsonObject child)
            {
                child = [];
                current[parts[index]] = child;
            }

            current = child;
        }

        current[parts[^1]] = value switch
        {
            decimal decimalValue => JsonValue.Create(decimalValue),
            bool boolValue => JsonValue.Create(boolValue),
            JsonNode nodeValue => nodeValue.DeepClone(),
            _ => JsonValue.Create(value.ToString())
        };
    }

    /// <summary>
    /// Maps one provider JSON record onto canonical target fields, recording
    /// <c>source.required.missing</c> for a required mapping with no value.
    /// </summary>
    /// <remarks>
    /// Value precedence per mapping is constant, then source path, then default. The manual CSV
    /// path maps columns instead of JSON paths and words its issue for columns, so it keeps its own
    /// record walk and shares only the transforms and the target writer.
    /// </remarks>
    public static JsonObject MapJsonRecord(
        JsonElement record,
        IReadOnlyList<FieldMappingDto> mappings,
        List<ValidationIssueDto> issues)
    {
        var mapped = new JsonObject();
        foreach (var mapping in mappings)
        {
            var value = ResolveMappedValue(record, mapping);
            if (string.IsNullOrWhiteSpace(value))
            {
                if (mapping.Required)
                {
                    issues.Add(new ValidationIssueDto(
                        "source.required.missing",
                        ProviderIntegrationIssueSeverityDto.Critical,
                        $"Required source path '{mapping.SourcePath}' is blank or missing.",
                        mapping.TargetField,
                        "Map a populated provider response field, provide a constant, or configure a default value."));
                }

                continue;
            }

            var transformed = ProviderIntegrationFieldTransforms.Apply(
                value,
                mapping,
                path => ReadJsonString(record, path),
                issues);
            if (transformed is not null)
            {
                SetJsonPath(mapped, mapping.TargetField, transformed);
            }
        }

        return mapped;
    }

    private static string? ResolveMappedValue(JsonElement record, FieldMappingDto mapping)
    {
        if (!string.IsNullOrWhiteSpace(mapping.ConstantValue))
        {
            return mapping.ConstantValue;
        }

        var value = ReadJsonString(record, mapping.SourcePath);
        return string.IsNullOrWhiteSpace(value) ? mapping.DefaultValue : value;
    }
}
