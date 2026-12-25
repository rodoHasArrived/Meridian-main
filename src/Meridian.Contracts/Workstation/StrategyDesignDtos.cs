using Meridian.Contracts.Operations;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// Workstation-facing strategy design document persisted by the Strategy Builder.
/// The opaque server revision is required when updating or running a scoped draft.
/// </summary>
/// <remarks>
/// <see cref="CostAssumptions"/> and <see cref="RiskLimits"/> are optional authored inputs. Absent,
/// the design keeps its earlier behaviour exactly: backtests use the chosen (or host default) cost
/// and fill preset and no authored limit applies, and every retained identity is unchanged. Present,
/// they are part of what the design trades, so they change its revision and artifact identity.
/// </remarks>
public sealed record StrategyDesignDocument(
    string DocumentId,
    string Name,
    string Description,
    string Version,
    string DatasetReference,
    IReadOnlyList<string> Universe,
    IReadOnlyList<StrategyDesignCell> Cells,
    IReadOnlyList<StrategyDesignTransition> Transitions,
    IReadOnlyDictionary<string, string>? Metadata,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Revision = null,
    CostAndFillSettingsDto? CostAssumptions = null,
    StrategyDesignRiskLimits? RiskLimits = null);

/// <summary>
/// Risk limits a Strategy Designer document authors for its own run, in USD. A null limit does not
/// apply. Limits refuse orders that open exposure; exits are always allowed.
/// </summary>
/// <param name="MaxPositionNotional">Largest notional one entry order may open.</param>
/// <param name="MaxGrossExposure">
/// Ceiling on the run's own gross exposure: its held positions at the latest price plus working
/// entries plus the new entry.
/// </param>
/// <param name="MaxDailyLoss">
/// Largest fall in the run's equity since the previous session's last observation before new
/// entries stop for the rest of the session.
/// </param>
public sealed record StrategyDesignRiskLimits(
    decimal? MaxPositionNotional = null,
    decimal? MaxGrossExposure = null,
    decimal? MaxDailyLoss = null);

/// <summary>
/// A visual, formula, code, governance, or template cell inside a strategy design.
/// </summary>
public sealed record StrategyDesignCell(
    string CellId,
    string Label,
    string Kind,
    string Purpose,
    string Source,
    IReadOnlyList<string> FieldRefs,
    IReadOnlyDictionary<string, string>? Parameters = null,
    string? DisabledReason = null);

/// <summary>
/// Directed transition between two cells in the design canvas.
/// </summary>
public sealed record StrategyDesignTransition(
    string TransitionId,
    string FromCellId,
    string ToCellId,
    string Kind,
    string Condition,
    int? MaxIterations = null,
    string? Rationale = null);

/// <summary>
/// AMX-style field vocabulary item mapped to a Meridian canonical source.
/// </summary>
public sealed record StrategyDesignFieldCatalogItem(
    string FieldId,
    string Label,
    string Source,
    string DataSet,
    string TypeName,
    string Description,
    bool IsEnabled,
    string? DisabledReason,
    IReadOnlyList<string> Synonyms);

/// <summary>
/// Strategy Builder template imported from the prototype requirements and rebuilt in Meridian terms.
/// </summary>
public sealed record StrategyDesignTemplate(
    string TemplateId,
    string Name,
    string Description,
    string Category,
    string SourcePrototype,
    IReadOnlyList<string> Tags,
    StrategyDesignDocument Document);

/// <summary>
/// Validation message returned by design validation, preview, and run endpoints.
/// </summary>
public sealed record StrategyDesignValidationMessage(
    string Code,
    string Severity,
    string TargetId,
    string Message);

/// <summary>
/// Validation state for a design document.
/// </summary>
public sealed record StrategyDesignValidationResult(
    bool IsValid,
    string Summary,
    IReadOnlyList<StrategyDesignValidationMessage> Messages);

/// <summary>
/// Preview row explaining how a cell will be compiled.
/// </summary>
public sealed record StrategyDesignPreviewRow(
    string RowId,
    string CellId,
    string Label,
    string Purpose,
    string Status,
    IReadOnlyList<string> FieldRefs,
    string Detail);

/// <summary>
/// Generated QuantScript source and metadata.
/// </summary>
public sealed record StrategyDesignCompiledScript(
    string Source,
    string DatasetFingerprint,
    IReadOnlyList<string> FieldRefs,
    IReadOnlyList<string> DisabledFieldRefs);

