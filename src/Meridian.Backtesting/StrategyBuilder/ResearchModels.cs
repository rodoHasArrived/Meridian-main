using System.Text.Json.Serialization;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Domain.Models;
using Meridian.Strategies.Artifacts;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Only the authenticated workstation or a validated stored job supplies this pair.</summary>
public sealed record ResearchScope(string TenantId, string CompanyId)
{
    internal string Key => StrategyDefinitionStore.ScopeKey(TenantId, CompanyId);
}

/// <summary>Editable project fields. Ownership, scope and timestamps are assigned by the server.</summary>
public sealed record ResearchProjectInput(
    string Name, string? Description = null, string? Hypothesis = null,
    IReadOnlyList<string>? Tags = null, IReadOnlyList<string>? DefinitionIds = null);

public sealed record ResearchProjectUpdate(int ExpectedRevision, ResearchProjectInput Project, string? BaselineExperimentId = null);

public sealed record ResearchProjectArchive(int ExpectedRevision);

/// <summary>One revision. The store retains previous revisions, including who changed the baseline.</summary>
public sealed record ResearchProject(
    string ProjectId, ResearchScope Scope, string Owner, string Name, string? Description, string? Hypothesis,
    IReadOnlyList<string> Tags, IReadOnlyList<string> DefinitionIds, string? BaselineExperimentId,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string UpdatedBy, int Revision, bool Archived);

public sealed record ResearchPage<T>(IReadOnlyList<T> Items, int Offset, int? NextOffset);

public enum ResearchDatasetStatus
{
    VerifiedImmutable,
    Mutable,
    Missing,
    Incomplete,
    Changed,
    Unavailable
}

/// <summary>Integrity is about the selected partitions only. It does not prove the outcome is reproducible.</summary>
public sealed record ResearchDataset(
    ResearchDatasetStatus Status, string? WorkingSetId, string? DatasetIdentity,
    DateTimeOffset? VerifiedAt, IReadOnlyList<string> Findings, bool ReplayPermitted);

/// <summary>
/// Configure one saved revision or explicitly reference a historical backtest, never both.
/// An override changes the experiment inputs, not the stored definition or its revision.
/// </summary>
public sealed record ResearchExperimentCreate(
    int ExpectedProjectRevision, string DefinitionId, string DefinitionRevision,
    StrategyBuilderBacktestRequest? Assumptions = null, string? ParentExperimentId = null,
    IReadOnlyDictionary<string, double>? ParameterOverrides = null, string? SourceEvidenceId = null);

/// <summary>Configuration state. Job progress belongs to the individual attempt.</summary>
public enum ResearchExperimentStatus
{
    Configured,
    Historical
}

/// <summary>
/// Immutable inputs. For an existing record the original runtime metadata may be unknown.
/// The artifact is a scoped research snapshot, never an executable artifact.
/// </summary>
public sealed record ResearchExperiment(
    string ExperimentId, string ProjectId, int ProjectRevision, ResearchScope Scope, string? ParentExperimentId,
    string DefinitionId, string DefinitionRevision, StrategyAuthoringRoute AuthoringRoute, string? StrategyArtifactId,
    IReadOnlyDictionary<string, double> Parameters, IReadOnlyList<string> Universe,
    StrategyBuilderBacktestRequest Assumptions, ResearchDataset Dataset,
    string? Currency, string? PriceBasis, string? Calendar, string? EngineVersion,
    string? SourceEvidenceId, string CreatedBy, DateTimeOffset CreatedAt, ResearchExperimentStatus Status,
    string? SourceOutcomeFingerprint = null);

public enum ResearchAttemptKind
{
    Backtest,
    RecordBacktest,
    Reproduce
}

/// <summary>Repeat a submission verbatim to read its receipt. A new evaluation needs a new submission.</summary>
public sealed record ResearchSubmission(
    Guid SubmissionId, [property: JsonRequired] ResearchAttemptKind Kind,
    string? SourceAttemptId = null, string? RetryOfAttemptId = null);

public enum ResearchReproductionStatus
{
    NotAttempted,
    Reproduced,
    Diverged,
    Unavailable
}

