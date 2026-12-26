using System.Text.Json;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Finds the populated keys of a submitted terms document that no reader of the class honours. The
/// codecs ignore such a key, so without this check the write would succeed and the value would be gone.
/// <para>The honoured set is the reader's, not a spelling list of its own: every key and alias
/// <see cref="SecurityAssetTermsSchema"/> declares, the reserved envelope keys, the legacy schedule
/// spellings <see cref="SecurityEconomicScheduleParser"/> accepts for a schedule the class stores, and
/// the few member aliases the swap-leg reader accepts beyond the schema. Names match with the casing the
/// reader uses: most keys are exact, schedules and swap legs are not.</para>
/// </summary>
internal static class SecurityUndeclaredTerms
{
    /// <summary>The stable issue code of an undeclared-term refusal.</summary>
    public const string Code = "SM_TERM_UNDECLARED";

    public const string AssetPrefix = "assetSpecificTerms";
    public const string CommonPrefix = "commonTerms";

    /// <summary>The keys the common-terms mapping reads, which are the keys its writer emits.</summary>
    internal static readonly IReadOnlySet<string> CommonTermKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "displayName", "currency", "countryOfRisk", "issuerName", "exchange", "lotSize", "tickSize",
        "primaryListingMic", "countryOfIncorporation", "settlementCycleDays", "holidayCalendarId", "roundLotSize"
    };

    // Profile-envelope metadata that may sit beside a profileFields bag submitted without a
    // customProfileId. With an id the whole envelope is stored verbatim and nothing here is walked.
    private static readonly HashSet<string> ProfileEnvelopeKeys = SecurityAssetTermsSchema.Fields("CustomAsset")
        .Select(static field => field.Key).ToHashSet(StringComparer.Ordinal);

    // Swap reset rows are read under these spellings as well as the ones the schema declares.
    private static readonly IReadOnlyDictionary<string, string[]> ReaderOnlyMemberAliases =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["legs.resetSchedule"] = ["fixingDate", "fixing"]
        };

    /// <summary>One undeclared populated key: its path below the document root, and its value.</summary>
    internal readonly record struct Undeclared(string Path, JsonElement Value);

    /// <summary>The undeclared populated keys of a common-terms document.</summary>
    public static IReadOnlyList<Undeclared> InCommonTerms(string assetClass, JsonElement commonTerms)
        => commonTerms.ValueKind != JsonValueKind.Object
            ? []
            : commonTerms.EnumerateObject()
                .Where(property => SecurityAssetTermsSchema.IsPopulatedTermValue(property.Value)
                    && !CommonTermKeys.Contains(property.Name)
                    && !SecurityTermsEnvelope.IsReservedKey(property.Name)
                    && !IsHonouredScheduleKey(assetClass, property.Name))
                .Select(static property => new Undeclared(property.Name, property.Value))
                .ToArray();

    /// <summary>
    /// The undeclared populated keys of an asset-specific terms document, nested members included.
    /// A document the write stores verbatim (a profile envelope) has none; the caller excludes it.
    /// </summary>
    public static IReadOnlyList<Undeclared> InAssetTerms(string assetClass, JsonElement terms)
    {
        if (terms.ValueKind != JsonValueKind.Object || !SecurityAssetTermsSchema.TryGetFields(assetClass, out var fields))
            return [];

        var found = new List<Undeclared>();
        // A class that reads its flat keys from the profileFields bag ignores the root beside it, so
        // the bag is what is checked and the root may carry only envelope metadata.
        if (SecurityAssetTermsSchema.ReadsProfileResolvedTerms(assetClass)
            && terms.TryGetProperty("profileFields", out var bag) && bag.ValueKind == JsonValueKind.Object)
        {
            Walk(assetClass, bag, fields, "", "profileFields.", isRoot: true, found);
            found.AddRange(terms.EnumerateObject()
                .Where(property => !ProfileEnvelopeKeys.Contains(property.Name)
                    && !SecurityTermsEnvelope.IsReservedKey(property.Name)
                    && !IsHonouredScheduleKey(assetClass, property.Name)
                    && SecurityAssetTermsSchema.IsPopulatedTermValue(property.Value)
                    && !IsRepeatedIn(bag, property))
                .Select(static property => new Undeclared(property.Name, property.Value)));
            return found;
        }

        Walk(assetClass, terms, fields, "", "", isRoot: true, found);
        return found;
    }

    /// <summary>
    /// The keys of <paramref name="submitted"/> the retained document does not already carry with the same
    /// value. An amendment is often built from the stored document, so residue an earlier writer left
    /// there is not the caller's assertion; it is reported separately instead of freezing the record.
    /// </summary>
    public static IReadOnlyList<Undeclared> ExceptRetained(IReadOnlyList<Undeclared> submitted, IReadOnlyList<Undeclared> retained)
        => submitted.Where(item => !retained.Any(kept => string.Equals(kept.Path, item.Path, StringComparison.Ordinal)
            && JsonElement.DeepEquals(kept.Value, item.Value))).ToArray();

    private static void Walk(
        string assetClass,
        JsonElement container,
        IReadOnlyList<SecurityAssetTermField> fields,
        string schemaPath,
        string valuePath,
        bool isRoot,
        List<Undeclared> found)
    {
        // Swap legs and dated schedule rows are read case-insensitively; every other key is exact.
        var comparison = ReadsAnyCase(schemaPath) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var property in container.EnumerateObject())
        {
            if (!SecurityAssetTermsSchema.IsPopulatedTermValue(property.Value))
                continue;
            if (isRoot && (SecurityTermsEnvelope.IsReservedKey(property.Name) || IsHonouredScheduleKey(assetClass, property.Name)))
            {
                WalkItems(assetClass, property, FieldFor(fields, property.Name, StringComparison.OrdinalIgnoreCase), schemaPath, valuePath, found);
                continue;
            }

            var field = FieldFor(fields, property.Name, comparison);
            // The swap decoder finds its leg container in any casing.
            if (field is null && isRoot && assetClass == SecurityAssetClassNames.Swap)
                field = FieldFor([.. fields.Where(static candidate => candidate.Key == "legs")], property.Name, StringComparison.OrdinalIgnoreCase);
            if (field is not null)
            {
                WalkItems(assetClass, property, field, schemaPath, valuePath, found);
                continue;
            }

            if (ReaderOnlyMemberAliases.TryGetValue(schemaPath, out var aliases)
                && aliases.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                continue;
            found.Add(new(valuePath + property.Name, property.Value));
        }
    }

    private static void WalkItems(
        string assetClass, JsonProperty property, SecurityAssetTermField? field, string schemaPath, string valuePath, List<Undeclared> found)
    {
        // Versioned containers refuse their own undeclared members, with their own repair guidance.
        if (field is null || SecurityVersionedTerms.IsVersionedContainer(field))
            return;
        var childSchemaPath = schemaPath.Length == 0 ? field.Key : $"{schemaPath}.{field.Key}";
        var children = SecurityAssetTermsSchema.ElementFields(assetClass, childSchemaPath);
        if (children.Count == 0)
            return;
        if (property.Value.ValueKind == JsonValueKind.Object)
        {
            Walk(assetClass, property.Value, children, childSchemaPath, $"{valuePath}{property.Name}.", isRoot: false, found);
        }
        else if (property.Value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in property.Value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    Walk(assetClass, item, children, childSchemaPath, $"{valuePath}{property.Name}.{index}.", isRoot: false, found);
                index++;
            }
        }
    }

    private static SecurityAssetTermField? FieldFor(IReadOnlyList<SecurityAssetTermField> fields, string name, StringComparison comparison)
        => fields.FirstOrDefault(field => string.Equals(field.Key, name, comparison)
            || field.Aliases.Any(alias => string.Equals(alias, name, comparison)));

    private static bool ReadsAnyCase(string schemaPath)
        => schemaPath.StartsWith("legs", StringComparison.Ordinal)
           || (schemaPath.Length > 0 && SecurityEconomicScheduleParser.TryGetKind(schemaPath, out _));

    /// <summary>
    /// Whether <paramref name="key"/> is a spelling the shared schedule parser reads for a schedule this
    /// class stores: a Bond's <c>couponSteps</c>, but not a Bond's <c>factorSchedule</c>.
    /// </summary>
    private static bool IsHonouredScheduleKey(string assetClass, string key)
        => assetClass is "Bond" or "DirectLoan" or "StructuredCredit"
           && SecurityEconomicScheduleParser.TryGetKind(key, out var kind)
           && SecurityAssetTermsSchema.Fields(assetClass).Any(field => field.Type == SecurityAssetTermFieldType.Array
               && SecurityEconomicScheduleParser.TryGetKind(field.Key, out var declared) && declared == kind);

    private static bool IsRepeatedIn(JsonElement bag, JsonProperty property)
        => bag.TryGetProperty(property.Name, out var repeated) && JsonElement.DeepEquals(repeated, property.Value);
}
