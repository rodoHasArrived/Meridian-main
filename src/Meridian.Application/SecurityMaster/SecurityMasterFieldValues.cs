using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

/// <summary>Reads persisted Security Master fields with the same path and value conventions used for conflict review.</summary>
public static class SecurityMasterFieldValues
{
    internal static string? WinningSource(JsonElement? provenance)
        => provenance is { ValueKind: JsonValueKind.Object } root
           && TryGetPropertyCaseInsensitive(root, "sourceSystem", out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static string? ExtractCurrentFieldValue(
        string fieldPath,
        SecurityDetailDto detail,
        SecurityEconomicDefinitionRecord? economic,
        TradingParametersDto? trading)
    {
        if (string.IsNullOrWhiteSpace(fieldPath))
        {
            return null;
        }

        var segments = fieldPath
            .Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        if (segments[0].Equals("Identifiers", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length == 1 || segments[1].Equals("Primary", StringComparison.OrdinalIgnoreCase))
            {
                return detail.Identifiers.FirstOrDefault(static identifier => identifier.IsPrimary)?.Value
                    ?? detail.Identifiers.FirstOrDefault()?.Value;
            }

            var kindSegment = segments[1];
            var identifier = detail.Identifiers.FirstOrDefault(identifier =>
                identifier.Kind.ToString().Equals(kindSegment, StringComparison.OrdinalIgnoreCase));
            if (identifier is not null)
            {
                return identifier.Value;
            }

            var alias = detail.Aliases.FirstOrDefault(alias =>
                alias.AliasKind.Equals(kindSegment, StringComparison.OrdinalIgnoreCase));
            return alias?.AliasValue;
        }

        if (segments[0].Equals("TradingParameters", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Last().ToLowerInvariant() switch
            {
                "lotsize" => FormatNullableDecimal(trading?.LotSize),
                "ticksize" => FormatNullableDecimal(trading?.TickSize),
                "contractmultiplier" => FormatNullableDecimal(trading?.ContractMultiplier),
                "marginrequirementpct" => FormatNullableDecimal(trading?.MarginRequirementPct),
                "tradinghoursutc" => trading?.TradingHoursUtc,
                "circuitbreakerthresholdpct" => FormatNullableDecimal(trading?.CircuitBreakerThresholdPct),
                _ => null
            };
        }

        // Retained simple field paths use DisplayName. Newer records can qualify it.
        if (segments[0].Equals("EconomicDefinition", StringComparison.OrdinalIgnoreCase) ||
            (segments.Length == 1 && segments[0].Equals("DisplayName", StringComparison.OrdinalIgnoreCase)))
        {
            return segments.Last().ToLowerInvariant() switch
            {
                "displayname" => detail.DisplayName,
                "currency" => detail.Currency,
                "assetclass" => detail.AssetClass,
                "assetfamily" => ClassificationLabelReader.Normalize(economic?.AssetFamily),
                "subtype" => ClassificationLabelReader.Normalize(economic?.SubType),
                "issuertype" => economic?.IssuerType,
                _ => null
            };
        }

        var roots = new List<JsonElement>(4);
        if (economic is not null)
        {
            roots.Add(economic.Classification);
            roots.Add(economic.CommonTerms);
            roots.Add(economic.EconomicTerms);
        }

        roots.Add(detail.CommonTerms);
        roots.Add(detail.AssetSpecificTerms);

        foreach (var root in roots)
        {
            if (TryReadJsonPath(root, segments, out var value) ||
                TryReadJsonPath(root, segments.Skip(1), out value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool TryReadJsonPath(
        JsonElement root,
        IEnumerable<string> segments,
        out string? value)
    {
        value = null;
        var current = root;
        var hasAny = false;

        foreach (var segment in segments)
        {
            hasAny = true;
            if (current.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetPropertyCaseInsensitive(current, segment, out current))
            {
                return false;
            }
        }

        if (!hasAny)
        {
            return false;
        }

        value = current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => current.GetRawText()
        };

        return true;
    }

    public static bool TryGetPropertyCaseInsensitive(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.NameEquals(propertyName) ||
                property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public static string NormalizeComparableString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character is ' ' or '-' or '/' or '.' or '_')
            {
                continue;
            }

            builder.Append(char.ToUpperInvariant(character));
        }

        return builder.ToString();
    }

    private static string? FormatNullableDecimal(decimal? value)
        => value.HasValue
            ? value.Value.ToString(CultureInfo.InvariantCulture)
            : null;

    public static string FormatFieldLabel(string? fieldPath)
    {
        if (string.IsNullOrWhiteSpace(fieldPath))
        {
            return "Field";
        }

        var raw = fieldPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "Field";
        var builder = new StringBuilder(raw.Length + 8);
        for (var index = 0; index < raw.Length; index++)
        {
            var character = raw[index];
            if (index > 0 && char.IsUpper(character) && !char.IsUpper(raw[index - 1]))
            {
                builder.Append(' ');
            }

            builder.Append(character);
        }

        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(builder.ToString().Replace('_', ' ').ToLowerInvariant());
    }
}
