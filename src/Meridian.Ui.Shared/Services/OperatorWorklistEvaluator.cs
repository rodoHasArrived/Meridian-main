using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>A refused worklist request. <see cref="Code"/> is stable for clients; <see cref="StatusCode"/> is the HTTP status.</summary>
public sealed class OperatorWorklistException(string code, string message, int statusCode, long? currentRevision = null)
    : InvalidOperationException(message)
{
    public string Code { get; } = code;

    public int StatusCode { get; } = statusCode;

    public long? CurrentRevision { get; } = currentRevision;
}

/// <summary>
/// The one definition of what a worklist may say and how it is applied. Worklists only narrow the
/// operator inbox the caller's permissions already admit: the evaluator never adds items, never
/// changes them and never reads a source the inbox did not.
/// </summary>
public static class OperatorWorklistEvaluator
{
    public const int SchemaVersion = 1;
    public const int MaxWorklistsPerOperator = 25;
    public const int MaxAgeHoursLimit = 2160;
    public const int MaxNameLength = 80;
    public const int MaxDescriptionLength = 280;
    public const int MaxTextLength = 100;
    public const int MaxWorkspaces = 10;
    public const int MaxWorkspaceLength = 64;

    public const string SortPriority = "Priority";
    public const string SortNewest = "Newest";
    public const string SortOldest = "Oldest";

    public const string OutcomeKindRetired = "KindRetired";
    public const string OutcomeFieldNotRecognized = "FieldNotRecognized";

    public const string Authority =
        "Personal view over the inbox your permissions admit. A worklist narrows what you see; it does not change, " +
        "assign, approve or resolve any work item, and it cannot widen account scope.";

    private static readonly string[] Sorts = [SortPriority, SortNewest, SortOldest];

    /// <summary>Read-only starter worklists every operator sees; saving a copy makes it editable.</summary>
    public static IReadOnlyList<OperatorWorklistDto> BuiltIns { get; } =
    [
        BuiltIn("builtin-needs-attention", "Needs attention",
            "Critical and warning items, highest priority first.",
            new OperatorWorklistCriteriaDto(MinimumTone: OperatorWorkItemToneDto.Warning, Sort: SortPriority)),
        BuiltIn("builtin-reconciliation-and-close", "Reconciliation and close",
            "Reconciliation breaks, broker execution reconciliation and ledger period close.",
            new OperatorWorklistCriteriaDto(
                Kinds:
                [
                    nameof(OperatorWorkItemKindDto.ReconciliationBreak),
                    nameof(OperatorWorkItemKindDto.BrokerExecutionReconciliation),
                    nameof(OperatorWorkItemKindDto.LedgerPeriodClose)
                ],
                Sort: SortOldest)),
        BuiltIn("builtin-review-and-approval", "Review and approval",
            "Orders parked by risk checks, bank payments, promotion reviews, report-pack approvals, run evidence gaps, discovery changes and run reviews.",
            new OperatorWorklistCriteriaDto(
                Kinds:
                [
                    nameof(OperatorWorkItemKindDto.RiskEscalationApproval),
                    nameof(OperatorWorkItemKindDto.PaymentApproval),
                    nameof(OperatorWorkItemKindDto.PromotionReview),
                    nameof(OperatorWorkItemKindDto.ReportPackApproval),
                    nameof(OperatorWorkItemKindDto.RunEvidenceGap),
                    nameof(OperatorWorkItemKindDto.DiscoveryMembershipChange),
                    nameof(OperatorWorkItemKindDto.StrategyRunReview)
                ],
                Sort: SortPriority))
    ];

    public static OperatorWorklistOptionsDto Options { get; } = new(
        Enum.GetNames<OperatorWorkItemKindDto>(),
        Enum.GetNames<OperatorWorkItemToneDto>(),
        Sorts,
        MaxWorklistsPerOperator,
        MaxAgeHoursLimit,
        MaxTextLength,
        Authority);

    public static bool IsBuiltInId(string worklistId) =>
        BuiltIns.Any(item => string.Equals(item.WorklistId, worklistId, StringComparison.Ordinal));

