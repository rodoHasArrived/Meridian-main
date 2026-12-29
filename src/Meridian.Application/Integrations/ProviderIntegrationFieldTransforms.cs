using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.Integrations;

/// <summary>
/// The single owner of provider-integration field coercion: decimal and date parsing, transform
/// parameter lookup, and negative-value sign conditioning.
/// </summary>
/// <remarks>
/// A dry run exists to predict what a real import will do, so the dry-run, REST dry-run, and
/// quarantine-replay paths have to coerce a value identically. Keeping one copy here makes that
/// equivalence structural rather than coincidental, and keeps the operator-visible issue codes and
/// remediation text — which are part of the contract — in one place.
/// </remarks>
internal static class ProviderIntegrationFieldTransforms
{
    /// <summary>
    /// Applies a mapping's transform to one resolved source value. This is the only table of
    /// transform names: every import path dispatches through it, so a manifest transform cannot be
    /// honored by one path and skipped by another.
    /// </summary>
    /// <param name="readConditionValue">
    /// Resolves another field of the same source record, for transforms that depend on one.
    /// </param>
    /// <returns>
    /// The transformed value, or <see langword="null"/> when the value was rejected and an issue was
    /// recorded. A mapping with no transform, or with a name this table does not list, returns the
    /// value unchanged.
    /// </returns>
    public static object? Apply(
        string value,
        FieldMappingDto mapping,
        Func<string, string?> readConditionValue,
        List<ValidationIssueDto> issues)
    {
        // Read the stated unit before any transform can upper-case GBp to GBP. One mapped currency covers
        // amounts mapped separately, so a minor unit is refused and never converted. A security's own
        // listing currency covers no amount, so there pence is kept as GBX, as in every Security Master import.
        if (mapping.TargetField.EndsWith("currency", StringComparison.OrdinalIgnoreCase))
        {
            var isListing = mapping.Capability == ProviderCapabilityKindDto.SecurityReferenceData
                && mapping.TargetField.Equals("security.currency", StringComparison.OrdinalIgnoreCase);
            string? code, refusal;
            if (isListing
                ? !ProviderCurrencyCodes.TryNormalize(value, out code, out refusal)
                : !ProviderCurrencyCodes.TryNormalizeMajorUnit(value, out code, out refusal))
            {
                issues.Add(new ValidationIssueDto(
                    "currency.minor-unit",
                    ProviderIntegrationIssueSeverityDto.Critical,
                    refusal!,
                    mapping.TargetField,
                    "Have the provider state amounts and currency in the major unit, then import again."));
                return null;
            }
            if (code == ProviderCurrencyCodes.PenceSterling)
                return code;
        }

        var transformType = mapping.Transform?.Type.Trim();
        if (string.IsNullOrWhiteSpace(transformType))
        {
            return value;
        }

        return transformType.ToLowerInvariant() switch
        {
            "trim" => value.Trim(),
            "uppercase" or "trimuppercase" => value.Trim().ToUpperInvariant(),
            "lowercase" or "trimlowercase" => value.Trim().ToLowerInvariant(),
            "decimal" or "decimalparsing" => ParseDecimal(value, mapping.TargetField, issues),
            "boolean" => ParseBoolean(value, mapping.TargetField, issues),
            "json" => ParseJson(value, mapping.TargetField, issues),
            "signedamount" => ParseSignedAmount(value, mapping, readConditionValue, issues),
            "date" or "dateparsing" or "isodate" => ParseDate(value, mapping.TargetField, issues),
            "enum" or "enummapping" => MapEnum(value, mapping, issues),
            _ => value
        };
    }

    /// <summary>
    /// Maps a provider value through the transform's parameters, trying the trimmed value and then
    /// its upper-case form, and recording <c>transform.enum.unmapped</c> when neither is listed.
    /// </summary>
    public static object? MapEnum(string value, FieldMappingDto mapping, List<ValidationIssueDto> issues)
    {
        var normalized = value.Trim();
        if (mapping.Transform?.Parameters.TryGetValue(normalized, out var mapped) == true ||
            mapping.Transform?.Parameters.TryGetValue(normalized.ToUpperInvariant(), out mapped) == true)
        {
            return mapped;
        }

        issues.Add(new ValidationIssueDto(
            "transform.enum.unmapped",
            ProviderIntegrationIssueSeverityDto.Critical,
            $"Value '{value}' is not mapped to an allowed canonical value.",
            mapping.TargetField,
            "Add this provider value to the enum mapping before activation."));
        return null;
    }

