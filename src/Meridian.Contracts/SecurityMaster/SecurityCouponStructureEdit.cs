using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// The one governed edit that replaces a bond's coupon type together with the terms the type needs.
/// A coupon type and its rate, index or steps are one contract term written as several keys: a type staged
/// without them cannot publish, and they cannot publish before the type that reads them. The value is a JSON
/// object of the bond's own coupon keys, for example <c>{"couponType":"Fixed","couponRate":4.25}</c>.
/// <para>Stored terms the new type does not read are cleared. A stored term it does read is kept unless the
/// value states it, wherever the bond holds it: an externally authored bond can carry a margin under no
/// coupon type, or only in the legacy nested <c>coupon</c> object. A stated <c>null</c> clears the term.</para>
/// </summary>
public static class SecurityCouponStructureEdit
{
    /// <summary>The edit path's key. It is not a stored term.</summary>
    public const string Key = "couponStructure";

    public const string FieldPath = SecurityAssetTermsFieldEditValidator.AssetSpecificTermsPrefix + Key;

    private const string TypeKey = "couponType";
    private const string DayCountKey = "dayCount";
    private const string LegacyNestedKey = "coupon";

    /// <summary>The coupon keys other than the type itself, in the order refusals name them.</summary>
    public static IReadOnlyList<string> CompanionKeys { get; } =
    [
        "couponRate", "floatingIndex", "spreadBps", "capRate", "floorRate",
        "stepSchedule", "inflationIndex", "inflationBaseIndexValue", "inflationIndexRatio", DayCountKey
    ];

    /// <summary>
    /// The members of the legacy nested <c>coupon</c> object that the bond projection falls back to, and the
    /// flat key each stands for.
    /// </summary>
    public static IReadOnlyList<(string Nested, string Flat)> LegacyNestedMembers { get; } =
    [
        ("kind", TypeKey), ("rate", "couponRate"), ("index", "floatingIndex"),
        ("spreadBps", "spreadBps"), ("dayCountConvention", DayCountKey)
    ];

    /// <summary>
    /// True when a bond of <paramref name="couponType"/> reads <paramref name="key"/>. The writer emits
    /// only the keys its own type reads, so a value under any other key would be lost. An undeclared type
    /// reads as Fixed.
    /// </summary>
    public static bool Reads(string couponType, string key) => couponType switch
    {
        "Floating" => key is "floatingIndex" or "spreadBps" or "capRate" or "floorRate" or DayCountKey,
        "ZeroCoupon" => false,
        "Step" => key is "stepSchedule" or DayCountKey,
        "InflationLinked" =>
            key is "couponRate" or "inflationIndex" or "inflationBaseIndexValue" or "inflationIndexRatio" or DayCountKey,
        _ => key is "couponRate" or DayCountKey,
    };

    /// <summary>True when the edit exists for the class.</summary>
    public static bool AppliesTo(string assetClass)
        => SecurityAssetClassCatalog.GetOrDefault(assetClass).CarriesBondCouponStructure
           && SecurityAssetTermsSchema.Field(assetClass, TypeKey) is not null;

    public static bool IsPath(string? fieldPath)
        => string.Equals(fieldPath?.Trim(), FieldPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the path edits one of the keys a coupon structure edit replaces.</summary>
    public static bool IsMemberPath(string? fieldPath)
    {
        if (fieldPath?.Trim() is not { } path
            || !path.StartsWith(SecurityAssetTermsFieldEditValidator.AssetSpecificTermsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var key = path[SecurityAssetTermsFieldEditValidator.AssetSpecificTermsPrefix.Length..].Split('.')[0];
        return string.Equals(key, TypeKey, StringComparison.OrdinalIgnoreCase)
            || CompanionKeys.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True when the two paths would edit the same coupon.</summary>
    public static bool Overlap(string? left, string? right)
        => (IsPath(left) && (IsPath(right) || IsMemberPath(right))) || (IsPath(right) && IsMemberPath(left));

    /// <summary>Checks the value: declared keys and types, a declared coupon type, and every term that type needs.</summary>
    internal static bool TryValidate(string assetClass, string value, out string? error)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(value);
        }
        catch (JsonException)
        {
            error = $"'{FieldPath}' takes a JSON object such as {{\"couponType\":\"Fixed\",\"couponRate\":4.25}}.";
            return false;
        }

        using (document)
        {
            error = Problem(assetClass, document.RootElement);
            return error is null;
        }
    }

    private static string? Problem(string assetClass, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty(TypeKey, out var type)
            || type.ValueKind != JsonValueKind.String)
        {
            return $"'{FieldPath}' takes a JSON object that names '{TypeKey}' and the terms that type needs.";
        }

        var couponType = type.GetString()!;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!seen.Add(property.Name) || (property.Name != TypeKey && !CompanionKeys.Contains(property.Name, StringComparer.Ordinal)))
            {
                return $"'{property.Name}' is not a coupon term, or is stated twice. '{FieldPath}' accepts {TypeKey}, {string.Join(", ", CompanionKeys)} (case-sensitive).";
            }

            if (property.Value.ValueKind == JsonValueKind.Null)
                continue;
            if (MemberProblem(assetClass, property) is { } invalid)
                return invalid;
            if (property.Name != TypeKey && !Reads(couponType, property.Name))
                return $"A {couponType} coupon does not use '{property.Name}'; leave it out.";
        }

