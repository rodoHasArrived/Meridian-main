using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meridian.Contracts.Integrity;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>Validation, identity and the built-in canonical profile for holdings mapping profiles.</summary>
public static partial class HoldingsMigrationProfiles
{
    /// <summary>Identity mapping for files written by the canonical v1 export.</summary>
    public static readonly HoldingsMigrationProfile Canonical = new(
        HoldingsSnapshotSchema.CanonicalProfileId,
        "meridian",
        HoldingsSnapshotSchema.CanonicalColumns.ToDictionary(column => column, column => column, StringComparer.Ordinal));

    public static HoldingsMigrationProfileRecord CanonicalRecord { get; } =
        new(Canonical, 1, Hash(Canonical), "system", DateTimeOffset.UnixEpoch);

    public static readonly IReadOnlySet<string> RecordTypeVocabulary =
        new HashSet<string>(StringComparer.Ordinal) { "position", "cash" };

    public static readonly IReadOnlySet<string> SideVocabulary =
        new HashSet<string>(StringComparer.Ordinal) { "long", "short" };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex ProfileIdPattern();

    public static bool IsValidProfileId(string? profileId) => profileId is not null && ProfileIdPattern().IsMatch(profileId);

    /// <summary>Returns every structural problem; an empty list means the profile may be saved.</summary>
    public static IReadOnlyList<string> Validate(HoldingsMigrationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var errors = new List<string>();
        if (!IsValidProfileId(profile.ProfileId))
            errors.Add("Profile id must be 1-64 lowercase letters, digits or hyphens.");
        if (string.Equals(profile.ProfileId, HoldingsSnapshotSchema.CanonicalProfileId, StringComparison.Ordinal))
            errors.Add("The canonical v1 profile is built in and cannot be redefined.");
        if (string.IsNullOrWhiteSpace(profile.SourceSystem) || profile.SourceSystem.Length > 64)
            errors.Add("A source-system namespace (1-64 characters) is required.");
        if (profile.Delimiter is '"' or '\r' or '\n' or '\0')
            errors.Add("The delimiter cannot be a quote, line break or null character.");
        try
        {
            _ = DateOnly.MinValue.ToString(profile.DateFormat, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(profile.DateFormat))
                errors.Add("A date format is required.");
        }
        catch (FormatException)
        {
            errors.Add("The date format is not a valid .NET exact date format.");
        }

        var columns = profile.Columns ?? new Dictionary<string, string>();
        var constants = profile.Constants ?? new Dictionary<string, string>();
        foreach (var field in columns.Keys.Concat(constants.Keys))
        {
            if (!HoldingsSnapshotSchema.MappableFields.Contains(field))
                errors.Add($"'{field}' is not a {HoldingsSnapshotSchema.SchemaId} v{HoldingsSnapshotSchema.SchemaVersion} field.");
        }
        foreach (var (field, header) in columns)
        {
            if (string.IsNullOrWhiteSpace(header))
                errors.Add($"Field '{field}' is mapped to an empty column name.");
        }
        foreach (var duplicate in columns.Values.Where(v => !string.IsNullOrWhiteSpace(v))
                     .GroupBy(v => v.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Column '{duplicate.Key}' is mapped to more than one field.");
        foreach (var field in constants.Keys)
        {
            if (!HoldingsSnapshotSchema.ConstantFields.Contains(field))
                errors.Add($"'{field}' cannot be a constant; quantities and monetary values must come from the source.");
            else if (columns.ContainsKey(field))
                errors.Add($"'{field}' is mapped to a column and also declared constant.");
        }
        foreach (var field in HoldingsSnapshotSchema.RequiredFields)
        {
            if (!columns.ContainsKey(field) && !constants.ContainsKey(field))
                errors.Add($"Required field '{field}' is neither mapped to a column nor declared constant.");
        }
        if (profile.QuantityConvention == HoldingsQuantityConvention.UnsignedWithSide && !columns.ContainsKey(HoldingsSnapshotSchema.Side))
            errors.Add("Unsigned quantities require a mapped side column.");
        foreach (var target in (profile.RecordTypeValues ?? new Dictionary<string, string>()).Values)
        {
            if (!RecordTypeVocabulary.Contains(target))
                errors.Add($"Record-type value map target '{target}' must be 'position' or 'cash'.");
        }
        foreach (var target in (profile.SideValues ?? new Dictionary<string, string>()).Values)
        {
            if (!SideVocabulary.Contains(target))
                errors.Add($"Side value map target '{target}' must be 'long' or 'short'.");
        }
        return errors;
    }

    /// <summary>Order-independent content hash; equivalent profiles hash identically.</summary>
    public static string Hash(HoldingsMigrationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var builder = new StringBuilder();
        void Line(string key, string? value) => builder.Append(key).Append('=').Append(JsonSerializer.Serialize(value ?? string.Empty, HoldingsMigrationJsonContext.Default.String)).Append('\n');
        void Map(string name, IReadOnlyDictionary<string, string>? map)
        {
            foreach (var (key, value) in (map ?? new Dictionary<string, string>()).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                Line($"{name}[{key}]", value);
        }
        Line("schema", $"{HoldingsSnapshotSchema.SchemaId}/{HoldingsSnapshotSchema.SchemaVersion}");
        Line("profileId", profile.ProfileId);
        Line("sourceSystem", profile.SourceSystem);
        Line("dateFormat", profile.DateFormat);
        Line("decimal", profile.DecimalConvention.ToString());
        Line("quantity", profile.QuantityConvention.ToString());
        Line("delimiter", profile.Delimiter.ToString());
        Map("columns", profile.Columns);
        Map("constants", profile.Constants);
        Map("recordTypes", profile.RecordTypeValues);
        Map("sides", profile.SideValues);
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}
