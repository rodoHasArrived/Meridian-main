namespace Meridian.Contracts.Workstation;

/// <summary>Tokens of the reading of a paper or live run while it runs.</summary>
public static class StrategyRunMonitoringTokens
{
    /// <summary>The trading engine of this host is running the strategy.</summary>
    public const string ActivityActive = "active";

    /// <summary>The run was paused, by an operator or because its draft asks for it. It evaluates nothing until it is resumed.</summary>
    public const string ActivityPaused = "paused";

    /// <summary>The run has no recorded end and this host's trading engine is not running it.</summary>
    public const string ActivityNotLoaded = "not-loaded";

    public const string ActivityEnded = "ended";

    /// <summary>This host has no trading engine to ask, or the reading is of an earlier moment.</summary>
    public const string ActivityUnknown = "unknown";

    /// <summary>A stated limit was passed.</summary>
    public const string SeverityAct = "act";

    /// <summary>Something a reviewer should look at.</summary>
    public const string SeverityReview = "review";

    public const string SeverityInformation = "information";

    /// <summary>The largest measured fall is above the loss tolerance the run was approved under.</summary>
    public const string FindingLossToleranceExceeded = "loss-tolerance-exceeded";

    /// <summary>Start of the code of a measure outside its range from research; the measure's code follows.</summary>
    public const string FindingOutsideResearchPrefix = "outside-research/";

    /// <summary>Every order the current activation placed was refused.</summary>
    public const string FindingOrdersAllRefused = "orders-all-refused";

    /// <summary>The run is open and nothing of it has been seen for the last weekdays.</summary>
    public const string FindingNoRecentActivity = "no-recent-activity";

    /// <summary>The run is open and this host's trading engine is not running it.</summary>
    public const string FindingNotLoaded = "not-loaded";

    /// <summary>A stored observation cannot be read, so the figures can be incomplete.</summary>
    public const string FindingObservationsUnreadable = "observations-unreadable";

    /// <summary>The run could not be read at all, so nothing is known of what it shows. Reported by the review queue.</summary>
    public const string FindingMonitoringUnreadable = "monitoring-unreadable";

    public const string FindingNoObservations = "no-observations";
    public const string FindingNoResearch = "no-research";
    public const string FindingToleranceNotStated = "tolerance-not-stated";
    public const string FindingToleranceUnmeasured = "tolerance-unmeasured";

    /// <summary>What the run was approved under cannot be read, so a tolerance it stated is not applied.</summary>
    public const string FindingApprovalUnreadable = "approval-unreadable";

    /// <summary>The draft asks for a pause when the tolerance is passed, and the fall cannot be measured.</summary>
    public const string FindingPauseCannotAct = "pause-cannot-act";
    public const string FindingCapitalDiffers = "capital-differs";
    public const string FindingRestarted = "restarted";

    /// <summary>Retained when an activation began, before it processed anything.</summary>
    public const string ObservationOpened = "opened";

    /// <summary>Retained when the first market event of a later date closed the day.</summary>
    public const string ObservationDayClose = "day-close";

    /// <summary>Retained when an activation ended in order: the run ended, or the host shut down.</summary>
    public const string ObservationEnded = "ended";

    /// <summary>Retained when an activation failed. Its last figures can be incomplete.</summary>
    public const string ObservationFailed = "failed";
}

/// <summary>
/// What a paper or live run had done since its current activation, retained when the activation
/// began, at each day close, and when it ended. Every figure is cumulative over the activation. An observation is
/// never edited and is not a ledger record.
/// </summary>
/// <param name="ActivationId">The activation the figures belong to. A host restart begins a new one.</param>
/// <param name="ActivationStartedAt">When that activation began.</param>
/// <param name="ResumesRun">
/// True when the run had been active before this activation. Unless <paramref name="ContinuesRunBook"/>
/// is true, the engine's book for the run then starts again without the holdings the run already had.
/// </param>
/// <param name="Kind">One of the <see cref="StrategyRunMonitoringTokens"/> observation kinds.</param>
/// <param name="Sequence">1 for the activation's first observation, increasing by one.</param>
/// <param name="SessionDate">The market date closed, in UTC as the engine keeps its days.</param>
/// <param name="StartingCapital">
/// The equity the activation began with. When the run's book is continued, the equity the previous
/// activation ended with.
/// </param>
/// <param name="DescribesWholeAccount">
/// True when cash, equity and drawdown were read from the run's financial account, which can hold
/// other activity. They are then not this run's own figures.
/// </param>
/// <param name="MaxDrawdown">
/// Largest fall from a peak between day closes, as an amount. When the run's book is continued, it is
/// measured from the run's first activation.
/// </param>
/// <param name="MaxDrawdownFraction">Largest fall from a peak between day closes, as a fraction of the peak.</param>
/// <param name="OpenPositions">How many instruments the run held when observed.</param>
/// <param name="TradedNotional">Sum of |quantity| x quoted fill price, with no contract multiplier.</param>
/// <param name="FillPrincipal">Sum of the fills' principal in execution sizing.</param>
/// <param name="FillsWithReportedCommission">Fills whose report stated a commission, zero included.</param>
/// <param name="LastMarketEventAt">Time of the last market event the run processed; null when none.</param>
/// <param name="OrdersAwaitingApproval">Orders held for governed risk approval when observed.</param>
/// <param name="OrdersWorking">Orders sent and not finished when observed.</param>
/// <param name="PreviousActivationId">
/// The activation the run record names before this one; null when it names none. An activation that
/// is named and has no observation of its own is a gap in the record.
/// </param>
/// <param name="HoldingMarks">The price each holding was valued at; null when the run's own book was not read, or in an older record.</param>
/// <param name="ContinuesRunBook">
/// True when this activation of a restarted run is valued from the run's own capital, fills and
/// holdings, rebuilt from its journal and checked against its last observation.
/// </param>
/// <param name="RunBookGap">Why the book of a restarted run could not be continued; null otherwise.</param>
/// <param name="OrdersNotAccounted">
/// Orders the run stopped tracking without knowing all they filled: a fill reported without a price,
/// or a send that failed. The run's holdings are not certain while this is above zero.
/// </param>
public sealed record StrategyRunObservationDto(
    string ObservationId,
    string RunId,
    string ActivationId,
    DateTimeOffset ActivationStartedAt,
    bool ResumesRun,
    string Kind,
    int Sequence,
    DateOnly SessionDate,
    DateTimeOffset ObservedAt,
    decimal StartingCapital,
    decimal Cash,
    decimal Equity,
    bool DescribesWholeAccount,
    decimal MaxDrawdown,
    decimal MaxDrawdownFraction,
    int OpenPositions,
    int FillCount,
    decimal TradedNotional,
    decimal FillPrincipal,
    decimal Commissions,
    int FillsWithReportedCommission,
    long EventsProcessed,
    DateTimeOffset? LastMarketEventAt,
    int OrdersPlaced,
    int OrdersRefused,
    int OrdersAwaitingApproval,
    int OrdersWorking,
    string? PreviousActivationId = null,
    IReadOnlyDictionary<string, decimal>? HoldingMarks = null,
    bool ContinuesRunBook = false,
    string? RunBookGap = null,
    int OrdersNotAccounted = 0);

