using System.Globalization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Live.Designer;

namespace Meridian.Strategies.Artifacts;

/// <summary>
/// Compares two retained strategy artifacts by governed input group.
/// </summary>
/// <remarks>
/// The comparison reads only what <see cref="StrategyArtifact.ComputeId"/> hashes, so a difference
/// reported here is a difference that changes the artifact id, and identical ids produce no changes.
/// Source text is never returned: scripts and code revisions are compared by digest.
/// </remarks>
public static class StrategyArtifactDiff
{
    private const string RiskPurpose = "risk";

    private static readonly IReadOnlySet<string> DerivedParameterKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        // These restate the document and realism sections as digests.
        DesignerStrategyVersion.VersionKey,
        DesignerStrategyVersion.RealismKey
    };

    public static IReadOnlyList<StrategyVersionDiffSection> Compare(StrategyArtifact baseArtifact, StrategyArtifact target)
    {
        ArgumentNullException.ThrowIfNull(baseArtifact);
        ArgumentNullException.ThrowIfNull(target);

        var rules = new List<StrategyVersionChange>();
        var risk = new List<StrategyVersionChange>();
        var data = new List<StrategyVersionChange>();

        AddValue(rules, StrategyVersionChangeCategory.DecisionRules, "Authoring route",
            baseArtifact.Route.ToString(), target.Route.ToString());
        AddValue(rules, StrategyVersionChangeCategory.DecisionRules, "Strategy identity",
            baseArtifact.StrategyId, target.StrategyId);
        if (baseArtifact.DesignerDocument is null && target.DesignerDocument is null)
        {
            // Designer revisions are explained cell by cell below; a digest line would only repeat them.
            AddValue(rules, StrategyVersionChangeCategory.DecisionRules, "Source revision",
                baseArtifact.SourceRevision, target.SourceRevision);
        }
        AddValue(rules, StrategyVersionChangeCategory.DecisionRules, "Script source (SHA-256)",
            Digest(baseArtifact.ScriptSource), Digest(target.ScriptSource));
        CompareDocuments(baseArtifact.DesignerDocument, target.DesignerDocument, rules, risk, data);

        AddMap(risk, StrategyVersionChangeCategory.RiskLimits, string.Empty, baseArtifact.RiskLimits, target.RiskLimits);
        AddValue(data, StrategyVersionChangeCategory.DataDependency, "Data dependency",
            baseArtifact.DataDependency, target.DataDependency);

        var parameters = new List<StrategyVersionChange>();
        AddMap(parameters, StrategyVersionChangeCategory.Parameters, string.Empty,
            WithoutDerived(baseArtifact.Parameters), WithoutDerived(target.Parameters));

        var costs = new List<StrategyVersionChange>();
        AddMap(costs, StrategyVersionChangeCategory.CostAssumptions, string.Empty,
            ParseRealism(baseArtifact.ExecutionRealism), ParseRealism(target.ExecutionRealism));
        CompareAuthoredCosts(baseArtifact, target, costs);

        var hasRiskInputs = baseArtifact.RiskLimits is { Count: > 0 } || target.RiskLimits is { Count: > 0 } ||
            HasRiskCells(baseArtifact.DesignerDocument) || HasRiskCells(target.DesignerDocument);
        var hasCostInputs = baseArtifact.ExecutionRealism is not null || target.ExecutionRealism is not null ||
            HasAuthoredCosts(baseArtifact.DesignerDocument) || HasAuthoredCosts(target.DesignerDocument);

        return
        [
            Section(StrategyVersionChangeCategory.Parameters, parameters),
            Section(StrategyVersionChangeCategory.Universe, CompareUniverse(baseArtifact.Universe, target.Universe)),
            Section(StrategyVersionChangeCategory.DecisionRules, rules),
            Section(StrategyVersionChangeCategory.CostAssumptions, costs, hasCostInputs
                ? null : "Neither version recorded execution cost assumptions."),
            Section(StrategyVersionChangeCategory.RiskLimits, risk, hasRiskInputs
                ? null : "Neither version recorded risk limits."),
            Section(StrategyVersionChangeCategory.DataDependency, data)
        ];
    }

    /// <summary>
    /// Explains authored Designer costs. Where the costs came from is always reported when it
    /// changes. Where neither version retained an execution realism, every authored setting that
    /// differs is itemized from the documents. Where both versions author costs, each differing
    /// setting is itemized unless the retained realism already lists that same field as changed,
    /// so a realism that does not reflect the authored costs (one recorded by a route that did not
    /// apply them) still leaves every id difference explained.
    /// </summary>
    private static void CompareAuthoredCosts(StrategyArtifact baseArtifact, StrategyArtifact target, List<StrategyVersionChange> costs)
    {
        var before = baseArtifact.DesignerDocument;
        var after = target.DesignerDocument;
        if (before is null && after is null)
            return;

        var realismChanged = costs.Select(static change => change.Subject).ToHashSet(StringComparer.Ordinal);

        if (HasAuthoredCosts(before) != HasAuthoredCosts(after))
        {
            costs.Add(new(StrategyVersionChangeCategory.CostAssumptions, "Cost assumption source", StrategyVersionDiffTokens.Changed,
                CostSource(before), CostSource(after)));
        }

        var noRealism = baseArtifact.ExecutionRealism is null && target.ExecutionRealism is null;
        if (!noRealism && !(HasAuthoredCosts(before) && HasAuthoredCosts(after)))
            return;

        var authored = new List<StrategyVersionChange>();
        AddMap(authored, StrategyVersionChangeCategory.CostAssumptions, string.Empty,
            AuthoredCosts(before), AuthoredCosts(after));
        foreach (var change in authored)
        {
            if (noRealism || !realismChanged.Contains(change.Subject))
                costs.Add(change with { Subject = "Authored " + change.Subject });
        }
    }

    private static bool HasAuthoredCosts(StrategyDesignDocument? document) =>
        document is not null && DesignerAuthoredInputs.HasCostAssumptions(document);

    private static string CostSource(StrategyDesignDocument? document) =>
        HasAuthoredCosts(document) ? "Authored in the design" : "Cost and fill preset";

    private static IReadOnlyDictionary<string, string>? AuthoredCosts(StrategyDesignDocument? document) =>
        document is null ? null
            : DesignerAuthoredInputs.DescribeCosts(document).ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);

    private static StrategyVersionDiffSection Section(
        StrategyVersionChangeCategory category,
        IReadOnlyList<StrategyVersionChange> changes,
        string? notRecordedNote = null) =>
        changes.Count > 0
            ? new(category, StrategyVersionDiffTokens.Changed, changes)
            : notRecordedNote is null
                ? new(category, StrategyVersionDiffTokens.Unchanged, [])
                : new(category, StrategyVersionDiffTokens.NotRecorded, [], notRecordedNote);

    private static List<StrategyVersionChange> CompareUniverse(IReadOnlyList<string> baseUniverse, IReadOnlyList<string> targetUniverse)
    {
        var before = Normalize(baseUniverse);
        var after = Normalize(targetUniverse);
        var changes = new List<StrategyVersionChange>();
        foreach (var symbol in before.Except(after, StringComparer.Ordinal))
            changes.Add(new(StrategyVersionChangeCategory.Universe, symbol, StrategyVersionDiffTokens.Removed, symbol, null));
        foreach (var symbol in after.Except(before, StringComparer.Ordinal))
            changes.Add(new(StrategyVersionChangeCategory.Universe, symbol, StrategyVersionDiffTokens.Added, null, symbol));
        return changes;
    }

    private static string[] Normalize(IReadOnlyList<string>? symbols) =>
        (symbols ?? []).Select(static symbol => symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static void CompareDocuments(
        StrategyDesignDocument? before,
        StrategyDesignDocument? after,
        List<StrategyVersionChange> rules,
        List<StrategyVersionChange> risk,
        List<StrategyVersionChange> data)
    {
        if (before is null && after is null)
            return;

        AddValue(rules, StrategyVersionChangeCategory.DecisionRules, "Design document",
            before?.DocumentId, after?.DocumentId);
        AddValue(data, StrategyVersionChangeCategory.DataDependency, "Dataset reference",
            before?.DatasetReference, after?.DatasetReference);
        AddValue(data, StrategyVersionChangeCategory.DataDependency, "Design version",
            before?.Version, after?.Version);
        // The artifact id hashes the authored universe in order, before normalization.
        if (before is not null && after is not null && !before.Universe.SequenceEqual(after.Universe, StringComparer.Ordinal) &&
            Normalize(before.Universe).SequenceEqual(Normalize(after.Universe), StringComparer.Ordinal))
        {
            data.Add(new(StrategyVersionChangeCategory.DataDependency, "Authored universe order or spelling",
                StrategyVersionDiffTokens.Changed, string.Join(", ", before.Universe), string.Join(", ", after.Universe)));
        }

        var beforeCells = (before?.Cells ?? []).ToArray();
        var afterCells = (after?.Cells ?? []).ToArray();
        var afterById = ToLookup(afterCells, static cell => cell.CellId);
        var beforeById = ToLookup(beforeCells, static cell => cell.CellId);
        foreach (var cell in beforeCells)
        {
            var (category, sink) = Route(cell, rules, risk);
            if (!afterById.TryGetValue(cell.CellId, out var match))
            {
                sink.Add(new(category, CellSubject(cell), StrategyVersionDiffTokens.Removed, Describe(cell), null));
                continue;
            }

            // A cell that becomes or stops being a risk guard is a risk-limit change either way.
            if (IsRisk(match))
                (category, sink) = (StrategyVersionChangeCategory.RiskLimits, risk);
            var subject = CellSubject(match);
            AddValue(sink, category, $"{subject}: kind", cell.Kind, match.Kind);
            AddValue(sink, category, $"{subject}: purpose", cell.Purpose, match.Purpose);
            AddValue(sink, category, $"{subject}: source", cell.Source, match.Source);
            AddValue(sink, category, $"{subject}: disabled reason", cell.DisabledReason, match.DisabledReason);
            AddValue(sink, category, $"{subject}: fields", JoinFields(cell.FieldRefs), JoinFields(match.FieldRefs));
            AddMap(sink, category, $"{subject}: ", cell.Parameters, match.Parameters);
        }

        foreach (var cell in afterCells.Where(cell => !beforeById.ContainsKey(cell.CellId)))
        {
            var (category, sink) = Route(cell, rules, risk);
            sink.Add(new(category, CellSubject(cell), StrategyVersionDiffTokens.Added, null, Describe(cell)));
        }

        if (!beforeCells.Select(static cell => cell.CellId).SequenceEqual(afterCells.Select(static cell => cell.CellId), StringComparer.Ordinal) &&
            beforeById.Count == afterById.Count && beforeById.Keys.All(afterById.ContainsKey))
        {
            rules.Add(new(StrategyVersionChangeCategory.DecisionRules, "Cell order", StrategyVersionDiffTokens.Changed,
                string.Join(" > ", beforeCells.Select(static cell => cell.CellId)),
                string.Join(" > ", afterCells.Select(static cell => cell.CellId))));
        }

        var beforeTransitions = (before?.Transitions ?? []).ToArray();
        var afterTransitions = (after?.Transitions ?? []).ToArray();
        var afterTransitionsById = ToLookup(afterTransitions, static transition => transition.TransitionId);
        var beforeTransitionsById = ToLookup(beforeTransitions, static transition => transition.TransitionId);
        foreach (var transition in beforeTransitions)
        {
            var subject = $"Transition {transition.TransitionId}";
            if (!afterTransitionsById.TryGetValue(transition.TransitionId, out var match))
                rules.Add(new(StrategyVersionChangeCategory.DecisionRules, subject, StrategyVersionDiffTokens.Removed, Describe(transition), null));
            else
                AddValue(rules, StrategyVersionChangeCategory.DecisionRules, subject, Describe(transition), Describe(match));
        }

        foreach (var transition in afterTransitions.Where(transition => !beforeTransitionsById.ContainsKey(transition.TransitionId)))
        {
            rules.Add(new(StrategyVersionChangeCategory.DecisionRules, $"Transition {transition.TransitionId}",
                StrategyVersionDiffTokens.Added, null, Describe(transition)));
        }

        if (!beforeTransitions.Select(static transition => transition.TransitionId)
                .SequenceEqual(afterTransitions.Select(static transition => transition.TransitionId), StringComparer.Ordinal) &&
            beforeTransitionsById.Count == afterTransitionsById.Count && beforeTransitionsById.Keys.All(afterTransitionsById.ContainsKey))
        {
            rules.Add(new(StrategyVersionChangeCategory.DecisionRules, "Transition order", StrategyVersionDiffTokens.Changed,
                string.Join(" > ", beforeTransitions.Select(static transition => transition.TransitionId)),
                string.Join(" > ", afterTransitions.Select(static transition => transition.TransitionId))));
        }
    }

    private static Dictionary<string, T> ToLookup<T>(IEnumerable<T> items, Func<T, string> key)
    {
        var lookup = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in items)
            lookup.TryAdd(key(item), item);
        return lookup;
    }

    private static (StrategyVersionChangeCategory Category, List<StrategyVersionChange> Sink) Route(
        StrategyDesignCell cell, List<StrategyVersionChange> rules, List<StrategyVersionChange> risk) =>
        IsRisk(cell)
            ? (StrategyVersionChangeCategory.RiskLimits, risk)
            : (StrategyVersionChangeCategory.DecisionRules, rules);

    private static bool IsRisk(StrategyDesignCell cell) =>
        string.Equals(cell.Purpose?.Trim(), RiskPurpose, StringComparison.OrdinalIgnoreCase);

    private static bool HasRiskCells(StrategyDesignDocument? document) =>
        document?.Cells.Any(IsRisk) == true;

    private static string CellSubject(StrategyDesignCell cell) =>
        string.IsNullOrWhiteSpace(cell.Label) ? $"Cell {cell.CellId}" : $"{cell.Label} ({cell.CellId})";

    private static string Describe(StrategyDesignCell cell)
    {
        var parameters = (cell.Parameters ?? new Dictionary<string, string>())
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => $"{pair.Key}={pair.Value}");
        return string.Join("; ", new[] { $"{cell.Kind}/{cell.Purpose}", cell.Source }
            .Concat(parameters).Where(static part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string Describe(StrategyDesignTransition transition)
    {
        var text = $"{transition.FromCellId} -> {transition.ToCellId} ({transition.Kind})";
        if (!string.IsNullOrWhiteSpace(transition.Condition))
            text += $" when {transition.Condition}";
        if (transition.MaxIterations is { } iterations)
            text += $", max {iterations.ToString(CultureInfo.InvariantCulture)} iterations";
        return text;
    }

    private static string JoinFields(IReadOnlyList<string>? fields) => string.Join(", ", fields ?? []);

    private static string? Digest(string? value) => value is null ? null : Sha256Digest.ComputeUtf8(value);

    private static IReadOnlyDictionary<string, string> WithoutDerived(IReadOnlyDictionary<string, string>? parameters) =>
        (parameters ?? new Dictionary<string, string>())
            .Where(static pair => !DerivedParameterKeys.Contains(pair.Key))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);

    /// <summary>Reads the <c>Name=value|</c> canonical form; an unrecognized form is compared whole.</summary>
    private static IReadOnlyDictionary<string, string>? ParseRealism(string? canonical)
    {
        if (canonical is null)
            return null;

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in canonical.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0 || !fields.TryAdd(part[..separator], part[(separator + 1)..]))
                return new Dictionary<string, string>(StringComparer.Ordinal) { ["Execution realism"] = canonical };
        }

        return fields;
    }

    private static void AddMap(
        List<StrategyVersionChange> sink,
        StrategyVersionChangeCategory category,
        string subjectPrefix,
        IReadOnlyDictionary<string, string>? before,
        IReadOnlyDictionary<string, string>? after)
    {
        var left = before ?? new Dictionary<string, string>();
        var right = after ?? new Dictionary<string, string>();
        foreach (var key in left.Keys.Union(right.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var hasLeft = left.TryGetValue(key, out var leftValue);
            var hasRight = right.TryGetValue(key, out var rightValue);
            AddValue(sink, category, subjectPrefix + key, hasLeft ? leftValue : null, hasRight ? rightValue : null);
        }
    }

    private static void AddValue(
        List<StrategyVersionChange> sink,
        StrategyVersionChangeCategory category,
        string subject,
        string? before,
        string? after)
    {
        if (string.Equals(before, after, StringComparison.Ordinal))
            return;

        var kind = before is null ? StrategyVersionDiffTokens.Added
            : after is null ? StrategyVersionDiffTokens.Removed
            : StrategyVersionDiffTokens.Changed;
        sink.Add(new(category, subject, kind, before, after));
    }
}