    public static object? ParseBoolean(string value, string targetField, List<ValidationIssueDto> issues)
    {
        if (bool.TryParse(value.Trim(), out var parsed))
            return parsed;
        issues.Add(new("transform.boolean.invalid", ProviderIntegrationIssueSeverityDto.Critical,
            "Boolean values must explicitly be true or false.", targetField, "Supply the declared source convention."));
        return null;
    }

    public static object? ParseJson(string value, string targetField, List<ValidationIssueDto> issues)
    {
        try
        {
            var parsed = JsonNode.Parse(value);
            if (parsed is JsonObject or JsonArray)
                return parsed;
        }
        catch (JsonException) { }
        issues.Add(new("transform.json.invalid", ProviderIntegrationIssueSeverityDto.Critical,
            "Structured contractual fields require a JSON object or array.", targetField,
            "Supply retained contractual terms without converting them to a scalar string."));
        return null;
    }
    /// <summary>
    /// Parses a provider value as a decimal, recording <c>transform.decimal.invalid</c> when it
    /// cannot be coerced.
    /// </summary>
    /// <remarks>
    /// Commas are stripped as thousands separators and the value is parsed invariant-culture. That
    /// means a European-formatted number (<c>1.234,56</c>) is read as <c>1.23456</c> rather than
    /// rejected. This is existing behavior, preserved deliberately here so the decision lives in one
    /// place; see the tests for the cases it pins.
    /// </remarks>
    public static object? ParseDecimal(string value, string targetField, List<ValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);

        var normalized = value.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        if (decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        issues.Add(new ValidationIssueDto(
            "transform.decimal.invalid",
            ProviderIntegrationIssueSeverityDto.Critical,
            $"Value '{value}' could not be parsed as a decimal.",
            targetField,
            "Confirm the source number format or choose the correct decimal parsing transform."));
        return null;
    }

    /// <summary>
    /// Parses a provider value as a date and renders it as <c>yyyy-MM-dd</c> UTC, recording
    /// <c>transform.date.invalid</c> when it cannot be coerced.
    /// </summary>
    public static object? ParseDate(string value, string targetField, List<ValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        issues.Add(new ValidationIssueDto(
            "transform.date.invalid",
            ProviderIntegrationIssueSeverityDto.Critical,
            $"Value '{value}' could not be parsed as a date.",
            targetField,
            "Confirm the provider date format or choose the correct date parsing transform."));
        return null;
    }

    /// <summary>Reads one transform parameter off a field mapping, or <see langword="null"/>.</summary>
    public static string? GetTransformParameter(FieldMappingDto mapping, string key)
        => mapping.Transform?.Parameters.TryGetValue(key, out var value) == true ? value : null;

    /// <summary>Splits a comma-separated transform parameter into its trimmed, non-empty entries.</summary>
    public static IReadOnlyList<string> SplitTransformList(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Parses a decimal and flips its sign to negative when the mapping's condition field holds one
    /// of the configured <c>negativeValues</c>.
    /// </summary>
    /// <param name="readConditionValue">
    /// Resolves the condition field from the caller's record shape. This is the only genuine
    /// difference between the CSV-backed and JSON-backed callers: CSV looks the column up in a
    /// dictionary after normalizing the path, JSON reads it out of a <c>JsonElement</c>.
    /// </param>
    public static object? ParseSignedAmount(
        string value,
        FieldMappingDto mapping,
        Func<string, string?> readConditionValue,
        List<ValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(readConditionValue);

        var parsed = ParseDecimal(value, mapping.TargetField, issues);
        if (parsed is not decimal amount)
        {
            return null;
        }

        var conditionPath = GetTransformParameter(mapping, "conditionSourcePath")
            ?? GetTransformParameter(mapping, "conditionColumn");
        if (string.IsNullOrWhiteSpace(conditionPath))
        {
            return amount;
        }

        var conditionValue = readConditionValue(conditionPath);
        if (string.IsNullOrWhiteSpace(conditionValue))
        {
            return amount;
        }

        var negativeValues = SplitTransformList(GetTransformParameter(mapping, "negativeValues"));
        return negativeValues.Contains(conditionValue.Trim(), StringComparer.OrdinalIgnoreCase)
            ? -Math.Abs(amount)
            : amount;
    }
}
