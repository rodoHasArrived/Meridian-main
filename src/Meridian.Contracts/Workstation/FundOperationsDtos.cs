using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// Tab targets within the Accounting-first fund operations workspace.
/// </summary>
public enum FundOperationsTab : byte
{
    Overview = 0,
    Accounts = 1,
    Banking = 2,
    Portfolio = 3,
    CashFinancing = 4,
    Journal = 5,
    TrialBalance = 6,
    Reconciliation = 7,
    AuditTrail = 8,
    ReportPack = 9
}

/// <summary>
/// Normalized navigation context that allows fund operations surfaces to open from a fund,
/// account, or run entry point without duplicating page implementations.
/// </summary>
public sealed record FundOperationsNavigationContext(
    FundOperationsTab Tab = FundOperationsTab.Overview,
    string? FundProfileId = null,
    Guid? AccountId = null,
    string? RunId = null,
    string? EvidenceSubject = null,
    string? EvidenceSubjectTarget = null,
    string? TenantId = null,
    string? CompanyId = null,
    Guid? LedgerBookId = null,
    string? PeriodId = null,
    string? EntityId = null,
    Guid? JournalEntryId = null);

/// <summary>
/// Summary cards shown at the top of the Accounting fund operations workspace.
/// </summary>
public sealed record FundWorkspaceSummary(
    string FundProfileId,
    string FundDisplayName,
    string BaseCurrency,
    DateTimeOffset AsOf,
    int TotalAccounts,
    int BankAccountCount,
    int BrokerageAccountCount,
    int CustodyAccountCount,
    decimal TotalCash,
    decimal GrossExposure,
    decimal NetExposure,
    decimal? TotalEquity, // Legacy field: account cash plus securities does not establish equity.
    decimal? FinancingCost, // null when any contributing run's financing is unavailable
    decimal PendingSettlement,
    int OpenReconciliationBreaks,
    int ReconciliationRuns,
    int JournalEntryCount,
    int TrialBalanceLineCount,
    int SecurityResolvedCount = 0,
    int SecurityMissingCount = 0,
    int SecurityCoverageIssues = 0,
    int UnresolvedCriticalReconciliationCases = 0,
    int BreachedReconciliationCases = 0,
    int AwaitingEvidenceReconciliationCases = 0,
    int SignedOffReconciliationCaseEvidenceCount = 0,
    string? ReportPackExceptionSummary = null,
    FundAccountHeadlineDto? AccountHeadline = null);

/// <summary>
/// Native-currency subtotal from retained financial-account balance observations under the
/// workspace fund scope. A null amount carries an explicit reason.
/// </summary>
public sealed record FundAccountHeadlineDto(
    int InterpretationVersion,
    string Source,
    string FundProfileId,
    FundLedgerScope ScopeKind,
    string? ScopeId,
    DateTimeOffset AsOf,
    string Currency,
    decimal? Amount,
    string? UnavailableReason,
    IReadOnlyList<FundAccountHeadlineObservationDto> Observations,
    /// <summary>Which accounts the amount leaves out or cannot fully classify; <see langword="null"/> when there are none.</summary>
    IReadOnlyList<string>? Notes = null);

/// <summary>Identity and economic date of a balance observation used for the subtotal.</summary>
public sealed record FundAccountHeadlineObservationDto(
    Guid AccountId,
    Guid SnapshotId,
    DateOnly AsOfDate,
    string Source);

/// <summary>
/// Account-first row used by Accounting banking and account tabs.
/// </summary>
public sealed record FundAccountSummary(
    Guid AccountId,
    AccountTypeDto AccountType,
    string AccountCode,
    string DisplayName,
    string BaseCurrency,
    string? Institution,
    bool IsActive,
    decimal CashBalance,
    decimal SecuritiesMarketValue,
    decimal NetAssetValue,
    DateOnly? LastSnapshotDate,
    int ReconciliationRuns,
    int OpenBreaks,
    string? PortfolioId,
    string? LedgerReference,
    string? BankName,
    string? AccountNumberMasked,
    Guid? EntityId = null,
    Guid? SleeveId = null,
    Guid? VehicleId = null,
    string? StrategyId = null,
    string? RunId = null,
    string StructureLabel = "Unassigned",
    string WorkflowLabel = "Manual",
    /// <summary>
    /// Pending settlement as the latest balance observation reported it, or <see langword="null"/>
    /// when there is no observation or the source did not report one. Unknown is not zero.
    /// </summary>
    decimal? ReportedPendingSettlement = null,
    /// <summary>
    /// Currency the latest balance observation was reported in, or <see langword="null"/> when the
    /// account has no observation. Cash totals group on this before the account's base currency.
    /// </summary>
    string? BalanceCurrency = null,
    /// <summary>The latest balance was read from an institution's test environment, not from a real account.</summary>
    bool IsTestBalance = false);

