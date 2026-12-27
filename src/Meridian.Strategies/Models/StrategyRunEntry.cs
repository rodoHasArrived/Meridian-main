using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Artifacts;

namespace Meridian.Strategies.Models;

/// <summary>
/// Out-of-sample robustness evidence recorded for a run from a walk-forward analysis.
/// Consumed by the promotion policy so eligibility is not judged on a single
/// full-period backtest alone.
/// </summary>
/// <param name="OutOfSampleSharpeRatio">Sharpe ratio of the stitched out-of-sample equity curve.</param>
/// <param name="OutOfSampleMaxDrawdownPercent">Max drawdown of the stitched out-of-sample curve.</param>
/// <param name="DegradationRatio">Mean out-of-sample / in-sample objective ratio (1.0 = no degradation).</param>
/// <param name="WindowCount">Number of walk-forward windows evaluated.</param>
/// <param name="RecordedAt">When the evidence was recorded.</param>
/// <param name="SourceReference">Optional pointer to the retained walk-forward report.</param>
public sealed record StrategyRunWalkForwardEvidence(
    double OutOfSampleSharpeRatio,
    decimal OutOfSampleMaxDrawdownPercent,
    double DegradationRatio,
    int WindowCount,
    DateTimeOffset RecordedAt,
    string? SourceReference = null)
{
    /// <summary>
    /// The <see cref="RetainedWalkForwardReport"/> the figures were derived from. Null on evidence
    /// recorded before reports were retained; the live promotion gate does not accept that evidence.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportId { get; init; }

    /// <summary>
    /// Validates the metric domains, returning an error message or <c>null</c> when valid.
    /// Failing metric values (weak Sharpe, deep drawdown, heavy degradation) are recordable —
    /// the promotion policy judges those — but values outside their mathematical domain
    /// (non-finite numbers, negative drawdown magnitudes) would bypass the policy's
    /// threshold comparisons and must never be persisted as evidence.
    /// </summary>
    public string? Validate()
    {
        if (WindowCount <= 0)
            return "Walk-forward evidence requires at least one evaluated window.";
        if (!double.IsFinite(OutOfSampleSharpeRatio))
            return "Out-of-sample Sharpe ratio must be a finite number.";
        if (!double.IsFinite(DegradationRatio))
            return "Walk-forward degradation ratio must be a finite number.";
        if (OutOfSampleMaxDrawdownPercent < 0m)
            return "Out-of-sample max drawdown must be a non-negative magnitude.";
        return null;
    }
}