/// <summary>Progress is unknown until an observation exists. There is no estimated percentage.</summary>
public enum ResearchProgress
{
    CheckingInputs,
    RunningBacktest,
    Comparing,
    Saving
}

/// <summary>One durable submission receipt and its state. Terminal attempts are never rewritten.</summary>
public sealed record ResearchAttempt(
    string AttemptId, string ExperimentId, string ProjectId, Guid SubmissionId, string RequestFingerprint,
    ResearchAttemptKind Kind, string? SourceAttemptId, string? RetryOfAttemptId,
    string SubmittedBy, DateTimeOffset SubmittedAt, StrategyBuilderStudyRunStatus Status,
    DateTimeOffset? StartedAt = null, DateTimeOffset? CompletedAt = null, DateTimeOffset? InterruptionNoticedAt = null,
    DateTimeOffset? CancelRequestedAt = null, string? CancelRequestedBy = null,
    string? ResultId = null, string? EvidenceId = null, string? ReproductionCheckId = null,
    ResearchReproductionStatus Reproduction = ResearchReproductionStatus.NotAttempted,
    string? Failure = null, ResearchProgress? Progress = null, ResearchDatasetStatus? DatasetStatus = null,
    string? SourceEvidenceId = null);

/// <summary>Actual backtest output, not a strategy run, a deployment, or permission to trade.</summary>
public sealed record ResearchHistoricalResult(
    string ResultId, string AttemptId, string ExperimentId, string EngineVersion,
    StrategyBuilderBacktestEvidence Backtest, IReadOnlyList<string> Warnings, ResearchDataset Dataset,
    IReadOnlyList<StrategyBuilderDataSource>? DataSources, DateTimeOffset? DataReceivedThroughUtc,
    BenchmarkRelativeMetrics? Benchmark, IReadOnlyList<BacktestInstrumentCoverage>? InstrumentCoverage,
    string? SecurityInputsHash, IReadOnlyList<string>? Differences = null,
    string? SourceMixHash = null, IReadOnlyList<BacktestDataRevision>? DataRevisions = null,
    ComposedDataQualityReport? DataQuality = null,
    IReadOnlyDictionary<string, HistoricalPriceBasis>? ObservedPriceBases = null,
    string? ReplayBarsHash = null);

/// <summary>The two later deployment identities are deliberately nullable. No name or time matching.</summary>
public sealed record ResearchLineage(
    string ProjectId, int ProjectRevision, string DefinitionId, string DefinitionRevision, string ExperimentId,
    string? ParentExperimentId, string? AttemptId, string? SourceAttemptId, string? ResultId,
    string? EvidenceId, string? ReproductionCheckId, string? PublishedRunId, string? ResearchArtifactId,
    string? ExecutableArtifactId, string? PaperDeploymentId, string? LiveDeploymentId,
    ResearchDataset OriginalDataset, ResearchDataset CurrentDataset, ResearchReproductionStatus Reproduction,
    IReadOnlyList<string> Limitations, string? SourceEvidenceId = null, string? SourcePublishedRunId = null);

public enum ResearchErrorCode
{
    InvalidRequest,
    NotFound,
    RevisionConflict,
    Archived,
    SubmissionConflict,
    ResultUnavailable,
    QueueFull,
    WorkerUnavailable,
    StorageUnavailable,
    IntegrityFailure
}

public sealed record ResearchError(ResearchErrorCode Code, string Error, int? CurrentRevision = null);

/// <summary>Expected refusals cross the endpoint boundary without leaking storage paths.</summary>
public sealed class ResearchException(ResearchErrorCode code, string message, int? currentRevision = null) : Exception(message)
{
    public ResearchError Error { get; } = new(code, message, currentRevision);

    internal static ResearchException Invalid(string message) => new(ResearchErrorCode.InvalidRequest, message);

    internal static ResearchException Missing() => new(ResearchErrorCode.NotFound, "The research record or reference was not found.");

    internal static ResearchException Damaged() => new(ResearchErrorCode.IntegrityFailure, "The research record could not be verified.");
}