/// <summary>
/// Banking-focused projection for statement and balance review tabs.
/// </summary>
public sealed record BankAccountSnapshot(
    Guid AccountId,
    string DisplayName,
    string AccountCode,
    string BankName,
    string Currency,
    decimal? CurrentBalance,
    decimal PendingSettlement,
    DateOnly? LastStatementDate,
    int StatementLineCount,
    string? LatestTransactionType,
    decimal? LatestTransactionAmount);

/// <summary>
/// Fund-level position row aggregated across strategy-run portfolio summaries.
/// </summary>
public sealed record FundPortfolioPosition(
    string Symbol,
    long NetQuantity,
    decimal WeightedAverageCostBasis,
    decimal RealizedPnl,
    decimal UnrealizedPnl,
    int ContributingRuns,
    int LinkedAccounts,
    Guid? SecurityId = null,
    string? SecurityDisplayName = null,
    string? AssetClass = null,
    string? SecuritySubType = null,
    string? PrimaryIdentifier = null,
    bool HasSecurityCoverage = false,
    string CoverageLabel = "Unresolved",
    IReadOnlyList<string>? ContributingRunIds = null,
    int SecurityResolvedContributions = 0,
    int SecurityMissingContributions = 0,
    MarkFreshnessAssessmentDto? MarkFreshness = null);

/// <summary>
/// Shared cash and financing rollup for Accounting and Trading capital-control surfaces.
/// </summary>
public sealed record CashFinancingSummary(
    string Currency,
    decimal TotalCash,
    decimal PendingSettlement,
    /// <summary>
    /// Financing cost across contributing runs, or <see langword="null"/> when any run's financing
    /// coverage is unavailable: a partial sum would read as a complete total.
    /// </summary>
    decimal? FinancingCost,
    decimal MarginBalance,
    decimal RealizedPnl,
    decimal UnrealizedPnl,
    decimal LongMarketValue,
    decimal ShortMarketValue,
    decimal GrossExposure,
    decimal NetExposure,
    decimal TotalEquity,
    IReadOnlyList<string> Highlights,
    int CashFlowEntryCount = 0,
    decimal ProjectedInflows = 0m,
    decimal ProjectedOutflows = 0m,
    decimal NetProjectedCashFlow = 0m,
    int ProjectionBucketDays = 0,
    IReadOnlyList<CashLadderBucketDto>? CashFlowBuckets = null,
    IReadOnlyList<CashFlowEntryDto>? CashFlowEntries = null,
    /// <summary>
    /// Externally reported cash grouped by the currency it was reported in. <see cref="TotalCash"/>
    /// and <see cref="PendingSettlement"/> cover only the position whose currency is
    /// <see cref="Currency"/>; other currencies are listed here and are never converted or added in.
    /// </summary>
    IReadOnlyList<TreasuryCashPositionDto>? CashPositions = null,
    /// <summary>
    /// Broker-reported margin debit grouped by currency. <see cref="MarginBalance"/> is the debit in
    /// <see cref="Currency"/> alone, and is zero both when brokers reported no debit and when no
    /// broker reported at all; this list tells the two apart. Null when broker sync is not available.
    /// </summary>
    IReadOnlyList<TreasuryMarginPositionDto>? MarginPositions = null);

