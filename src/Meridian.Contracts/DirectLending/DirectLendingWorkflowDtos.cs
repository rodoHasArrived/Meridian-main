namespace Meridian.Contracts.DirectLending;

public sealed record PaymentBreakdownDto(
    decimal ToInterest,
    decimal ToCommitmentFee,
    decimal ToFees,
    decimal ToPenalty,
    decimal ToPrincipal)
{
    public decimal TotalAllocated => ToInterest + ToCommitmentFee + ToFees + ToPenalty + ToPrincipal;
}

/// <summary>
/// How a mixed payment was applied. <see cref="Breakdown"/> is the allocation to amounts owed (the
/// automatic waterfall, or a manual breakdown capped at the amount owed). Any cash left over is
/// routed by the loan's <see cref="ExcessPaymentApplication"/> rule (PRD-115).
/// <see cref="UnappliedAmount"/> is the amount held as unapplied cash after that routing. The
/// excess before routing is <c>ExcessToPrincipal + ExcessToPrepaidInterest + UnappliedAmount</c>.
/// Events recorded before PRD-115 carry none of the excess members, which read as 0 or null.
/// </summary>
public sealed record MixedPaymentResolutionDto(
    PaymentBreakdownDto Breakdown,
    string ResolutionBasis,
    string? RuleVersion,
    decimal UnappliedAmount)
{
    /// <summary>Excess applied to principal as a prepayment, in addition to <c>Breakdown.ToPrincipal</c>.</summary>
    public decimal ExcessToPrincipal { get; init; }

    /// <summary>Excess credited to the prepaid-interest balance, which later accruals consume.</summary>
    public decimal ExcessToPrepaidInterest { get; init; }

    /// <summary>The rule in force when there was excess to route; null when the payment had no excess.</summary>
    public ExcessPaymentApplication? ExcessRuleApplied { get; init; }

    /// <summary>Why some or all of the excess was held unapplied instead of following the rule; see <see cref="ExcessPaymentRuleNotes"/>.</summary>
    public string? ExcessRuleNote { get; init; }

    /// <summary>Prepayment penalty charged on <see cref="ExcessToPrincipal"/> (rounded half away from zero to 2 dp).</summary>
    public decimal PrepaymentPenaltyCharged { get; init; }
}

/// <summary>Notes recorded on <see cref="MixedPaymentResolutionDto.ExcessRuleNote"/>; shared so the C# and F# resolvers agree exactly.</summary>
public static class ExcessPaymentRuleNotes
{
    public const string PrepaymentNotAllowed =
        "Prepayment is not permitted under the current loan terms; excess held as unapplied cash.";

    public const string ExceedsOutstandingPrincipal =
        "Excess above the outstanding principal held as unapplied cash.";
}

public sealed record ApplyMixedPaymentRequest(
    decimal Amount,
    DateOnly EffectiveDate,
    PaymentBreakdownDto? Breakdown,
    string? ExternalRef);

/// <summary>
/// PRD-115: applies part of the loan's unapplied cash to amounts owed, by the automatic waterfall
/// or a manual <see cref="Breakdown"/> capped at what is owed. Whatever cannot be allocated stays
/// unapplied; no new cash is received.
/// </summary>
public sealed record ApplyUnappliedCashRequest(
    decimal Amount,
    DateOnly EffectiveDate,
    PaymentBreakdownDto? Breakdown,
    string? ExternalRef);

/// <summary>PRD-115: returns unapplied cash to the borrower (Dr UnappliedCashLiability / Cr Cash).</summary>
public sealed record RefundUnappliedCashRequest(
    decimal Amount,
    DateOnly EffectiveDate,
    string ExternalRef);

public sealed record AssessFeeRequest(
    string FeeType,
    decimal Amount,
    DateOnly EffectiveDate,
    string? Note);

public sealed record ApplyWriteOffRequest(
    decimal Amount,
    DateOnly EffectiveDate,
    string Reason);

public sealed record CashTransactionDto(
    Guid CashTransactionId,
    Guid LoanId,
    string TransactionType,
    DateOnly EffectiveDate,
    DateOnly TransactionDate,
    DateOnly SettlementDate,
    decimal Amount,
    CurrencyCode Currency,
    string? ExternalRef,
    Guid SourceEventId,
    DateTimeOffset RecordedAt,
    bool IsVoided);

public sealed record PaymentAllocationDto(
    Guid AllocationId,
    Guid LoanId,
    Guid CashTransactionId,
    int AllocationSequenceNumber,
    string TargetType,
    string TargetReference,
    decimal AllocatedAmount,
    string AllocationRule,
    Guid SourceEventId,
    DateTimeOffset CreatedAt);