    /// <summary>
    /// Validates and normalizes criteria for saving or previewing. Unknown kinds and sorts are refused
    /// here: only definitions retained before a change can carry them, and those load with an explicit
    /// compatibility notice instead.
    /// </summary>
    public static OperatorWorklistCriteriaDto Normalize(OperatorWorklistCriteriaDto? criteria)
    {
        if (criteria is null)
        {
            throw Invalid("Worklist criteria are required.");
        }

        var kinds = new List<string>();
        foreach (var raw in criteria.Kinds ?? [])
        {
            var value = raw?.Trim();
            if (string.IsNullOrEmpty(value) || !Enum.TryParse<OperatorWorkItemKindDto>(value, ignoreCase: true, out var kind)
                || !Enum.IsDefined(kind) || int.TryParse(value, out _))
            {
                throw Invalid($"'{raw}' is not a work-item kind. Choose from: {string.Join(", ", Enum.GetNames<OperatorWorkItemKindDto>())}.");
            }

            var name = kind.ToString();
            if (!kinds.Contains(name, StringComparer.Ordinal))
            {
                kinds.Add(name);
            }
        }

        if (criteria.MinimumTone is { } tone && !Enum.IsDefined(tone))
        {
            throw Invalid("Minimum tone must be Info, Success, Warning or Critical.");
        }

        var workspaces = new List<string>();
        foreach (var raw in criteria.Workspaces ?? [])
        {
            var value = raw?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (value.Length > MaxWorkspaceLength || value.Any(char.IsControl))
            {
                throw Invalid($"Workspace names must be at most {MaxWorkspaceLength} printable characters.");
            }

            if (!workspaces.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                workspaces.Add(value);
            }
        }

        if (workspaces.Count > MaxWorkspaces)
        {
            throw Invalid($"A worklist can name at most {MaxWorkspaces} workspaces.");
        }

        var text = criteria.TextContains?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            text = null;
        }
        else if (text.Length > MaxTextLength || text.Any(char.IsControl))
        {
            throw Invalid($"Search text must be at most {MaxTextLength} printable characters.");
        }

        if (criteria.MaxAgeHours is { } hours && (hours < 1 || hours > MaxAgeHoursLimit))
        {
            throw Invalid($"Maximum age must be between 1 and {MaxAgeHoursLimit} hours.");
        }

        var sort = string.IsNullOrWhiteSpace(criteria.Sort) ? SortPriority : criteria.Sort.Trim();
        var knownSort = Sorts.FirstOrDefault(candidate => string.Equals(candidate, sort, StringComparison.OrdinalIgnoreCase))
            ?? throw Invalid($"Sort must be one of: {string.Join(", ", Sorts)}.");

