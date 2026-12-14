using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>A CSV rendering of a package and the rows or fields it could not carry.</summary>
public sealed record SecurityMasterExchangeCsvRendering(
    string Csv,
    int RowsWritten,
    IReadOnlyList<SecurityMasterExchangeOmission> Omissions);

/// <summary>
/// Spreadsheet-friendly renderings of an exchange package. Both are lossy by construction and say so:
/// every row or field left out is returned as an omission. A text value that a spreadsheet would treat
/// as a formula is never rewritten (that would change the identifier); its row is left out instead and
/// the JSON package remains the faithful copy.
/// </summary>
public static class SecurityMasterExchangeCsv
{
    /// <summary>Header of the import rendering, in the column layout <see cref="SecurityMasterCsvParser"/> reads.</summary>
    public const string ImportHeader = "Ticker,Name,AssetClass,Currency,Exchange,ISIN,CUSIP,FIGI";

    /// <summary>Header of the crosswalk rendering.</summary>
    public const string CrosswalkHeader = "SecurityId,Source,Namespace,Value,Provider,IsPrimary,ValidFrom,ValidTo,IsCurrent,CarriedInSecurities";

    private static readonly HashSet<SecurityIdentifierKind> ImportCsvKinds =
    [
        SecurityIdentifierKind.Ticker,
        SecurityIdentifierKind.Isin,
        SecurityIdentifierKind.Cusip,
        SecurityIdentifierKind.Figi
    ];

    /// <summary>
    /// Renders the importable securities in the Security Master CSV import layout. A security is
    /// written only when the CSV can carry it without loss of identity or terms: an identifier-only
    /// importable asset class, no asset-specific terms, a ticker primary, at most one ISIN, CUSIP and
    /// FIGI, and no other identifier kinds.
    /// </summary>
    public static SecurityMasterExchangeCsvRendering RenderImportCsv(SecurityMasterExchangePackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var builder = new StringBuilder().Append(ImportHeader).Append("\r\n");
        var omissions = new List<SecurityMasterExchangeOmission>();
        var written = 0;
        foreach (var security in package.Securities)
        {
            var reason = WhyNotCsvRepresentable(security);
            if (reason is not null)
            {
                omissions.Add(new(security.SecurityId, SecurityMasterExchangeOmissionCodes.CsvNotRepresentable,
                    "row", reason, CarriedInCrosswalk: true));
                continue;
            }

            var ticker = security.Identifiers.Single(static i => i.Kind == SecurityIdentifierKind.Ticker).Value;
            var values = new[]
            {
                ticker,
                ReadString(security.CommonTerms, "displayName") ?? string.Empty,
                security.AssetClass,
                ReadString(security.CommonTerms, "currency") ?? string.Empty,
                ReadString(security.CommonTerms, "exchange") ?? string.Empty,
                Identifier(security, SecurityIdentifierKind.Isin),
                Identifier(security, SecurityIdentifierKind.Cusip),
                Identifier(security, SecurityIdentifierKind.Figi)
            };

            if (values.FirstOrDefault(static v => v.IndexOfAny(['\r', '\n']) >= 0 || v != v.Trim()) is { } untrimmed)
            {
                omissions.Add(new(security.SecurityId, SecurityMasterExchangeOmissionCodes.CsvNotRepresentable,
                    "row", $"The value '{Truncate(untrimmed)}' has a line break or surrounding whitespace that the CSV import would not reproduce.",
                    CarriedInCrosswalk: true));
                continue;
            }

            if (values.FirstOrDefault(IsFormulaText) is { } formula)
            {
                omissions.Add(new(security.SecurityId, SecurityMasterExchangeOmissionCodes.CsvFormulaText,
                    "row", $"The value '{Truncate(formula)}' starts with a spreadsheet formula trigger; the row is left out of the CSV rather than altered.",
                    CarriedInCrosswalk: true));
                continue;
            }

            AppendRow(builder, values);
            written++;
        }

        return new SecurityMasterExchangeCsvRendering(builder.ToString(), written, omissions);
    }