public sealed record FeeBalanceDto(
    Guid FeeBalanceId,
    Guid LoanId,
    string FeeType,
    DateOnly EffectiveDate,
    decimal OriginalAmount,
    decimal UnpaidAmount,
    Guid SourceEventId,
    string? Note,
    DateTimeOffset CreatedAt);

public enum ProjectionRunStatus : byte
{
    Requested = 0,
    Completed = 1,
    Failed = 2,
    Superseded = 3
}

public sealed record RequestProjectionRunRequest(
    DateOnly ProjectionAsOf,
    DateOnly? MarketDataAsOf,
    string? TriggerType,
    string? EngineVersion);

public sealed record ProjectionRunDto(
    Guid ProjectionRunId,
    Guid LoanId,
    int LoanTermsVersion,
    long ServicingRevision,
    DateOnly ProjectionAsOf,
    DateOnly? MarketDataAsOf,
    Guid? TriggerEventId,
    string TriggerType,
    string TermsHash,
    string EngineVersion,
    ProjectionRunStatus Status,
    Guid? SupersedesProjectionRunId,
    DateTimeOffset GeneratedAt);

public sealed record ProjectedCashFlowDto(
    Guid ProjectedCashFlowId,
    Guid ProjectionRunId,
    Guid LoanId,
    int FlowSequenceNumber,
    string FlowType,
    DateOnly DueDate,
    DateOnly? AccrualStartDate,
    DateOnly? AccrualEndDate,
    decimal Amount,
    CurrencyCode Currency,
    decimal? PrincipalBasis,
    decimal? AnnualRate,
    string? FormulaTraceJson,
    DateTimeOffset CreatedAt);

public enum JournalEntryStatus : byte
{
    Draft = 0,
    Posted = 1,
    Failed = 2
}

public sealed record JournalLineDto(
    Guid JournalLineId,
    int LineNumber,
    string AccountCode,
    decimal DebitAmount,
    decimal CreditAmount,
    CurrencyCode Currency,
    string? DimensionsJson);

public sealed record JournalEntryDto(
    Guid JournalEntryId,
    Guid? LoanId,
    DateOnly AccountingDate,
    DateOnly EffectiveDate,
    Guid SourceEventId,
    string EntryType,
    string LedgerBasis,
    string Description,
    DateTimeOffset RecordedAt,
    DateTimeOffset? PostedAt,
    JournalEntryStatus Status,
    IReadOnlyList<JournalLineDto> Lines);

public sealed record AccountingPeriodLockDto(
    string LedgerBasis,
    DateOnly PeriodStartDate,
    DateOnly PeriodEndDate,
    string Status,
    string? LockedBy,
    DateTimeOffset? LockedAt,
    string? ReopenedBy,
    DateTimeOffset? ReopenedAt,
    string? Reason);

public sealed record ReconcileLoanRequest(
    decimal AmountTolerance,
    int DateToleranceDays);

public sealed record ReconciliationRunDto(
    Guid ReconciliationRunId,
    Guid LoanId,
    Guid? ProjectionRunId,
    DateTimeOffset RequestedAt,
    DateTimeOffset? CompletedAt,
    string Status)
{
    public string? RequestHash { get; init; }
    public DateOnly? AsOfDate { get; init; }
    public decimal? AmountTolerance { get; init; }
    public int? DateToleranceDays { get; init; }
}

public sealed record ReconciliationResultDto(
    Guid ReconciliationResultId,
    Guid ReconciliationRunId,
    Guid LoanId,
    Guid? ProjectedCashFlowId,
    Guid? CashTransactionId,
    string MatchStatus,
    decimal? ExpectedAmount,
    decimal? ActualAmount,
    decimal? VarianceAmount,
    DateOnly? ExpectedDate,
    DateOnly? ActualDate,
    string? MatchRule,
    string? ToleranceJson,
    IReadOnlyList<string> Notes,
    DateTimeOffset CreatedAt)
{
    public string? MeasurementKind { get; init; }
    public string? Currency { get; init; }
    public DateOnly? AsOfDate { get; init; }
    public Guid? LedgerBookId { get; init; }
    public long? ServicingRevision { get; init; }
    public Guid? PaymentAllocationId { get; init; }
    public IReadOnlyList<Guid> JournalEntryIds { get; init; } = [];
}

