namespace Meridian.Ledger;

public static partial class LedgerCashFlowAttribution
{
    private const string CategoryNamespace = "cash-flow.category.";
    private const string CategoryPrefix = CategoryNamespace + "v1.";
    private const string CategorizedGroupPrefix = TagNamespace + "v2.";

    /// <summary>
    /// Retains an authoritative producer's classification for one economic activity. Its cash
    /// movement is classified as a whole; basis relief and realized gain/loss are not cash flows.
    /// This evidence version supports Investing activities only.
    /// All existing journal amounts and identities remain unchanged. Apply before approval/posting.
    /// </summary>
    public static JournalEntry WithClassifiedActivity(JournalEntry draft, LedgerCashFlowCategory category, string activity)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (category != LedgerCashFlowCategory.Investing)
            throw new ArgumentOutOfRangeException(nameof(category));
        // Every trade fill takes this path, so a draft without earlier attribution is tagged in one
        // step. Anything else (re-attribution, malformed evidence) keeps the general path, which
        // strips the earlier tags and re-reads the finished journal.
        if (draft.Metadata.Tags?.Keys.Any(static key => IsAttributionTag(key) || IsCategoryTag(key)) is not true)
            return WithSingleActivity(draft, category, activity);

        var groupTags = BuildGroupTags(draft, Enumerable.Repeat(activity, draft.Lines.Count).ToArray());
        return WithCategoryTags(draft, groupTags,
            Enumerable.Repeat<string?>(category.ToString(), draft.Lines.Count).ToArray());
    }

    /// <summary>
    /// Attributes a compound draft whose lines belong to several activities, one activity per line
    /// in the draft's line order. An activity with a category is classified as a whole, as in
    /// <see cref="WithClassifiedActivity"/>; one without is attributed by its counterpart account,
    /// as in <see cref="WithGroups"/>. Every activity must balance on its own.
    /// </summary>
    public static JournalEntry WithActivities(
        JournalEntry draft, IReadOnlyList<(string Activity, LedgerCashFlowCategory? Category)> lineActivities)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(lineActivities);
        if (lineActivities.Any(static line => line.Category is not (null or LedgerCashFlowCategory.Investing)))
            throw new ArgumentOutOfRangeException(nameof(lineActivities), "Only investing activities can be classified.");
        return WithCategories(
            WithGroups(draft, lineActivities.Select(static line => line.Activity).ToArray()),
            lineActivities.Select(static line => line.Category?.ToString()).ToArray());
    }

    /// <summary>
    /// Tags every line of a not-yet-attributed draft with one activity and category. The journal's
    /// constructor already guarantees at least one line and distinct line ids, and the tags are
    /// generated here from those ids, so what is left of the ReadGroups contract is a non-blank
    /// activity whose lines balance exactly. Tag order matches the general path (the draft's own
    /// tags, then one v2 group per line, then one category per line) because retained journals
    /// serialize tags in enumeration order.
    /// </summary>
    private static JournalEntry WithSingleActivity(JournalEntry draft, LedgerCashFlowCategory category, string activity)
    {
        var net = 0m;
        foreach (var line in draft.Lines)
            net += line.Debit - line.Credit;
        if (string.IsNullOrWhiteSpace(activity) || net != 0m)
            throw InvalidAttribution(draft);

        var tags = JournalTags.Copy(draft.Metadata.Tags, 2 * draft.Lines.Count, out var inputHistory);
        var group = activity.Trim();
        foreach (var line in draft.Lines)
            tags.Add($"{CategorizedGroupPrefix}{line.EntryId:D}", group);
        var categoryName = category.ToString();
        foreach (var line in draft.Lines)
            tags.Add($"{CategoryPrefix}{line.EntryId:D}", categoryName);
        return draft.WithNormalizedTags(JournalTags.Freeze(tags, inputHistory));
    }

    private static JournalEntry WithCategories(JournalEntry draft, IReadOnlyList<string?> categories)
        => WithCategoryTags(draft, draft.Metadata.Tags!, categories);

    private static JournalEntry WithCategoryTags(JournalEntry draft, IReadOnlyDictionary<string, string> groupTags,
        IReadOnlyList<string?> categories)
    {
        var tags = groupTags.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var key in tags.Keys.Where(IsCategoryTag).ToArray())
            tags.Remove(key);
        for (var index = 0; index < draft.Lines.Count; index++)
            if (categories[index] is { } category)
            {
                var id = draft.Lines[index].EntryId.ToString("D");
                var group = tags[TagPrefix + id];
                tags.Remove(TagPrefix + id);
                tags[CategorizedGroupPrefix + id] = group;
                tags[CategoryPrefix + draft.Lines[index].EntryId.ToString("D")] = category;
            }
        var result = new JournalEntry(draft.JournalEntryId, draft.Timestamp, draft.Description,
            draft.Lines, draft.Metadata with { Tags = tags });
        _ = ReadGroups(result);
        return result;
    }

    private static Dictionary<Guid, LedgerCashFlowCategory> ReadCategories(JournalEntry entry, HashSet<Guid> knownIds)
    {
        var categories = new Dictionary<Guid, LedgerCashFlowCategory>();
        foreach (var tag in TagsWhere(entry, IsCategoryTag))
        {
            if (!tag.Key.StartsWith(CategoryPrefix, StringComparison.OrdinalIgnoreCase)
                || !Guid.TryParseExact(tag.Key[CategoryPrefix.Length..], "D", out var id)
                || !knownIds.Contains(id)
                || !Enum.TryParse<LedgerCashFlowCategory>(tag.Value, out var category)
                || category != LedgerCashFlowCategory.Investing || tag.Value != category.ToString()
                || !categories.TryAdd(id, category))
                throw InvalidAttribution(entry);
        }
        return categories;
    }

    private static LedgerCashFlowCategory? GroupCategory(JournalEntry entry, IEnumerable<LedgerEntry> group,
        IReadOnlyDictionary<Guid, LedgerCashFlowCategory> categories)
    {
        var lines = group.ToArray();
        var classified = lines.Where(line => categories.ContainsKey(line.EntryId)).ToArray();
        if (classified.Length == 0)
            return null;
        if (classified.Length != lines.Length || classified.Select(line => categories[line.EntryId]).Distinct().Count() != 1)
            throw InvalidAttribution(entry);
        return categories[classified[0].EntryId];
    }

    // Select on keys first: reading a value can build a position's whole market-input history.
    private static IEnumerable<KeyValuePair<string, string>> TagsWhere(JournalEntry entry, Func<string, bool> matches)
        => entry.Metadata.Tags is { } tags
            ? tags.Keys.Where(matches).Select(key => KeyValuePair.Create(key, tags[key]))
            : [];

    private static bool IsCategoryTag(string key) => key.StartsWith(CategoryNamespace, StringComparison.OrdinalIgnoreCase);
}