/// <summary>What the trading engine is doing with a run at the moment it is asked.</summary>
/// <param name="Status">One of the <see cref="StrategyRunMonitoringTokens"/> activity values.</param>
public sealed record StrategyRunActivityDto(
    string Status,
    string Detail,
    DateTimeOffset? ActivationStartedAt = null,
    DateTimeOffset? LastMarketEventAt = null,
    long? EventsProcessed = null);

/// <summary>One thing the reading found.</summary>
/// <param name="Severity">One of the <see cref="StrategyRunMonitoringTokens"/> severities. It orders attention; it is not a risk measure.</param>
/// <param name="Since">
/// When the observation that first showed it, without a break until now, was retained. Null for a
/// finding that is not read from the observations.
/// </param>
public sealed record StrategyRunMonitoringFindingDto(
    string Code,
    string Severity,
    string Summary,
    string Detail,
    DateTimeOffset? Since = null);

/// <summary>
/// The run's largest measured fall beside the loss tolerance of the deployment draft its promotion
/// cited. A null figure was not stated or not measured; it is not zero.
/// </summary>
/// <param name="DraftId">The cited draft; null when the promotion cited none.</param>
/// <param name="Currency">The currency the draft states. The run's amount is in its book's currency, which is not verified.</param>
/// <param name="RunCapital">The capital the run's first observed activation began with.</param>
/// <param name="MaxDrawdown">Largest measured fall from a peak between day closes, as an amount.</param>
/// <param name="Exceeded">Null when the comparison could not be made.</param>
/// <param name="OnExceeded">
/// What the draft chose for a passed tolerance: <see cref="StrategyDeploymentDraftTokens.LossToleranceActionWarn"/> or
/// <see cref="StrategyDeploymentDraftTokens.LossToleranceActionPause"/>. Null when no tolerance is stated.
/// </param>
public sealed record StrategyRunToleranceReadingDto(
    string? DraftId,
    int? DraftRevision,
    decimal? LossTolerance,
    string? Currency,
    decimal? PlannedCapital,
    decimal? RunCapital,
    decimal? MaxDrawdown,
    bool? Exceeded,
    string? OnExceeded = null);

/// <summary>
/// A paper or live run as its retained observations describe it: what it did, beside the backtest
/// it descends from and the tolerance it was approved under. Reading it changes nothing.
/// </summary>
/// <param name="AsOf">The moment the reading describes. Observations retained later are left out.</param>
/// <param name="Observed">The window the figures cover; null when nothing was observed.</param>
/// <param name="Measures">The same measures and ranges as the comparison of an ended run with research.</param>
/// <param name="Observations">The most recent observations, newest first.</param>
/// <param name="ObservationCount">How many observations were read, before the list was cut.</param>
public sealed record StrategyRunMonitoringDto(
    string RunId,
    string RunMode,
    string StrategyId,
    string StrategyName,
    DateTimeOffset AsOf,
    StrategyRunActivityDto Activity,
    string Summary,
    IReadOnlyList<StrategyRunMonitoringFindingDto> Findings,
    string? ResearchRunId,
    bool? SameStrategyVersion,
    StrategyRunBehaviourWindowDto? Observed,
    StrategyRunBehaviourWindowDto? Research,
    IReadOnlyList<StrategyRunBehaviourMeasureDto> Measures,
    StrategyRunToleranceReadingDto Tolerance,
    IReadOnlyList<StrategyRunObservationDto> Observations,
    int ObservationCount,
    int UnreadableRecords,
    string Method,
    string AuthorityStatement);