public sealed record ReconciliationExceptionDto(
    Guid ExceptionId,
    Guid ReconciliationResultId,
    string ExceptionType,
    string Severity,
    string Status,
    string? AssignedTo,
    string? ResolutionNote,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ResolvedAt);

public sealed record ResolveReconciliationExceptionRequest(
    string ResolutionNote,
    string AssignedTo);

public sealed record CreateServicerReportBatchRequest(
    string ServicerName,
    string ReportType,
    string SourceFormat,
    DateOnly ReportAsOfDate,
    string? FileName,
    string? FileHash,
    string? Notes,
    IReadOnlyList<ServicerPositionReportLineImportDto>? PositionLines,
    IReadOnlyList<ServicerTransactionReportLineImportDto>? TransactionLines)
{
    /// <summary>Server-side reservation only. A payload cannot choose or replace a report.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? ReservedBatchId { get; init; }
}

public sealed record ServicerReportBatchDto(
    Guid ServicerReportBatchId,
    string ServicerName,
    string ReportType,
    string SourceFormat,
    DateOnly ReportAsOfDate,
    DateTimeOffset ReceivedAt,
    string? FileName,
    string? FileHash,
    int RowCount,
    string Status,
    string? LoadedBy,
    string? Notes);

public enum ServicerStatementKind
{
    Position = 0,
    Remittance = 1,
    Mixed = 2
}

public enum ServicerStatementRowStatus
{
    Mapped = 0,
    Unmapped = 1,
    Duplicate = 2,
    Rejected = 3,
    ReadyToApply = 4,
    Applied = 5
}

public enum ServicerStatementApplyMode
{
    CreateCashOnly = 0,
    ApplyMixedPayment = 1,
    ApplyPrincipalPayment = 2,
    AssessFee = 3,
    ChargePenalty = 4
}

public sealed record ServicerStatementImportRequestDto(
    ServicerStatementKind Kind,
    string ServicerName,
    DateOnly StatementDate,
    string SourceFormat,
    string? SourceFileName,
    string? RawPayload,
    string? ImportedBy = null,
    string? FundAccountId = null,
    string? CashAccountId = null,
    string? StatementRunId = null,
    IReadOnlyList<ServicerStatementRowDto>? Rows = null,
    string? Notes = null,
    string? SourceBindingId = null,
    string? SourceAccountId = null,
    Guid? ImportOperationId = null);

public sealed record ServicerStatementPreviewDto(
    Guid? BatchId,
    ServicerStatementKind Kind,
    string ServicerName,
    DateOnly StatementDate,
    string SourceFormat,
    string? SourceFileName,
    string RawPayloadHash,
    int RowCount,
    int MappedRowCount,
    int UnmappedRowCount,
    int DuplicateRowCount,
    int ReadyToApplyRowCount,
    int AppliedRowCount,
    string Status,
    IReadOnlyList<ServicerStatementRowDto> Rows,
    IReadOnlyList<ServicerStatementValidationIssueDto> Issues,
    IReadOnlyList<string> SuggestedActions,
    string? EvidenceRoute = null,
    string? StatementRunId = null,
    string? SourceBindingId = null,
    string? SourceAccountId = null);

public sealed record ServicerStatementValidationIssueDto(
    string IssueCode,
    string Severity,
    string Message,
    string? RowId = null,
    string? Field = null,
    string? Route = null);

public sealed record ServicerStatementRowDto(
    string RowId,
    ServicerStatementKind Kind,
    int RowNumber,
    ServicerStatementRowStatus Status,
    Guid? LoanId,
    Guid? SecurityId,
    string? SecuritySymbol,
    string? ExternalLoanReference,
    string? ServicerLoanNumber,
    string? BorrowerReference,
    string? FundAccountId,
    string? CashAccountId,
    DateOnly? StatementDate,
    DateOnly? EffectiveDate,
    DateOnly? SettlementDate,
    decimal? PrincipalOutstanding,
    decimal? InterestAccruedUnpaid,
    decimal? FeesAccruedUnpaid,
    decimal? PenaltyAccruedUnpaid,
    decimal? CommitmentAvailable,
    decimal? GrossAmount,
    decimal? PrincipalAmount,
    decimal? InterestAmount,
    decimal? FeeAmount,
    decimal? PenaltyAmount,
    CurrencyCode? Currency,
    string? ExternalRef,
    string RowHash,
    string RawPayloadJson,
    ServicerStatementApplyMode? SuggestedApplyMode = null,
    IReadOnlyList<ServicerStatementValidationIssueDto>? Issues = null,
    string? EvidenceRoute = null,
    string? SourceEventId = null,
    string? SourceRevision = null,
    string? CorrectsSourceEventId = null,
    ServicerRemittanceIdentityDto? Identity = null);