        return new OperatorWorklistCriteriaDto(kinds, criteria.MinimumTone, workspaces, text, criteria.MaxAgeHours, knownSort);
    }

    /// <summary>Validates a worklist name and optional description.</summary>
    public static (string Name, string? Description) NormalizeLabel(string? name, string? description)
    {
        var trimmedName = name?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > MaxNameLength || trimmedName.Any(char.IsControl))
        {
            throw Invalid($"Name the worklist with 1 to {MaxNameLength} printable characters.");
        }

        var trimmedDescription = description?.Trim();
        if (string.IsNullOrEmpty(trimmedDescription))
        {
            trimmedDescription = null;
        }
        else if (trimmedDescription.Length > MaxDescriptionLength || trimmedDescription.Any(c => char.IsControl(c) && c is not '\n'))
        {
            throw Invalid($"The description must be at most {MaxDescriptionLength} characters.");
        }

        return (trimmedName, trimmedDescription);
    }

    /// <summary>
    /// Applies <paramref name="criteria"/> to an inbox that has already been filtered by the caller's
    /// permissions and account scope, and explains how each criterion narrowed it.
    /// </summary>
    public static OperatorWorklistResultDto Evaluate(
        OperatorInboxDto inbox,
        OperatorWorklistCriteriaDto criteria,
        IReadOnlyList<OperatorWorklistCompatibilityNoticeDto>? compatibility = null,
        OperatorWorklistDto? worklist = null)
    {
        ArgumentNullException.ThrowIfNull(inbox);
        ArgumentNullException.ThrowIfNull(criteria);

        var asOf = inbox.AsOf;
        IEnumerable<OperatorWorkItemDto> remaining = inbox.Items;
        var effects = new List<OperatorWorklistCriterionEffectDto>();

        var kindNames = criteria.Kinds ?? [];
        if (kindNames.Count > 0)
        {
            // A retired kind matches nothing: a worklist that named only retired kinds shows an empty
            // list with a notice rather than quietly widening to every kind.
            var kinds = kindNames
                .Select(static name => Enum.TryParse<OperatorWorkItemKindDto>(name, ignoreCase: false, out var kind) && Enum.IsDefined(kind)
                    ? (OperatorWorkItemKindDto?)kind
                    : null)
                .OfType<OperatorWorkItemKindDto>()
                .ToHashSet();
            remaining = Narrow(remaining, item => kinds.Contains(item.Kind), "Kinds",
                $"Kind is {string.Join(" or ", kindNames)}", effects);
        }

        if (criteria.MinimumTone is { } minimumTone)
        {
            remaining = Narrow(remaining, item => item.Tone >= minimumTone, "MinimumTone",
                $"Tone is {minimumTone} or higher", effects);
        }

        var workspaces = criteria.Workspaces ?? [];
        if (workspaces.Count > 0)
        {
            remaining = Narrow(remaining,
                item => item.Workspace is { } workspace && workspaces.Contains(workspace, StringComparer.OrdinalIgnoreCase),
                "Workspaces", $"Workspace is {string.Join(" or ", workspaces)}", effects);
        }

        if (criteria.MaxAgeHours is { } maxAgeHours)
        {
            var cutoff = asOf.AddHours(-maxAgeHours);
            remaining = Narrow(remaining, item => item.CreatedAt >= cutoff, "MaxAgeHours",
                $"Raised in the last {maxAgeHours} hour{(maxAgeHours == 1 ? string.Empty : "s")}", effects);
        }

        if (!string.IsNullOrWhiteSpace(criteria.TextContains))
        {
            var text = criteria.TextContains.Trim();
            remaining = Narrow(remaining, item => MatchesText(item, text), "TextContains",
                $"Mentions \"{text}\"", effects);
        }

        var matched = remaining.ToList();
        var sort = Sorts.FirstOrDefault(candidate => string.Equals(candidate, criteria.Sort, StringComparison.OrdinalIgnoreCase))
            ?? SortPriority;
        IReadOnlyList<OperatorWorkItemDto> ordered = sort switch
        {
            SortNewest => matched
                .OrderByDescending(static item => item.CreatedAt)
                .ThenBy(static item => item.WorkItemId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            SortOldest => matched
                .OrderBy(static item => item.CreatedAt)
                .ThenBy(static item => item.WorkItemId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            // The inbox is already in priority order; keep it.
            _ => matched
        };

        if (effects.Count == 0)
        {
            effects.Add(new OperatorWorklistCriterionEffectDto("None", "Every visible inbox item", 0));
        }

        return new OperatorWorklistResultDto(
            worklist?.WorklistId,
            worklist?.Name,
            worklist?.Revision,
            asOf,
            ordered,
            inbox.Items.Count,
            ordered.Count,
            effects,
            compatibility ?? worklist?.Compatibility ?? [],
            Authority);
    }

    private static IEnumerable<OperatorWorkItemDto> Narrow(
        IEnumerable<OperatorWorkItemDto> items,
        Func<OperatorWorkItemDto, bool> keep,
        string criterion,
        string description,
        List<OperatorWorklistCriterionEffectDto> effects)
    {
        var before = items.ToList();
        var after = before.Where(keep).ToList();
        effects.Add(new OperatorWorklistCriterionEffectDto(criterion, description, before.Count - after.Count));
        return after;
    }

    private static bool MatchesText(OperatorWorkItemDto item, string text) =>
        Contains(item.Label, text) || Contains(item.Detail, text) || Contains(item.RunId, text) || Contains(item.WorkItemId, text);

    private static bool Contains(string? value, string text) =>
        value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;

    private static OperatorWorklistDto BuiltIn(string id, string name, string description, OperatorWorklistCriteriaDto criteria) =>
        new(id, name, description, criteria, Revision: 0, SchemaVersion, IsBuiltIn: true, CreatedAt: null, UpdatedAt: null, Compatibility: []);

    private static OperatorWorklistException Invalid(string message) => new("invalid_criteria", message, 400);
}