/// <summary>
/// Margin debit reported by the brokers of one scope's brokerage accounts in one currency.
/// </summary>
/// <remarks>
/// A broker observation at its own time. It is not a ledger liability and is never converted.
/// Buying power and borrowing capacity are not part of it: this is what has been borrowed.
/// </remarks>
/// <param name="ReportedMarginDebit">
/// Sum over accounts whose broker's figures show a debit or show there is none, or
/// <see langword="null"/> when no account's do. Zero means those brokers show no debit.
/// </param>
/// <param name="AccountsWithoutObservation">
/// Brokerage accounts whose debit is unknown: not linked, never synced, or the broker's figures
/// cannot show whether there is a loan. They contribute to nothing else.
/// </param>
public sealed record TreasuryMarginPositionDto(
    string Currency,
    bool IsReportingCurrency,
    decimal? ReportedMarginDebit,
    int AccountCount,
    int AccountsWithoutObservation,
    DateTimeOffset? OldestObservationAt,
    DateTimeOffset? LatestObservationAt);

/// <summary>
/// Externally reported cash for the accounts of one scope that report in one currency.
/// </summary>
/// <remarks>
/// These are observations from banks, brokers and custodians at their own dates, not ledger cash.
/// An account with no balance observation contributes to <see cref="AccountsWithoutObservation"/>
/// and to nothing else: its cash is unknown, which is different from a reported zero.
/// </remarks>
/// <param name="Currency">ISO currency the amounts are reported in.</param>
/// <param name="IsReportingCurrency">Whether this is the currency the enclosing summary totals in.</param>
/// <param name="ReportedCash">
/// Sum of the latest reported cash balance of each observed account, or <see langword="null"/>
/// when no account in this currency has an observation.
/// </param>
/// <param name="ReportedPendingSettlement">
/// Sum of the pending settlement reported by observed accounts, or <see langword="null"/> when none
/// of them reported one.
/// </param>
/// <param name="AccountCount">Accounts in this currency, observed or not.</param>
/// <param name="AccountsWithoutObservation">Accounts with no balance observation at all.</param>
/// <param name="AccountsWithoutPendingSettlement">
/// Observed accounts whose source did not report pending settlement; the pending total excludes them.
/// </param>
/// <param name="OldestObservationDate">Earliest as-of date among the contributing observations.</param>
/// <param name="LatestObservationDate">Latest as-of date among the contributing observations.</param>
public sealed record TreasuryCashPositionDto(
    string Currency,
    bool IsReportingCurrency,
    decimal? ReportedCash,
    decimal? ReportedPendingSettlement,
    int AccountCount,
    int AccountsWithoutObservation,
    int AccountsWithoutPendingSettlement,
    DateOnly? OldestObservationDate,
    DateOnly? LatestObservationDate);

/// <summary>
/// Reconciliation row shown in Accounting operator queues.
/// </summary>
public sealed record FundReconciliationItem(
    Guid ReconciliationRunId,
    Guid AccountId,
    string AccountDisplayName,
    DateOnly AsOfDate,
    string Status,
    int TotalChecks,
    int TotalMatched,
    int TotalBreaks,
    decimal BreakAmountTotal,
    DateTimeOffset RequestedAt,
    DateTimeOffset? CompletedAt,
    string ScopeLabel = "Account",
    string? StrategyName = null,
    string? RunId = null,
    int SecurityIssueCount = 0,
    bool HasSecurityCoverageIssues = false,
    string CoverageLabel = "n/a")
{
    public decimal? ComparableBreakAmountTotal { get; init; }
    public string? BreakAmountCurrency { get; init; }
    public string? BreakAmountUnavailableReason { get; init; }
}

/// <summary>
/// Summary of recent reconciliation posture for a fund.
/// </summary>
public sealed record ReconciliationSummary(
    int RunCount,
    int OpenBreakCount,
    decimal BreakAmountTotal,
    IReadOnlyList<FundReconciliationItem> RecentRuns,
    int SecurityCoverageIssueCount = 0,
    ReconciliationBreakQueueProjectionDto? BreakQueue = null,
    LedgerImpactPreviewDto? LedgerImpactPreview = null,
    bool HasCriticalBreakOpen = false)
{
    /// <summary>Missing optional casework must not be displayed as an empty queue.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BreakQueueUnavailableReason { get; init; }

    public decimal? ComparableBreakAmountTotal { get; init; }
    public string? BreakAmountCurrency { get; init; }
    public string? BreakAmountUnavailableReason { get; init; }
}