public sealed record ServicerStatementImportResultDto(
    Guid BatchId,
    string Status,
    string EvidenceRoute,
    ServicerStatementPreviewDto Preview,
    Guid? ReviewId = null,
    long? ExpectedVersion = null);

public sealed record ServicerStatementApplyRequestDto(
    IReadOnlyList<string> RowIds,
    ServicerStatementApplyMode? DefaultMode = null,
    string? AppliedBy = null,
    string? Rationale = null);

/// <summary>
/// What an operator found on the loan for a row whose application has no recorded outcome.
/// </summary>
public sealed record ServicerStatementApplyOutcomeRequestDto(
    bool WasApplied,
    string Note,
    Guid? AttemptId = null,
    long? ExpectedVersion = null,
    string? Evidence = null);

public sealed record ServicerStatementApplyResultDto(
    Guid BatchId,
    int RequestedRowCount,
    int AppliedRowCount,
    int SkippedRowCount,
    IReadOnlyList<ServicerStatementRowDto> Rows,
    IReadOnlyList<ServicerStatementValidationIssueDto> Issues,
    string Status);

public sealed record ServicerPositionReportLineImportDto(
    Guid LoanId,
    decimal? PrincipalOutstanding,
    decimal? InterestAccruedUnpaid,
    decimal? FeesAccruedUnpaid,
    decimal? PenaltyAccruedUnpaid,
    decimal? CommitmentAvailable,
    DateOnly? NextDueDate,
    decimal? NextDueAmount,
    string? DelinquencyStatus,
    string RawPayloadJson);

public sealed record ServicerPositionReportLineDto(
    Guid ServicerReportLineId,
    Guid ServicerReportBatchId,
    Guid LoanId,
    DateOnly ReportAsOfDate,
    decimal? PrincipalOutstanding,
    decimal? InterestAccruedUnpaid,
    decimal? FeesAccruedUnpaid,
    decimal? PenaltyAccruedUnpaid,
    decimal? CommitmentAvailable,
    DateOnly? NextDueDate,
    decimal? NextDueAmount,
    string? DelinquencyStatus,
    string RawPayloadJson);

public sealed record ServicerTransactionReportLineImportDto(
    Guid LoanId,
    string TransactionType,
    DateOnly EffectiveDate,
    DateOnly? TransactionDate,
    DateOnly? SettlementDate,
    decimal GrossAmount,
    decimal? PrincipalAmount,
    decimal? InterestAmount,
    decimal? FeeAmount,
    decimal? PenaltyAmount,
    CurrencyCode? Currency,
    string? ExternalRef,
    string RawPayloadJson,
    string? ServicerTransactionId = null);

public sealed record ServicerTransactionReportLineDto(
    Guid ServicerTransactionLineId,
    Guid ServicerReportBatchId,
    Guid LoanId,
    string? ServicerTransactionId,
    string TransactionType,
    DateOnly EffectiveDate,
    DateOnly? TransactionDate,
    DateOnly? SettlementDate,
    decimal GrossAmount,
    decimal? PrincipalAmount,
    decimal? InterestAmount,
    decimal? FeeAmount,
    decimal? PenaltyAmount,
    CurrencyCode? Currency,
    string? ExternalRef,
    string RawPayloadJson);

public sealed record DirectLendingOutboxMessageDto(
    Guid OutboxMessageId,
    string Topic,
    string MessageKey,
    string PayloadJson,
    DateTimeOffset OccurredAt,
    DateTimeOffset VisibleAfter,
    DateTimeOffset? ProcessedAt,
    int ErrorCount,
    string? LastError);

public sealed record DirectLendingReplayCheckpointDto(
    string ProjectionName,
    long LastProcessedPosition,
    Guid? LastEventId,
    DateTimeOffset? LastRebuiltAt,
    string Status,
    string? Details);

public sealed record RebuildCheckpointDto(
    string ProjectionName,
    long LastProcessedPosition,
    Guid? LastEventId,
    DateTimeOffset? LastRebuiltAt,
    string Status,
    string? Details);

public sealed record ReplayDirectLendingRequest(
    bool RecomputeDerivedArtifacts);

public sealed record ReplayDirectLendingResultDto(
    int LoansProcessed,
    int EventsProcessed,
    DateTimeOffset CompletedAt);