/// <summary>
/// An immutable record of a single strategy run (backtest, paper, or live).
/// Stored by <see cref="Storage.StrategyRunStore"/> and used by the promotion workflow.
/// </summary>
public sealed partial record StrategyRunEntry(
    string RunId,
    string StrategyId,
    string StrategyName,
    RunType RunType,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    BacktestResult? Metrics,
    string? DatasetReference = null,
    string? FeedReference = null,
    string? PortfolioId = null,
    string? LedgerReference = null,
    string? AuditReference = null,
    string? Engine = null,
    IReadOnlyDictionary<string, string>? ParameterSet = null,
    StrategyRunStatus? TerminalStatus = null,
    string? ParentRunId = null,
    string? FundProfileId = null,
    string? FundDisplayName = null,
    string? SweepId = null,
    string? SweepDefinitionHash = null,
    string? SweepObjective = null,
    IReadOnlyList<string>? OperatorAcceptanceCriteria = null,
    IReadOnlyList<string>? RetainedEvidenceReferences = null,
    IReadOnlyList<string>? AccountingRecordReferences = null,
    IReadOnlyList<string>? ApprovalReferences = null,
    IReadOnlyList<string>? PaperValidationReferences = null,
    IReadOnlyList<string>? GovernedReportReferences = null,
    StrategyRunLifecycleEventType LastLifecycleEvent = StrategyRunLifecycleEventType.Started,
    DateTimeOffset? LifecycleEventAtUtc = null,
    string? ActorId = null,
    string? CorrelationId = null,
    string? Reason = null,
    string? InputHashSha256 = null,
    string? AttemptId = null,
    int AttemptNumber = 1,
    string? RecoveryParentRunId = null,
    string? ExceptionType = null,
    string? ExceptionMessage = null,
    string? ExceptionStackTrace = null,
    IReadOnlyList<string>? ArtifactReferences = null,
    IReadOnlyList<OperationArtifactReference>? RetainedArtifacts = null,
    StrategyRunWalkForwardEvidence? WalkForwardEvidence = null,
    string? DataProvenanceToken = null,
    ExecutionRealismDescriptor? ExecutionRealism = null,
    Guid? FundAccountId = null)
{
    public string? StrategyArtifactId { get; init; }

    /// <summary>The share of its account this run may use; null when it was approved without one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Execution.Sdk.StrategyRunBudget? Budget { get; init; }

    public StrategyRunEntry WithStrategyArtifact(string artifactId)
    {
        var bound = this with { StrategyArtifactId = artifactId };
        return bound with { InputHashSha256 = ComputeBoundInputHash(bound) };
    }

    public IReadOnlyList<string> OperatorAcceptanceCriteria { get; init; } =
        OperatorAcceptanceCriteria ?? [];

    public IReadOnlyList<string> RetainedEvidenceReferences { get; init; } =
        RetainedEvidenceReferences ?? [];

    public IReadOnlyList<string> AccountingRecordReferences { get; init; } =
        AccountingRecordReferences ?? [];

    public IReadOnlyList<string> ApprovalReferences { get; init; } =
        ApprovalReferences ?? [];

    public IReadOnlyList<string> PaperValidationReferences { get; init; } =
        PaperValidationReferences ?? [];

    public IReadOnlyList<string> GovernedReportReferences { get; init; } =
        GovernedReportReferences ?? [];

    public IReadOnlyList<string> ArtifactReferences { get; init; } =
        ArtifactReferences ?? [];

    public IReadOnlyList<OperationArtifactReference> RetainedArtifacts { get; init; } =
        RetainedArtifacts ?? [];

    /// <summary>Receipt retained when the result engine did not supply its own provider evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderProvenanceReceipt? RetainedProviderProvenance { get; init; }

    [JsonIgnore]
    public ProviderProvenanceReceipt? ProviderProvenance => RetainedProviderProvenance ?? Metrics?.ProviderProvenance;

    /// <summary>
    /// Terminal output payloads and summaries produced by the run. Unlike <see cref="ParameterSet"/>,
    /// this dictionary is not part of the immutable input hash and may first be populated only when
    /// the run reaches <see cref="StrategyRunLifecycleEventType.Completed"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> OutputMetadata { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private IReadOnlyList<string> _lifecycleFacts = [];

    /// <summary>
    /// Ordered F# lifecycle facts established by this retained event. Empty for legacy records
    /// and events without a policy transition. Replay projects evidence without invoking hooks.
    /// </summary>
    public IReadOnlyList<string> LifecycleFacts
    {
        get => _lifecycleFacts;
        init => _lifecycleFacts = value ?? [];
    }

    /// <summary><see cref="OutputMetadata"/> key holding the fill count of a size-bounded run.</summary>
    public const string RetainedFillCountMetadataKey = "fillCount";

    /// <summary><see cref="OutputMetadata"/> key holding the journal-entry count of a size-bounded run.</summary>
    public const string RetainedJournalEntryCountMetadataKey = "journalEntryCount";

    /// <summary>
    /// The number of fills the run actually produced. A research run is size-bounded before
    /// retention — its <see cref="Metrics"/> carries empty detail collections with the true counts
    /// recorded in <see cref="OutputMetadata"/> — so reading <c>Metrics.Fills.Count</c> directly
    /// reports zero for exactly the runs that filled the most. Every consumer that surfaces a fill
    /// count must read this instead.
    /// </summary>
    [JsonIgnore]
    public int RetainedFillCount =>
        Math.Max(Metrics?.Fills?.Count ?? 0, GetRetainedCount(RetainedFillCountMetadataKey) ?? 0);

    /// <summary>Known fill population, including measured zero, or null without fill evidence.</summary>
    [JsonIgnore]
    public int? ObservedFillCount
    {
        get
        {
            // A run copied from Strategy Builder evidence keeps the recorded count without its fills.
            if (HasSummaryOnlyResult && !IsStrategyBuilderEvidence)
                return null;

            var rows = Metrics?.Fills?.Count;
            var count = GetRetainedCount(RetainedFillCountMetadataKey);
            if (OutputMetadata.TryGetValue("retainedDetail", out var detail) && detail == "summary")
                return rows > count ? null : count;
            if (!OutputMetadata.ContainsKey(RetainedFillCountMetadataKey))
                return rows;

            return rows.HasValue && rows != count ? null : count;
        }
    }

    [JsonIgnore]
    public bool HasSummaryOnlyResult =>
        string.Equals(Metrics?.EngineMetadata?.ResultKind, BacktestResultKinds.SummaryOnly, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The number of journal entries the run's ledger actually posted, surviving the same retention
    /// bounding as <see cref="RetainedFillCount"/>.
    /// </summary>
    [JsonIgnore]
    public int RetainedJournalEntryCount =>
        Math.Max(Metrics?.Ledger?.JournalEntryCount ?? 0, GetRetainedCount(RetainedJournalEntryCountMetadataKey) ?? 0);

    private int? GetRetainedCount(string key) =>
        OutputMetadata.TryGetValue(key, out var text) &&
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : null;

    /// <summary>Creates a new run entry with a generated run ID and current timestamp.</summary>
    public static StrategyRunEntry Start(string strategyId, string strategyName, RunType runType)
    {
        var runId = Guid.NewGuid().ToString("N");
        var engine = runType switch
        {
            RunType.Backtest => "MeridianNative",
            RunType.Paper => "BrokerPaper",
            RunType.Live => "BrokerLive",
            _ => "Unknown"
        };
        return Start(strategyId, strategyName, runType, runId, engine: engine);
    }

    /// <summary>Creates a new run entry with an explicit run ID and optional metadata fields.</summary>
    public static StrategyRunEntry Start(
        string strategyId,
        string strategyName,
        RunType runType,
        string runId,
        string? datasetReference = null,
        string? feedReference = null,
        string? engine = null,
        IReadOnlyDictionary<string, string>? parameterSet = null)
        => StartWithEvidence(
            strategyId,
            strategyName,
            runType,
            runId,
            datasetReference,
            feedReference,
            engine,
            parameterSet);

    /// <summary>
    /// Creates a new evidence-bound run entry without changing the established <c>Start</c>
    /// CLR overloads.
    /// </summary>
    public static StrategyRunEntry StartWithEvidence(
        string strategyId,
        string strategyName,
        RunType runType,
        string runId,
        string? datasetReference = null,
        string? feedReference = null,
        string? engine = null,
        IReadOnlyDictionary<string, string>? parameterSet = null,
        IReadOnlyList<string>? operatorAcceptanceCriteria = null,
        IReadOnlyList<string>? retainedEvidenceReferences = null,
        IReadOnlyList<string>? accountingRecordReferences = null,
        IReadOnlyList<string>? approvalReferences = null,
        IReadOnlyList<string>? paperValidationReferences = null,
        IReadOnlyList<string>? governedReportReferences = null)
    {
        var now = DateTimeOffset.UtcNow;
        var portfolioId = $"{strategyId}-{runType.ToString().ToLowerInvariant()}-portfolio";
        var ledgerReference = $"{strategyId}-{runType.ToString().ToLowerInvariant()}-ledger";
        var inputHashSha256 = HasNonBlankEvidenceDeclarations(
            operatorAcceptanceCriteria,
            retainedEvidenceReferences,
            accountingRecordReferences,
            approvalReferences,
            paperValidationReferences,
            governedReportReferences)
            ? ComputeEvidenceBoundInputHash(
                strategyId,
                strategyName,
                runType,
                datasetReference,
                feedReference,
                engine,
                parameterSet,
                portfolioId: portfolioId,
                ledgerReference: ledgerReference,
                operatorAcceptanceCriteria: operatorAcceptanceCriteria,
                retainedEvidenceReferences: retainedEvidenceReferences,
                accountingRecordReferences: accountingRecordReferences,
                approvalReferences: approvalReferences,
                paperValidationReferences: paperValidationReferences,
                governedReportReferences: governedReportReferences)
            : ComputeInputHash(
                strategyId,
                strategyName,
                runType,
                datasetReference,
                feedReference,
                engine,
                parameterSet,
                portfolioId: portfolioId,
                ledgerReference: ledgerReference);
        return new(
            RunId: runId,
            StrategyId: strategyId,
            StrategyName: strategyName,
            RunType: runType,
            StartedAt: now,
            EndedAt: null,
            Metrics: null,
            DatasetReference: datasetReference,
            FeedReference: feedReference,
            PortfolioId: portfolioId,
            LedgerReference: ledgerReference,
            Engine: engine,
            ParameterSet: parameterSet,
            OperatorAcceptanceCriteria: operatorAcceptanceCriteria,
            RetainedEvidenceReferences: retainedEvidenceReferences,
            AccountingRecordReferences: accountingRecordReferences,
            ApprovalReferences: approvalReferences,
            PaperValidationReferences: paperValidationReferences,
            GovernedReportReferences: governedReportReferences,
            LastLifecycleEvent: StrategyRunLifecycleEventType.Started,
            LifecycleEventAtUtc: now,
            ActorId: "system",
            CorrelationId: runId,
            Reason: "Strategy run started.",
            InputHashSha256: inputHashSha256,
            AttemptId: runId,
            AttemptNumber: 1);
    }

    /// <summary>
    /// Creates an account-scoped run with its authorized execution account bound into the v5
    /// input hash. The established unscoped factories retain their existing CLR signatures.
    /// </summary>
    public static StrategyRunEntry StartForFundAccount(
        string strategyId,
        string strategyName,
        RunType runType,
        Guid fundAccountId,
        string? runId = null,
        string? datasetReference = null,
        string? feedReference = null,
        string? engine = null,
        IReadOnlyDictionary<string, string>? parameterSet = null,
        IReadOnlyList<string>? operatorAcceptanceCriteria = null,
        IReadOnlyList<string>? retainedEvidenceReferences = null,
        IReadOnlyList<string>? accountingRecordReferences = null,
        IReadOnlyList<string>? approvalReferences = null,
        IReadOnlyList<string>? paperValidationReferences = null,
        IReadOnlyList<string>? governedReportReferences = null,
        ExecutionRealismDescriptor? executionRealism = null)
    {
        if (fundAccountId == Guid.Empty)
        {
            throw new ArgumentException("An authorized fund account must not be empty.", nameof(fundAccountId));
        }

        var entry = StartWithEvidence(
            strategyId,
            strategyName,
            runType,
            runId ?? Guid.NewGuid().ToString("N"),
            datasetReference,
            feedReference,
            engine ?? (runType switch
            {
                RunType.Backtest => "MeridianNative",
                RunType.Paper => "BrokerPaper",
                RunType.Live => "BrokerLive",
                _ => "Unknown"
            }),
            parameterSet,
            operatorAcceptanceCriteria,
            retainedEvidenceReferences,
            accountingRecordReferences,
            approvalReferences,
            paperValidationReferences,
            governedReportReferences) with
        {
            FundAccountId = fundAccountId,
            ExecutionRealism = executionRealism
        };
        return entry with { InputHashSha256 = ComputeAccountBoundInputHash(entry) };
    }

    /// <summary>Returns a copy of this entry marked as ended with the provided metrics.</summary>
    public StrategyRunEntry Complete(BacktestResult? metrics)
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            EndedAt = now,
            Metrics = metrics,
            RetainedProviderProvenance = RunType == RunType.Backtest && metrics is { ProviderProvenance: null }
                ? ResearchProviderProvenance.Create(metrics.Request,
                    ResearchProviderProvenance.StartFromElapsed(now, metrics.ElapsedTime), now,
                    datasetIdentity: metrics.ResearchWorkingSet?.DatasetIdentity)
                : null,
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            Reason = "Strategy run completed.",
            ExceptionType = null,
            ExceptionMessage = null,
            ExceptionStackTrace = null
        };
    }

    /// <summary>Returns a copy of this entry marked as failed at the current time.</summary>
    public StrategyRunEntry Fail(Exception? exception = null, string? reason = null)
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            EndedAt = now,
            TerminalStatus = StrategyRunStatus.Failed,
            LastLifecycleEvent = StrategyRunLifecycleEventType.Failed,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            Reason = reason ?? "Strategy run failed.",
            ExceptionType = exception?.GetType().FullName,
            ExceptionMessage = exception?.Message,
            ExceptionStackTrace = exception?.StackTrace
        };
    }

    /// <summary>Returns a copy of this entry marked as cancelled at the current time.</summary>
    public StrategyRunEntry Cancel(Exception? exception = null, string? reason = null)
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            EndedAt = now,
            TerminalStatus = StrategyRunStatus.Cancelled,
            LastLifecycleEvent = StrategyRunLifecycleEventType.Cancelled,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            Reason = reason ?? "Strategy run was cancelled.",
            ExceptionType = exception?.GetType().FullName,
            ExceptionMessage = exception?.Message,
            ExceptionStackTrace = exception?.StackTrace
        };
    }

    public StrategyRunEntry StartFailed(Exception exception) =>
        Fail(exception, "Strategy start failed.") with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.StartFailed
        };

    public StrategyRunEntry RequestStart(string actorId = "system", string? reason = null)
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.StartRequested,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = reason ?? "Strategy start requested.",
            ExceptionType = null,
            ExceptionMessage = null,
            ExceptionStackTrace = null
        };
    }

    public StrategyRunEntry Started(string actorId = "system", string? reason = null)
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Started,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = reason ?? "Strategy started externally.",
            ExceptionType = null,
            ExceptionMessage = null,
            ExceptionStackTrace = null
        };
    }

    /// <summary>Marks the first execution session of a retained promoted run.</summary>
    public StrategyRunEntry Activated(string actorId = "system", string? reason = null) =>
        Started(actorId, reason ?? "Promoted run activated.") with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Activated,
            TerminalStatus = null
        };

    /// <summary>Marks execution recovered after interruption without replacing the run inputs.</summary>
    public StrategyRunEntry Recovered(string actorId = "system", string? reason = null) =>
        Activated(actorId, reason ?? "Strategy execution recovered.") with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Recovered
        };

    /// <summary>Clears paused control state after an explicit operator resume.</summary>
    public StrategyRunEntry Resumed(string actorId = "system", string? reason = null) =>
        Activated(actorId, reason ?? "Paused strategy resumed.") with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Resumed
        };

    /// <summary>Retains an unfinished run across orderly engine shutdown.</summary>
    public StrategyRunEntry Suspended(string actorId = "system", string? reason = null) =>
        this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Suspended,
            LifecycleFacts = [],
            LifecycleEventAtUtc = DateTimeOffset.UtcNow,
            ActorId = actorId,
            Reason = reason ?? "Host stopped; execution awaits recovery."
        };

    public StrategyRunEntry PauseRequested(string actorId = "system", string? reason = null)
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.PauseRequested,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = reason ?? "Strategy pause requested.",
            ExceptionType = null,
            ExceptionMessage = null,
            ExceptionStackTrace = null
        };
    }

    public StrategyRunEntry Paused(string actorId = "system", string? reason = null)
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Paused,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = reason ?? "Strategy run paused.",
            ExceptionType = null,
            ExceptionMessage = null,
            ExceptionStackTrace = null
        };
    }

    public StrategyRunEntry PauseFailed(Exception exception, string actorId = "system")
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.PauseFailed,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = "Strategy pause failed.",
            ExceptionType = exception.GetType().FullName,
            ExceptionMessage = exception.Message,
            ExceptionStackTrace = exception.StackTrace
        };
    }

    public StrategyRunEntry RequestStop(string actorId = "system", string? reason = null)
    {
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.StopRequested,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = reason ?? "Strategy stop requested."
        };
    }

    public StrategyRunEntry StopFailed(Exception exception, string actorId = "system")
    {
        ArgumentNullException.ThrowIfNull(exception);
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.StopFailed,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = "Strategy stop failed.",
            ExceptionType = exception.GetType().FullName,
            ExceptionMessage = exception.Message,
            ExceptionStackTrace = exception.StackTrace
        };
    }

    public StrategyRunEntry RecoveryAttempted(
        string recoveryParentRunId,
        int attemptNumber,
        string actorId = "system",
        string? reason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recoveryParentRunId);
        if (attemptNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptNumber));
        }

        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.RecoveryAttempted,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = reason ?? "Strategy recovery attempted.",
            AttemptNumber = attemptNumber,
            AttemptId = Guid.NewGuid().ToString("N"),
            RecoveryParentRunId = recoveryParentRunId
        };
    }

    /// <summary>
    /// Records that a promoted run was retained but not activated by the live engine.
    /// </summary>
    /// <remarks>
    /// Deliberately not <see cref="StartFailed"/>: nothing failed and nothing is lost. The run stays
    /// intact and activates on a later attempt if the condition that blocked it changes — a live
    /// strategy source registered for it, live runs enabled on the host, brokerage routing turned on.
    /// Before this existed the deferral reached only an execution-audit row and a log line, neither
    /// of which an operator reads, so a promoted run could sit forever looking promoted and never
    /// run (#2726).
    /// </remarks>
    public StrategyRunEntry ActivationDeferred(string reason, string actorId = "system")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.ActivationDeferred,
            LifecycleFacts = [],
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = reason
        };
    }

    public StrategyRunEntry EvidencePersistenceFailed(
        Exception exception,
        string reason,
        string actorId = "system")
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.EvidencePersistenceFailed,
            LifecycleEventAtUtc = now,
            ActorId = actorId,
            Reason = reason,
            ExceptionType = exception.GetType().FullName,
            ExceptionMessage = exception.Message,
            ExceptionStackTrace = exception.StackTrace
        };
    }

    /// <summary>
    /// Computes the v3 canonical SHA-256 hash of the inputs and evidence declarations that define
    /// a strategy run.
    /// </summary>
    public static string ComputeEvidenceBoundInputHash(
        string strategyId,
        string strategyName,
        RunType runType,
        string? datasetReference,
        string? feedReference,
        string? engine,
        IReadOnlyDictionary<string, string>? parameterSet,
        string? parentRunId = null,
        string? portfolioId = null,
        string? ledgerReference = null,
        string? auditReference = null,
        string? fundProfileId = null,
        IReadOnlyList<string>? operatorAcceptanceCriteria = null,
        IReadOnlyList<string>? retainedEvidenceReferences = null,
        IReadOnlyList<string>? accountingRecordReferences = null,
        IReadOnlyList<string>? approvalReferences = null,
        IReadOnlyList<string>? paperValidationReferences = null,
        IReadOnlyList<string>? governedReportReferences = null)
    {
        var builder = new StringBuilder();
        AppendCanonical(builder, "meridian.strategy-run-input.v3");
        AppendCanonical(builder, strategyId);
        AppendCanonical(builder, strategyName);
        AppendCanonical(builder, runType.ToString());
        AppendCanonical(builder, datasetReference);
        AppendCanonical(builder, feedReference);
        AppendCanonical(builder, engine);
        AppendCanonical(builder, parentRunId);
        AppendCanonical(builder, portfolioId);
        AppendCanonical(builder, ledgerReference);
        AppendCanonical(builder, auditReference);
        AppendCanonical(builder, fundProfileId);

        foreach (var parameter in parameterSet?.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                     ?? Enumerable.Empty<KeyValuePair<string, string>>())
        {
            AppendCanonical(builder, parameter.Key);
            AppendCanonical(builder, parameter.Value);
        }

        AppendCanonicalCollection(builder, nameof(OperatorAcceptanceCriteria), operatorAcceptanceCriteria);
        AppendCanonicalCollection(builder, nameof(RetainedEvidenceReferences), retainedEvidenceReferences);
        AppendCanonicalCollection(builder, nameof(AccountingRecordReferences), accountingRecordReferences);
        AppendCanonicalCollection(builder, nameof(ApprovalReferences), approvalReferences);
        AppendCanonicalCollection(builder, nameof(PaperValidationReferences), paperValidationReferences);
        AppendCanonicalCollection(builder, nameof(GovernedReportReferences), governedReportReferences);

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    /// <summary>
    /// Computes the v4 canonical SHA-256 hash: everything
    /// <see cref="ComputeEvidenceBoundInputHash"/> covers, plus the execution-realism settings that
    /// determine what numbers the run produces.
    /// </summary>
    /// <remarks>
    /// <para>
    /// v2 and v3 hash strategy inputs and evidence but no execution-realism setting, so two runs
    /// differing only in fill timing, fill conservatism, or cost model hash identically while
    /// producing materially different P&amp;L. Callers that know their realism configuration should
    /// use this overload; the earlier versions remain for entries written before realism was
    /// captured.
    /// </para>
    /// <para>
    /// The version prefix keeps the schemes disjoint: a v4 digest can never collide with a v2 or v3
    /// digest for the same inputs, so a hash produced under one scheme is never mistaken for
    /// agreement with another. Comparers must treat differing schemes as "not comparable" rather
    /// than as "unchanged".
    /// </para>
    /// </remarks>
    /// <summary>
    /// Computes the v4 realism-bound hash from a fully-constructed entry. Prefer this over the
    /// argument-list overload: it guarantees the digest is reproducible from the entry that gets
    /// persisted. Passing a parallel argument list risks drift — notably <see langword="null"/>
    /// collection arguments hash differently from the empty collections an entry initializes,
    /// which yields a hash the durable store can never recompute.
    /// </summary>
    public static string ComputeRealismBoundInputHash(StrategyRunEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return ComputeRealismBoundInputHash(
            entry.StrategyId,
            entry.StrategyName,
            entry.RunType,
            entry.DatasetReference,
            entry.FeedReference,
            entry.Engine,
            entry.ParameterSet,
            entry.ExecutionRealism,
            entry.ParentRunId,
            entry.PortfolioId,
            entry.LedgerReference,
            entry.AuditReference,
            entry.FundProfileId,
            entry.OperatorAcceptanceCriteria,
            entry.RetainedEvidenceReferences,
            entry.AccountingRecordReferences,
            entry.ApprovalReferences,
            entry.PaperValidationReferences,
            entry.GovernedReportReferences);
    }

    /// <summary>
    /// Computes the v5 input hash binding the authorized fund account together with every v4
    /// strategy, scope, evidence, and execution-realism input. Legacy unscoped hashes stay valid
    /// only for unscoped runs; they cannot authorize an account added later.
    /// </summary>
    public static string ComputeAccountBoundInputHash(StrategyRunEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var builder = new StringBuilder();
        AppendCanonical(builder, "meridian.strategy-run-input.v5");
        AppendCanonical(builder, ComputeRealismBoundInputHash(entry));
        AppendCanonical(builder, entry.FundAccountId?.ToString("D"));
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    public static string ComputeArtifactBoundInputHash(StrategyRunEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!StrategyArtifact.IsValidId(entry.StrategyArtifactId))
            throw new ArgumentException("The run references an invalid strategy artifact ID.", nameof(entry));

        var builder = new StringBuilder();
        AppendCanonical(builder, "meridian.strategy-run-input.v6");
        AppendCanonical(builder, ComputeAccountBoundInputHash(entry));
        AppendCanonical(builder, entry.StrategyArtifactId);
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    public static string ComputeRealismBoundInputHash(
        string strategyId,
        string strategyName,
        RunType runType,
        string? datasetReference,
        string? feedReference,
        string? engine,
        IReadOnlyDictionary<string, string>? parameterSet,
        ExecutionRealismDescriptor? executionRealism,
        string? parentRunId = null,
        string? portfolioId = null,
        string? ledgerReference = null,
        string? auditReference = null,
        string? fundProfileId = null,
        IReadOnlyList<string>? operatorAcceptanceCriteria = null,
        IReadOnlyList<string>? retainedEvidenceReferences = null,
        IReadOnlyList<string>? accountingRecordReferences = null,
        IReadOnlyList<string>? approvalReferences = null,
        IReadOnlyList<string>? paperValidationReferences = null,
        IReadOnlyList<string>? governedReportReferences = null)
    {
        var builder = new StringBuilder();
        AppendCanonical(builder, "meridian.strategy-run-input.v4");
        AppendCanonical(builder, strategyId);
        AppendCanonical(builder, strategyName);
        AppendCanonical(builder, runType.ToString());
        AppendCanonical(builder, datasetReference);
        AppendCanonical(builder, feedReference);
        AppendCanonical(builder, engine);
        AppendCanonical(builder, parentRunId);
        AppendCanonical(builder, portfolioId);
        AppendCanonical(builder, ledgerReference);
        AppendCanonical(builder, auditReference);
        AppendCanonical(builder, fundProfileId);

        foreach (var parameter in parameterSet?.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                     ?? Enumerable.Empty<KeyValuePair<string, string>>())
        {
            AppendCanonical(builder, parameter.Key);
            AppendCanonical(builder, parameter.Value);
        }

        AppendCanonicalCollection(builder, nameof(OperatorAcceptanceCriteria), operatorAcceptanceCriteria);
        AppendCanonicalCollection(builder, nameof(RetainedEvidenceReferences), retainedEvidenceReferences);
        AppendCanonicalCollection(builder, nameof(AccountingRecordReferences), accountingRecordReferences);
        AppendCanonicalCollection(builder, nameof(ApprovalReferences), approvalReferences);
        AppendCanonicalCollection(builder, nameof(PaperValidationReferences), paperValidationReferences);
        AppendCanonicalCollection(builder, nameof(GovernedReportReferences), governedReportReferences);

        // A run whose realism is unknown and a run explicitly configured with defaults are not the
        // same claim, so the absent case gets its own marker rather than the default descriptor's
        // canonical form.
        AppendCanonical(builder, "ExecutionRealism");
        AppendCanonical(builder, executionRealism?.ToCanonicalString() ?? "unspecified");

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    /// <summary>
    /// Computes the v2 canonical input hash. This exact public signature is retained for binary
    /// compatibility; new evidence-bound runs use <see cref="ComputeEvidenceBoundInputHash"/>.
    /// </summary>
    public static string ComputeInputHash(
        string strategyId,
        string strategyName,
        RunType runType,
        string? datasetReference,
        string? feedReference,
        string? engine,
        IReadOnlyDictionary<string, string>? parameterSet,
        string? parentRunId = null,
        string? portfolioId = null,
        string? ledgerReference = null,
        string? auditReference = null,
        string? fundProfileId = null)
    {
        var builder = new StringBuilder();
        AppendCanonical(builder, "meridian.strategy-run-input.v2");
        AppendCanonical(builder, strategyId);
        AppendCanonical(builder, strategyName);
        AppendCanonical(builder, runType.ToString());
        AppendCanonical(builder, datasetReference);
        AppendCanonical(builder, feedReference);
        AppendCanonical(builder, engine);
        AppendCanonical(builder, parentRunId);
        AppendCanonical(builder, portfolioId);
        AppendCanonical(builder, ledgerReference);
        AppendCanonical(builder, auditReference);
        AppendCanonical(builder, fundProfileId);

        foreach (var parameter in parameterSet?.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                     ?? Enumerable.Empty<KeyValuePair<string, string>>())
        {
            AppendCanonical(builder, parameter.Key);
            AppendCanonical(builder, parameter.Value);
        }

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    internal static string ComputeLegacyInputHash(
        string strategyId,
        string strategyName,
        RunType runType,
        string? datasetReference,
        string? feedReference,
        string? engine,
        IReadOnlyDictionary<string, string>? parameterSet)
    {
        var builder = new StringBuilder();
        AppendCanonical(builder, strategyId);
        AppendCanonical(builder, strategyName);
        AppendCanonical(builder, runType.ToString());
        AppendCanonical(builder, datasetReference);
        AppendCanonical(builder, feedReference);
        AppendCanonical(builder, engine);

        foreach (var parameter in parameterSet?.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                     ?? Enumerable.Empty<KeyValuePair<string, string>>())
        {
            AppendCanonical(builder, parameter.Key);
            AppendCanonical(builder, parameter.Value);
        }

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    internal static bool HasNonBlankEvidenceDeclarations(
        IEnumerable<string>? operatorAcceptanceCriteria,
        IEnumerable<string>? retainedEvidenceReferences,
        IEnumerable<string>? accountingRecordReferences,
        IEnumerable<string>? approvalReferences,
        IEnumerable<string>? paperValidationReferences,
        IEnumerable<string>? governedReportReferences) =>
        HasNonBlankValue(operatorAcceptanceCriteria) ||
        HasNonBlankValue(retainedEvidenceReferences) ||
        HasNonBlankValue(accountingRecordReferences) ||
        HasNonBlankValue(approvalReferences) ||
        HasNonBlankValue(paperValidationReferences) ||
        HasNonBlankValue(governedReportReferences);

    private static bool HasNonBlankValue(IEnumerable<string>? values) =>
        values?.Any(static value => !string.IsNullOrWhiteSpace(value)) == true;

    private static void AppendCanonical(StringBuilder builder, string? value)
    {
        value ??= string.Empty;
        builder.Append(value.Length).Append(':').Append(value).Append('|');
    }

    private static void AppendCanonicalCollection(
        StringBuilder builder,
        string collectionName,
        IEnumerable<string>? values)
    {
        var normalized = values?
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray() ?? [];

        AppendCanonical(builder, collectionName);
        AppendCanonical(builder, normalized.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var value in normalized)
        {
            AppendCanonical(builder, value);
        }
    }
}
