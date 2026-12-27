namespace Meridian.Contracts.Workstation;

/// <summary>Metric identifiers a portfolio watch condition can measure.</summary>
public static class PortfolioWatchMetrics
{
    public const string GrossExposure = "gross-exposure";
    public const string NetExposure = "net-exposure";
    public const string SymbolShareOfGross = "symbol-share-of-gross";
    public const string UnrealisedLoss = "unrealised-loss";
    public const string PositionCount = "position-count";
}

/// <summary>Units a watch threshold is expressed in.</summary>
public static class PortfolioWatchUnits
{
    /// <summary>Base-currency amount, valued on the same cost basis as <c>/api/portfolio/exposure</c>.</summary>
    public const string Money = "money";

    /// <summary>A percentage from 0 to 100.</summary>
    public const string Percent = "percent";

    /// <summary>A whole number of positions.</summary>
    public const string Count = "count";
}

/// <summary>How a measured value is compared with the threshold.</summary>
public static class PortfolioWatchComparators
{
    public const string Above = "above";
    public const string Below = "below";
}

/// <summary>Who can see and change a watch condition.</summary>
public static class PortfolioWatchVisibility
{
    /// <summary>Visible to and editable by its owner only.</summary>
    public const string Personal = "personal";

    /// <summary>Readable by every trade reader; changed only with config authority.</summary>
    public const string Shared = "shared";
}

/// <summary>
/// The only action a watch condition can take. A condition never blocks, sizes or submits orders and
/// never changes a governed risk limit; any other action is refused.
/// </summary>
public static class PortfolioWatchActions
{
    public const string FlagForInvestigation = "flag-for-investigation";
}

/// <summary>Outcome of evaluating one condition.</summary>
public static class PortfolioWatchStates
{
    public const string Flagged = "flagged";
    public const string Clear = "clear";

    /// <summary>The value could not be measured, so the condition is neither flagged nor clear.</summary>
    public const string NotEvaluable = "not-evaluable";
}

/// <summary>What a metric measures, its unit and the thresholds it accepts. Drives the editor.</summary>
public sealed record PortfolioWatchMetricDescriptorDto(
    string Metric,
    string Label,
    string Unit,
    string Description,
    decimal? MinimumThreshold,
    decimal? MaximumThreshold,
    bool AllowsSymbol);

/// <summary>The editable part of a watch condition. Every revision stores one of these whole.</summary>
public sealed record PortfolioWatchConditionDefinitionDto(
    string Name,
    string Metric,
    string Comparator,
    decimal Threshold,
    string? Symbol = null,
    string? Action = null,
    string? Note = null);

public sealed record PortfolioWatchConditionRevisionDto(
    int Revision,
    PortfolioWatchConditionDefinitionDto Definition,
    string ChangedBy,
    DateTimeOffset ChangedAtUtc,
    string Reason,
    int? RestoredFromRevision);

/// <summary>
/// One retained evaluation. It records the revision and threshold it used, so a later revision never
/// changes what an earlier evaluation meant. <see cref="Changed"/> compares with the same evaluator's
/// previous evaluation of the same condition.
/// </summary>
public sealed record PortfolioWatchEvaluationDto(
    string ConditionId,
    int Revision,
    string State,
    decimal? ObservedValue,
    decimal Threshold,
    string Unit,
    string Explanation,
    string? PreviousState,
    bool Changed,
    string EvaluatedBy,
    DateTimeOffset EvaluatedAtUtc);

public sealed record PortfolioWatchConditionDto(
    string ConditionId,
    string Visibility,
    string Owner,
    bool IsArchived,
    PortfolioWatchConditionRevisionDto Current,
    IReadOnlyList<PortfolioWatchConditionRevisionDto> History,
    PortfolioWatchEvaluationDto? LastEvaluation,
    IReadOnlyList<string> CompatibilityNotes);

/// <summary>Response of <c>GET /api/portfolio/watch-conditions</c>.</summary>
public sealed record PortfolioWatchConditionCatalogDto(
    int SchemaVersion,
    IReadOnlyList<PortfolioWatchMetricDescriptorDto> Metrics,
    IReadOnlyList<PortfolioWatchConditionDto> Conditions,
    IReadOnlyList<string> CompatibilityNotes,
    string Authority);

public sealed record CreatePortfolioWatchConditionRequest(
    string Visibility,
    PortfolioWatchConditionDefinitionDto Definition,
    string Reason);

public sealed record RevisePortfolioWatchConditionRequest(
    int ExpectedRevision,
    PortfolioWatchConditionDefinitionDto Definition,
    string Reason);

public sealed record RestorePortfolioWatchConditionRequest(
    int ExpectedRevision,
    int Revision,
    string Reason);

public sealed record ArchivePortfolioWatchConditionRequest(
    int ExpectedRevision,
    string Reason);

/// <summary>A draft definition to measure against current exposure without saving anything.</summary>
public sealed record PreviewPortfolioWatchConditionRequest(
    PortfolioWatchConditionDefinitionDto Definition);

/// <summary>
/// What the draft would report right now, and what the preview cannot establish. Nothing is saved
/// and no evaluation is retained.
/// </summary>
public sealed record PortfolioWatchConditionPreviewDto(
    PortfolioWatchConditionDefinitionDto Definition,
    string Unit,
    string State,
    decimal? ObservedValue,
    string Explanation,
    DateTimeOffset AsOf,
    IReadOnlyList<string> Limitations);

/// <summary>Response of <c>POST /api/portfolio/watch-conditions/evaluate</c>.</summary>
public sealed record PortfolioWatchEvaluationRunDto(
    DateTimeOffset AsOf,
    IReadOnlyList<PortfolioWatchEvaluationDto> Results,
    IReadOnlyList<string> Limitations);