/// <summary>
/// Shared governed lifecycle projection composed from operations continuity,
/// reconciliation break queue, report-pack lifecycle, and evidence workflow references.
/// </summary>
public sealed record GovernanceLifecycleProjectionDto(
    string DecisionPosture,
    string SignoffPosture,
    string CloseReadiness,
    string AuditTraceability,
    string? ActiveWorkflowId = null,
    OperationsWorkflowStatusDto? WorkflowStatus = null,
    OperationsApprovalStateDto? ApprovalState = null,
    DateTimeOffset? WorkflowUpdatedAtUtc = null,
    int TimelineEventCount = 0,
    int EvidenceReferenceCount = 0,
    IReadOnlyList<string>? EvidenceReferences = null,
    IReadOnlyList<string>? AuditReferences = null,
    OperationsAccountingRecordSummaryDto? AccountingRecordSummary = null,
    IReadOnlyList<OperationsEvidencePackageSummaryDto>? EvidencePackages = null,
    IReadOnlyList<OperationsReconciliationLaneSummaryDto>? ReconciliationLanes = null,
    IReadOnlyList<OperationsBreakCaseDto>? BreakCases = null,
    IReadOnlyList<OperationsCloseChecklistTaskDto>? CloseChecklist = null,
    IReadOnlyList<OperationsApprovalDto>? Approvals = null,
    OperationsReviewedAutomationSummaryDto? ReviewedAutomation = null)
{
    public IReadOnlyList<string> EvidenceReferences { get; init; } =
        EvidenceReferences ?? [];

    public IReadOnlyList<string> AuditReferences { get; init; } =
        AuditReferences ?? [];

    public IReadOnlyList<OperationsEvidencePackageSummaryDto> EvidencePackages { get; init; } =
        EvidencePackages ?? [];

    public IReadOnlyList<OperationsReconciliationLaneSummaryDto> ReconciliationLanes { get; init; } =
        ReconciliationLanes ?? [];

    public IReadOnlyList<OperationsBreakCaseDto> BreakCases { get; init; } =
        BreakCases ?? [];

    public IReadOnlyList<OperationsCloseChecklistTaskDto> CloseChecklist { get; init; } =
        CloseChecklist ?? [];

    public IReadOnlyList<OperationsApprovalDto> Approvals { get; init; } =
        Approvals ?? [];
}

/// <summary>
/// Reconciliation break-queue projection used by shared operator workflows.
/// </summary>
public sealed record ReconciliationBreakQueueProjectionDto(
    int TotalCount,
    int OpenCount,
    int InReviewCount,
    int ResolvedCount,
    int DismissedCount,
    int CriticalOpenCount,
    IReadOnlyList<ReconciliationBreakQueueProjectionItemDto> Items,
    int BreachedCount = 0,
    int AwaitingEvidenceCount = 0,
    int SignedOffEvidenceCount = 0);

/// <summary>
/// One projected reconciliation break row including routing and sign-off evidence fields.
/// </summary>
public sealed record ReconciliationBreakQueueProjectionItemDto(
    string BreakId,
    string? WorkflowId,
    ReconciliationBreakSeverity Severity,
    ReconciliationBreakQueueStatus Status,
    string? Owner,
    string? RequiredSignoffRole,
    string? SignoffStatus,
    string? RoutingTarget,
    string? RoutingDetail,
    string? EvidenceReference,
    DateTimeOffset LastUpdatedAt,
    ReconciliationCasePriority Priority = ReconciliationCasePriority.Normal,
    ReconciliationCaseSlaState SlaState = ReconciliationCaseSlaState.OnTrack,
    string? AgeBand = null,
    string? RootCauseCode = null,
    string? ResolutionCode = null,
    int CommentCount = 0,
    int EvidenceCount = 0,
    DateTimeOffset? LastActivityAt = null,
    string? LastCommentExcerpt = null,
    int RelatedCaseCount = 0,
    string? SlaBadgeLabel = null,
    string? SlaBadgeTone = null);

/// <summary>
/// Preview of accounting impact if current breaks are submitted/closed with draft ledger entries.
/// </summary>
public sealed record LedgerImpactPreviewDto(
    int DraftEntryCount,
    decimal NetDebitEffect,
    decimal NetCreditEffect,
    decimal NetBalanceDelta,
    bool HasValidationWarnings,
    IReadOnlyList<string> ValidationFlags);

/// <summary>
/// Lightweight audit row combining journal and reconciliation activity.
/// </summary>
public sealed record FundAuditEntry(
    DateTimeOffset Timestamp,
    string Category,
    string Description,
    string Reference);