/// <summary>
/// Preview result returned before execution.
/// </summary>
public sealed record StrategyDesignPreviewResult(
    StrategyDesignValidationResult Validation,
    StrategyDesignCompiledScript Compiled,
    IReadOnlyList<StrategyDesignPreviewRow> Rows,
    IReadOnlyList<StrategyDesignRunTraceEntry> Trace);

/// <summary>
/// Step-level trace entry for preview and run proof.
/// </summary>
public sealed record StrategyDesignRunTraceEntry(
    string StepId,
    string Label,
    string Status,
    string Detail,
    string? CellId = null,
    DateTimeOffset? OccurredAt = null);

/// <summary>
/// Summary row for a durable design draft.
/// </summary>
public sealed record StrategyDesignDraftSummary(
    string DocumentId,
    string Name,
    string Version,
    string DatasetReference,
    int CellCount,
    int TransitionCount,
    DateTimeOffset UpdatedAt,
    string ValidationSummary,
    string? Revision = null,
    // Server-derived strategy identifier for retained runs in the authenticated company. Positional so
    // the C#/TypeScript contract-parity check sees it (it reads positional record members only).
    string? RetainedStrategyId = null);

/// <summary>
/// Request body for saving a strategy design draft.
/// </summary>
public sealed record StrategyDesignDraftSaveRequest(StrategyDesignDocument Document, string? ExpectedRevision = null);

/// <summary>
/// Response returned after saving a strategy design draft.
/// </summary>
public sealed record StrategyDesignDraftSaveResponse(
    StrategyDesignDocument Document,
    StrategyDesignDraftSummary Summary,
    StrategyDesignValidationResult Validation,
    IReadOnlyList<StrategyDesignRunTraceEntry> Trace);

/// <summary>
/// Request body for a Strategy Builder backtest run.
/// </summary>
public sealed record StrategyDesignRunBacktestRequest(
    StrategyDesignDocument Document,
    IReadOnlyDictionary<string, string>? Parameters = null)
{
    public Guid? FundAccountId { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }

    /// <summary>The cost and fill preset to run with; null uses the host default preset.</summary>
    public string? CostPresetId { get; init; }

    private IReadOnlyList<string> _operatorAcceptanceCriteria = [];
    private IReadOnlyList<string> _retainedEvidenceReferences = [];
    private IReadOnlyList<string> _accountingRecordReferences = [];
    private IReadOnlyList<string> _approvalReferences = [];
    private IReadOnlyList<string> _paperValidationReferences = [];
    private IReadOnlyList<string> _governedReportReferences = [];

    public IReadOnlyList<string> OperatorAcceptanceCriteria
    {
        get => _operatorAcceptanceCriteria;
        init => _operatorAcceptanceCriteria = value ?? [];
    }

    public IReadOnlyList<string> RetainedEvidenceReferences
    {
        get => _retainedEvidenceReferences;
        init => _retainedEvidenceReferences = value ?? [];
    }

    public IReadOnlyList<string> AccountingRecordReferences
    {
        get => _accountingRecordReferences;
        init => _accountingRecordReferences = value ?? [];
    }

    public IReadOnlyList<string> ApprovalReferences
    {
        get => _approvalReferences;
        init => _approvalReferences = value ?? [];
    }

    public IReadOnlyList<string> PaperValidationReferences
    {
        get => _paperValidationReferences;
        init => _paperValidationReferences = value ?? [];
    }

    public IReadOnlyList<string> GovernedReportReferences
    {
        get => _governedReportReferences;
        init => _governedReportReferences = value ?? [];
    }
}

/// <summary>
/// Backtest execution response returned by the Strategy Builder route.
/// <see cref="BiasDisclosure"/> carries the engine's honest-assumptions report for the captured
/// run (null when the runner did not capture an engine-level result).
/// </summary>
public sealed record StrategyDesignRunBacktestResponse(
    bool Success,
    string? RunId,
    string StrategyId,
    string StrategyName,
    StrategyDesignValidationResult Validation,
    StrategyDesignCompiledScript Compiled,
    IReadOnlyList<StrategyDesignRunTraceEntry> Trace,
    IReadOnlyList<StrategyDesignPreviewRow> PreviewRows,
    IReadOnlyDictionary<string, string> Metrics,
    string? RuntimeError,
    string? PromotionCandidatePath,
    string? ReviewPacketPath,
    BiasDisclosureDto? BiasDisclosure = null,
    ProviderProvenanceReceipt? ProviderProvenance = null,
    string? StrategyVersionSha256 = null,
    string? DataSnapshotSha256 = null,
    string? DataProvenanceToken = null);