    /// <summary>Renders the complete identifier crosswalk, one row per identity and validity window.</summary>
    public static SecurityMasterExchangeCsvRendering RenderCrosswalkCsv(SecurityMasterExchangePackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var builder = new StringBuilder().Append(CrosswalkHeader).Append("\r\n");
        var omissions = new List<SecurityMasterExchangeOmission>();
        var written = 0;
        foreach (var entry in package.Crosswalk)
        {
            var values = new[]
            {
                entry.SecurityId.ToString("D"),
                entry.Source.ToString(),
                entry.Namespace,
                entry.Value,
                entry.Provider ?? string.Empty,
                entry.IsPrimary ? "true" : "false",
                entry.ValidFrom.ToString("O", CultureInfo.InvariantCulture),
                entry.ValidTo?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                entry.IsCurrent ? "true" : "false",
                entry.CarriedInSecurities ? "true" : "false"
            };

            if (values.FirstOrDefault(IsFormulaText) is { } formula)
            {
                omissions.Add(new(entry.SecurityId, SecurityMasterExchangeOmissionCodes.CsvFormulaText,
                    $"{entry.Namespace}:{entry.Value}",
                    $"The value '{Truncate(formula)}' starts with a spreadsheet formula trigger; the row is left out of the CSV rather than altered.",
                    CarriedInCrosswalk: true));
                continue;
            }

            AppendRow(builder, values);
            written++;
        }

        return new SecurityMasterExchangeCsvRendering(builder.ToString(), written, omissions);
    }

    /// <summary>
    /// Whether a cell value would be evaluated as a formula by common spreadsheet applications. A
    /// leading minus followed by a digit or decimal point is an ordinary signed number and is allowed.
    /// </summary>
    public static bool IsFormulaText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return false;
        var first = value[0];
        if (first is '=' or '+' or '@' or '\t' or '\r' or '\n')
            return true;
        if (first == '-')
            return value.Length == 1 || !(char.IsDigit(value[1]) || value[1] == '.');
        return false;
    }

    private static string? WhyNotCsvRepresentable(CreateSecurityRequest security)
    {
        if (SecurityAssetClassCatalog.ResolveIdentifierOnlyImportableAssetClass(security.AssetClass) is null)
            return $"Asset class '{security.AssetClass}' needs asset-specific terms the CSV layout cannot carry.";
        if (HasTermFields(security.AssetSpecificTerms))
            return "The security has asset-specific terms the CSV layout cannot carry.";
        var primary = security.Identifiers.Where(static i => i.IsPrimary).ToArray();
        if (primary.Length != 1 || primary[0].Kind != SecurityIdentifierKind.Ticker)
            return "The CSV layout makes the ticker primary; this security's primary identifier is not a single ticker.";
        var extra = security.Identifiers.Where(static i => !ImportCsvKinds.Contains(i.Kind)).Select(static i => i.Kind.ToString()).Distinct().ToArray();
        if (extra.Length > 0)
            return $"The CSV layout has no column for {string.Join(", ", extra)}.";
        var repeated = security.Identifiers.GroupBy(static i => i.Kind).Where(static g => g.Count() > 1).Select(static g => g.Key.ToString()).ToArray();
        if (repeated.Length > 0)
            return $"The CSV layout carries one value per kind; this security has several {string.Join(", ", repeated)} values.";
        var unknownCommon = security.CommonTerms.ValueKind == JsonValueKind.Object
            ? security.CommonTerms.EnumerateObject()
                .Where(static p => p.Value.ValueKind != JsonValueKind.Null)
                .Select(static p => p.Name)
                .Where(static name => name is not ("displayName" or "currency" or "exchange"))
                .ToArray()
            : [];
        if (unknownCommon.Length > 0)
            return $"The CSV layout has no column for common terms {string.Join(", ", unknownCommon)}.";
        if (ReadString(security.CommonTerms, "displayName") is null || ReadString(security.CommonTerms, "currency") is null)
            return "The security has no display name or currency, which the CSV layout requires.";
        return null;
    }

    private static bool HasTermFields(JsonElement terms)
        => terms.ValueKind == JsonValueKind.Object
           && terms.EnumerateObject().Any(static p => !SecurityTermsEnvelope.IsReservedKey(p.Name) && p.Value.ValueKind != JsonValueKind.Null);

    private static string Identifier(CreateSecurityRequest security, SecurityIdentifierKind kind)
        => security.Identifiers.FirstOrDefault(i => i.Kind == kind)?.Value ?? string.Empty;

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.String } property
            ? property.Value.GetString()
            : null;

    private static void AppendRow(StringBuilder builder, IReadOnlyList<string> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
                builder.Append(',');
            var value = values[i];
            if (value.IndexOfAny([',', '"', '\r', '\n']) >= 0)
                builder.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
            else
                builder.Append(value);
        }

        builder.Append("\r\n");
    }

    private static string Truncate(string value) => value.Length <= 40 ? value : value[..40] + "…";
}
