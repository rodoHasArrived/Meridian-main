using Meridian.Backtesting.WalkForward;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>How far a walk-forward study has got.</summary>
/// <param name="WindowsCompleted">Windows finished, with or without a test result.</param>
/// <param name="Windows">Windows in the study.</param>
/// <param name="BacktestsFinished">Backtests finished, including ones that produced no result.</param>
/// <param name="BacktestsPlanned">Most backtests the study can run. A window with no usable training choice skips its test run.</param>
public sealed record StrategyBuilderStudyProgress(int WindowsCompleted, int Windows, int BacktestsFinished, int BacktestsPlanned);

/// <summary>What a walk-forward study will run, or why it is refused.</summary>
internal sealed record StrategyBuilderWalkForwardPlan(
    StrategyBuilderValidation Validation,
    IReadOnlyList<IReadOnlyDictionary<string, double>> Grid,
    IReadOnlyList<WalkForwardWindow> Windows,
    StrategyBuilderWalkForwardResponse? Refusal = null)
{
    public int BacktestsPlanned => Windows.Count * (Grid.Count + 1);
}

/// <summary>State of a background study.</summary>
public enum StrategyBuilderStudyRunStatus
{
    /// <summary>Stored and waiting to start.</summary>
    Queued,

    /// <summary>Started on the host that holds the worker lock.</summary>
    Running,

    /// <summary>Finished, and its result is stored.</summary>
    Completed,

    /// <summary>Stopped without a result; the message says why.</summary>
    Failed,

    /// <summary>Stopped because someone asked for it.</summary>
    Cancelled,

    /// <summary>The host stopped while it was running. When it stopped is not known.</summary>
    Interrupted
}

/// <summary>Asks for a walk-forward study to run in the background.</summary>
/// <param name="SubmissionId">Chosen by the caller and used as the run's identifier, so sending the same request again starts nothing new.</param>
/// <param name="Request">The study.</param>
public sealed record StrategyBuilderStudyRunStart(Guid SubmissionId, StrategyBuilderWalkForwardRequest? Request);

/// <summary>Stored form of one background study.</summary>
public sealed record StrategyBuilderStudyRunRecord(
    int Version,
    string RunId,
    string TenantId,
    string CompanyId,
    StrategyBuilderStudyRunStatus Status,
    string SubmittedBy,
    DateTimeOffset SubmittedAt,
    StrategyBuilderWalkForwardRequest Request,
    int Windows,
    int BacktestsPlanned,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? FinishedAt = null,
    DateTimeOffset? InterruptionNoticedAt = null,
    DateTimeOffset? CancelRequestedAt = null,
    string? CancelRequestedBy = null,
    string? Message = null,
    string? ResultSha256 = null)
{
    /// <summary>True once the state can no longer change.</summary>
    internal bool IsFinished => Status is not (StrategyBuilderStudyRunStatus.Queued or StrategyBuilderStudyRunStatus.Running);
}

/// <summary>One background study as listed.</summary>
/// <param name="RunId">Identifier.</param>
/// <param name="Status">State.</param>
/// <param name="DefinitionName">Name of the definition studied.</param>
/// <param name="From">First day of the backtest window.</param>
/// <param name="To">Last day of the backtest window.</param>
/// <param name="Objective">What training selected on.</param>
/// <param name="SubmittedBy">Who started it.</param>
/// <param name="SubmittedAt">When it was submitted.</param>
/// <param name="Windows">Windows planned at submission.</param>
/// <param name="BacktestsPlanned">Most backtests it can run.</param>
/// <param name="StartedAt">When it started. Stored bars are read from then on, so files changed while it runs can affect it unless it uses a sealed working set.</param>
/// <param name="FinishedAt">When it finished; null while outstanding and when the host stopped under it.</param>
/// <param name="InterruptionNoticedAt">When a later host start found it had been interrupted.</param>
/// <param name="CancelRequestedAt">When cancelling was asked for.</param>
/// <param name="CancelRequestedBy">Who asked.</param>
/// <param name="Message">Why it failed.</param>
/// <param name="Progress">Progress of a running study; null when not known.</param>
/// <param name="WaitsForOwnStudy">True when a queued study waits behind another study of the same company. False says nothing about anyone else's.</param>
public sealed record StrategyBuilderStudyRunSummary(
    string RunId,
    StrategyBuilderStudyRunStatus Status,
    string DefinitionName,
    DateOnly From,
    DateOnly To,
    StrategyBuilderObjective Objective,
    string SubmittedBy,
    DateTimeOffset SubmittedAt,
    int Windows,
    int BacktestsPlanned,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? InterruptionNoticedAt,
    DateTimeOffset? CancelRequestedAt,
    string? CancelRequestedBy,
    string? Message,
    StrategyBuilderStudyProgress? Progress,
    bool WaitsForOwnStudy);

/// <summary>One background study with the request it runs.</summary>
public sealed record StrategyBuilderStudyRunDetail(StrategyBuilderStudyRunSummary Run, StrategyBuilderWalkForwardRequest Request);

/// <summary>A company's background studies, newest first.</summary>
/// <param name="Runs">The studies.</param>
/// <param name="Unreadable">Stored studies that could not be read, and so are not listed.</param>
/// <param name="AcceptingRuns">False when this host cannot start or cancel studies.</param>
public sealed record StrategyBuilderStudyRunList(IReadOnlyList<StrategyBuilderStudyRunSummary> Runs, int Unreadable, bool AcceptingRuns);

/// <summary>What became of a request to start a study.</summary>
public enum StrategyBuilderStudyRunSubmitStatus
{
    /// <summary>Stored, now or by an earlier identical request.</summary>
    Accepted,

    /// <summary>The study cannot run as asked.</summary>
    Refused,

    /// <summary>The identifier belongs to a different request.</summary>
    Conflict,

    /// <summary>The company has as many outstanding studies as it may.</summary>
    QueueFull,

    /// <summary>This host does not run background studies now.</summary>
    NotAccepting
}

/// <summary>Outcome of a request to start a study.</summary>
public sealed record StrategyBuilderStudyRunSubmission(
    StrategyBuilderStudyRunSubmitStatus Status,
    StrategyBuilderStudyRunSummary? Run = null,
    StrategyBuilderWalkForwardResponse? Refusal = null);
