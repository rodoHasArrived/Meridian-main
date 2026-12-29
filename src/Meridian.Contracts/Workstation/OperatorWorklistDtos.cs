namespace Meridian.Contracts.Workstation;

/// <summary>
/// What a saved operator worklist selects from the operator inbox. Every criterion only narrows the
/// items the caller's permissions already admit; none of them can widen account scope, change a work
/// item's state or grant authority over the workflow behind it.
/// </summary>
/// <param name="Kinds">
/// Work-item kind names (<see cref="OperatorWorkItemKindDto"/>). Empty means every kind. Kept as names
/// so a definition saved before a kind was retired still loads and reports the retired name instead
/// of silently matching everything.
/// </param>
/// <param name="MinimumTone">Lowest tone to include (Info &lt; Success &lt; Warning &lt; Critical).</param>
/// <param name="Workspaces">Workspace names to include, compared case-insensitively. Empty means every workspace.</param>
/// <param name="TextContains">Case-insensitive text matched against label, detail, run id and work-item id.</param>
/// <param name="MaxAgeHours">Only items raised within this many hours of evaluation.</param>
/// <param name="Sort">Priority (the inbox order), Newest or Oldest.</param>
public sealed record OperatorWorklistCriteriaDto(
    IReadOnlyList<string>? Kinds = null,
    OperatorWorkItemToneDto? MinimumTone = null,
    IReadOnlyList<string>? Workspaces = null,
    string? TextContains = null,
    int? MaxAgeHours = null,
    string? Sort = null);

/// <summary>
/// A part of a retained worklist this host cannot apply: a retired kind, or a field the host does not
/// recognise. It is kept with the definition and reported; it is never silently dropped or treated as
/// "match everything".
/// </summary>
/// <param name="Outcome">
/// <c>KindRetired</c> (the kind no longer exists, so it matches nothing) or <c>FieldNotRecognized</c>
/// (the field was kept but not applied).
/// </param>
public sealed record OperatorWorklistCompatibilityNoticeDto(
    string Field,
    string Value,
    string Outcome,
    string Detail);

/// <summary>One saved or built-in worklist definition.</summary>
/// <param name="Revision">Increments on every saved change; edits and deletes must name the revision they read.</param>
/// <param name="IsBuiltIn">Built-in starter worklists are read-only; save a copy to change one.</param>
public sealed record OperatorWorklistDto(
    string WorklistId,
    string Name,
    string? Description,
    OperatorWorklistCriteriaDto Criteria,
    long Revision,
    int SchemaVersion,
    bool IsBuiltIn,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    IReadOnlyList<OperatorWorklistCompatibilityNoticeDto> Compatibility);

/// <summary>The values a worklist editor may offer, so clients do not hard-code them.</summary>
public sealed record OperatorWorklistOptionsDto(
    IReadOnlyList<string> Kinds,
    IReadOnlyList<string> Tones,
    IReadOnlyList<string> Sorts,
    int MaxWorklists,
    int MaxAgeHoursLimit,
    int MaxTextLength,
    string Authority);

/// <summary>Built-in worklists followed by the signed-in operator's own, and the editor options.</summary>
public sealed record OperatorWorklistCatalogDto(
    IReadOnlyList<OperatorWorklistDto> Worklists,
    OperatorWorklistOptionsDto Options);

/// <summary>Creates a worklist (no <paramref name="ExpectedRevision"/>) or revises one (the revision last read).</summary>
public sealed record OperatorWorklistSaveRequest(
    string Name,
    string? Description,
    OperatorWorklistCriteriaDto Criteria,
    long? ExpectedRevision = null);

/// <summary>Evaluates unsaved criteria against the caller's current inbox without saving anything.</summary>
public sealed record OperatorWorklistPreviewRequest(OperatorWorklistCriteriaDto Criteria);

/// <summary>How one criterion narrowed the visible inbox.</summary>
/// <param name="ExcludedCount">Items still in play when this criterion was applied that it removed.</param>
public sealed record OperatorWorklistCriterionEffectDto(
    string Criterion,
    string Description,
    int ExcludedCount);

/// <summary>
/// A worklist applied to the caller's permission-filtered inbox: the matching items and an
/// explanation of how each criterion narrowed it.
/// </summary>
/// <param name="VisibleInboxCount">Items the caller's permissions and account scope admit before the worklist applies.</param>
public sealed record OperatorWorklistResultDto(
    string? WorklistId,
    string? Name,
    long? Revision,
    DateTimeOffset AsOf,
    IReadOnlyList<OperatorWorkItemDto> Items,
    int VisibleInboxCount,
    int MatchedCount,
    IReadOnlyList<OperatorWorklistCriterionEffectDto> Criteria,
    IReadOnlyList<OperatorWorklistCompatibilityNoticeDto> Compatibility,
    string Authority);

/// <summary>A refused worklist request; <paramref name="Code"/> is stable for clients.</summary>
public sealed record OperatorWorklistProblemDto(
    string Code,
    string Message,
    long? CurrentRevision = null);