        var missing = RequiredBy(couponType)
            .Where(key => !value.TryGetProperty(key, out var stated) || !SecurityAssetTermsSchema.IsPopulatedTermValue(stated))
            .ToArray();
        return missing.Length == 0
            ? null
            : $"A {couponType} coupon must also state {string.Join(" and ", missing.Select(static key => $"'{key}'"))}.";
    }

    private static string? MemberProblem(string assetClass, JsonProperty property)
    {
        var field = SecurityAssetTermsSchema.Field(assetClass, property.Name)!;
        var expected = field.Type switch
        {
            SecurityAssetTermFieldType.Decimal or SecurityAssetTermFieldType.Integer => JsonValueKind.Number,
            SecurityAssetTermFieldType.Array => JsonValueKind.Array,
            _ => JsonValueKind.String
        };
        if (property.Value.ValueKind != expected)
            return $"'{property.Name}' must be a JSON {expected.ToString().ToLowerInvariant()}.";

        var text = expected == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText();
        return string.IsNullOrWhiteSpace(text)
            ? $"'{property.Name}' is blank."
            : SecurityAssetTermsFieldEditValidator.TryValidate(assetClass,
                SecurityAssetTermsFieldEditValidator.AssetSpecificTermsPrefix + property.Name, text, out _, out var error)
                ? null
                : error;
    }

    // What a write of the type refuses to be without.
    private static string[] RequiredBy(string couponType) => couponType switch
    {
        "Fixed" => ["couponRate"],
        "InflationLinked" => ["couponRate", "inflationIndex"],
        "Floating" => ["floatingIndex"],
        "Step" => ["stepSchedule"],
        _ => []
    };

    /// <summary>Replaces the coupon in <paramref name="terms"/> with a validated <paramref name="value"/>.</summary>
    public static void Apply(JsonObject terms, string assetClass, string value)
    {
        var edit = JsonNode.Parse(value)!.AsObject();
        var next = edit[TypeKey]!.GetValue<string>();
        var nested = terms[LegacyNestedKey] as JsonObject;

        Write(TypeKey, JsonValue.Create(next));
        foreach (var key in CompanionKeys)
        {
            var isStated = edit.TryGetPropertyValue(key, out var stated);
            if (stated is not null)
                Write(key, stated.DeepClone());
            else if (isStated || !Reads(next, key))
                Clear(key);
            else
                Keep(key);
        }

        // Every nested member that stands for a flat key is settled above. One that stands for none stays, so
        // the amendment treats it as it treats any undeclared stored term.
        if (nested is not null)
        {
            foreach (var name in CompanionKeys.Prepend(TypeKey).SelectMany(NestedNames))
                nested.Remove(name);
            if (nested.All(static member => member.Value is null))
                terms.Remove(LegacyNestedKey);
        }

        void Write(string key, JsonNode? node)
        {
            foreach (var spelling in Spellings(key))
                terms.Remove(spelling);
            terms[key] = node;
        }

        // A cleared key keeps the shape the canonical writer gives a term the type does not have.
        void Clear(string key)
        {
            if (Spellings(key).Count == 0)
                return;
            Write(key, SecurityAssetTermsSchema.Field(assetClass, key)!.Type == SecurityAssetTermFieldType.Array ? new JsonArray() : null);
        }

        // The flat term wins when the codec can read it, as it does for the projection. An unreadable one with
        // nothing to replace it is left in place, so the write is refused by its name.
        void Keep(string key)
        {
            var names = Names(key);
            var type = SecurityAssetTermsSchema.Field(assetClass, key)!.Type;
            if (names.Any(name => IsReadable(terms[name], type)))
                return;

            var held = NestedNames(key).Select(name => nested?[name])
                .Concat(Spellings(key).Except(names).Select(name => terms[name]))
                .FirstOrDefault(IsPopulated);
            if (held is not null)
                Write(key, held.DeepClone());
        }

        List<string> Names(string key)
            => SecurityAssetTermsSchema.Field(assetClass, key) is { } field ? [field.Key, .. field.Aliases] : [key];

        IEnumerable<string> NestedNames(string key)
            => LegacyNestedMembers.Where(member => member.Flat == key).Select(static member => member.Nested).Concat(Names(key));

        List<string> Spellings(string key)
        {
            var names = Names(key);
            return terms.Select(static property => property.Key)
                .Where(present => names.Contains(present, StringComparer.OrdinalIgnoreCase)).ToList();
        }
    }

    private static bool IsPopulated(JsonNode? term) => term?.GetValueKind() switch
    {
        null or JsonValueKind.Null => false,
        JsonValueKind.String => !string.IsNullOrWhiteSpace(term.GetValue<string>()),
        JsonValueKind.Array => term.AsArray().Count > 0,
        _ => true
    };

    private static bool IsReadable(JsonNode? term, SecurityAssetTermFieldType type) => IsPopulated(term) && type switch
    {
        SecurityAssetTermFieldType.Decimal or SecurityAssetTermFieldType.Integer => term is JsonValue number && number.TryGetValue<decimal>(out _),
        SecurityAssetTermFieldType.Array => term is JsonArray,
        _ => term!.GetValueKind() == JsonValueKind.String
    };
}
