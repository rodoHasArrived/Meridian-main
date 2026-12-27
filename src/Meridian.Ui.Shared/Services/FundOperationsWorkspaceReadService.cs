using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;

using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Builds the shared Accounting and fund-operations workspace projection used by
/// the local API and future cross-workspace surfaces.
/// </summary>
public sealed partial class FundOperationsWorkspaceReadService
{

    private readonly IFundAccountService _fundAccountService;
    private readonly IStrategyRepository _strategyRepository;
    private readonly PortfolioReadService _portfolioReadService;
    private readonly ISecurityReferenceLookup? _securityReferenceLookup;
    private readonly IReconciliationRunService? _strategyReconciliationService;
    private readonly FundReconciliationQueueReader _caseworkReader;
    private readonly TimeProvider _timeProvider;
    private readonly IWorkstationTenantContextAccessor? _tenantContext;
    private readonly NavAttributionService _navAttributionService;
    private readonly ReportGenerationService _reportGenerationService;
    private readonly IGovernanceReportPackRepository? _reportPackRepository;
    private readonly ReportPackValidationService _reportPackValidationService;
    private readonly ISecurityValidationGateService? _securityValidationGate;
    private readonly IOperationsContinuityWorkflowService? _operationsContinuityWorkflowService;
    private readonly ReportPackWorkflowService? _reportPackWorkflowService;
    private readonly ReportPackDeliveryService? _reportPackDeliveryService;
    private readonly ReportingScheduleService? _reportingScheduleService;
    private readonly ReportPackRunReadService? _reportPackRunReadService;
    private readonly DirectLendingOperationsReadService? _directLendingOperationsReadService;
    private readonly ILedgerJournalStore? _ledgerJournalStore;
    private readonly BrokeragePortfolioSyncService? _brokerageSync;

    public FundOperationsWorkspaceReadService(
        IFundAccountService fundAccountService,
        IStrategyRepository strategyRepository,
        PortfolioReadService portfolioReadService,
        NavAttributionService navAttributionService,
        ReportGenerationService reportGenerationService,
        ISecurityReferenceLookup? securityReferenceLookup = null,
        IReconciliationRunService? strategyReconciliationService = null,
        IReconciliationBreakQueueRepository? breakQueueRepository = null,
        IGovernanceReportPackRepository? reportPackRepository = null,
        ReportPackValidationService? reportPackValidationService = null,
        ISecurityValidationGateService? securityValidationGate = null,
        IOperationsContinuityWorkflowService? operationsContinuityWorkflowService = null,
        ReportPackWorkflowService? reportPackWorkflowService = null,
        ReportPackDeliveryService? reportPackDeliveryService = null,
        ReportingScheduleService? reportingScheduleService = null,
        ReportPackRunReadService? reportPackRunReadService = null,
        DirectLendingOperationsReadService? directLendingOperationsReadService = null,
        ILedgerJournalStore? ledgerJournalStore = null,
        BrokeragePortfolioSyncService? brokerageSync = null,
        TimeProvider? timeProvider = null,
        IWorkstationTenantContextAccessor? tenantContext = null)
    {
        _fundAccountService = fundAccountService ?? throw new ArgumentNullException(nameof(fundAccountService));
        _strategyRepository = strategyRepository ?? throw new ArgumentNullException(nameof(strategyRepository));
        _portfolioReadService = portfolioReadService ?? throw new ArgumentNullException(nameof(portfolioReadService));
        _navAttributionService = navAttributionService ?? throw new ArgumentNullException(nameof(navAttributionService));
        _reportGenerationService = reportGenerationService ?? throw new ArgumentNullException(nameof(reportGenerationService));
        _securityReferenceLookup = securityReferenceLookup;
        _strategyReconciliationService = strategyReconciliationService;
        _caseworkReader = new FundReconciliationQueueReader(breakQueueRepository);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tenantContext = tenantContext;
        _reportPackRepository = reportPackRepository;
        _reportPackValidationService = reportPackValidationService ?? new ReportPackValidationService();
        _securityValidationGate = securityValidationGate;
        _operationsContinuityWorkflowService = operationsContinuityWorkflowService;
        _reportPackWorkflowService = reportPackWorkflowService;
        _reportPackDeliveryService = reportPackDeliveryService;
        _reportingScheduleService = reportingScheduleService;
        _reportPackRunReadService = reportPackRunReadService;
        _directLendingOperationsReadService = directLendingOperationsReadService;
        _ledgerJournalStore = ledgerJournalStore;
        _brokerageSync = brokerageSync;
    }

    private WorkspaceReadContext CaptureContext(
        string fundProfileId, DateTimeOffset asOf, ReportAccessQueryContext? access = null)
    {
        // Requests for NAV history and reports have no explicit access argument. Capture their
        // authenticated identity at the entry point. An explicit incomplete scope stays incomplete.
        if (access is null && _tenantContext is not null && _tenantContext.TryGetCurrent(out var caller))
            return new(caller.TenantId, caller.CompanyId, fundProfileId, asOf.ToUniversalTime());

        return new(access?.TenantId, access?.CompanyId, fundProfileId, asOf.ToUniversalTime());
    }

    public async Task<FundOperationsWorkspaceDto> GetWorkspaceAsync(
        FundOperationsWorkspaceQuery query,
        CancellationToken ct = default) =>
        await GetWorkspaceAsync(query, accessContext: null, ct).ConfigureAwait(false);

    public async Task<FundOperationsWorkspaceDto> GetWorkspaceAsync(
        FundOperationsWorkspaceQuery query,
        ReportAccessQueryContext? accessContext,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.FundProfileId);
        ct.ThrowIfCancellationRequested();

        var normalizedFundProfileId = query.FundProfileId.Trim();
        var asOf = query.AsOf ?? _timeProvider.GetUtcNow();
        var context = CaptureContext(normalizedFundProfileId, asOf, accessContext);
        _caseworkReader.RequireScope(context);
        var fundId = TranslateFundProfileId(normalizedFundProfileId);

        var selectedLedgerIds = NormalizeSelectedLedgerIds(query.SelectedLedgerIds);
        var allRunsTask = LoadFundScopedRunsAsync(context.RunScope, ct);
        var accountProjectionsTask = GetAccountProjectionsAsync(fundId, ct);
        var allAccountProjectionsTask = GetAllAccountProjectionsAsync(ct);
        var bankSnapshotsTask = GetBankSnapshotsAsync(fundId, ct);

        await Task.WhenAll(allRunsTask, accountProjectionsTask, bankSnapshotsTask).ConfigureAwait(false);

        var allRuns = await allRunsTask.ConfigureAwait(false);
        IReadOnlyList<StrategyRunEntry> runs = allRuns
            .Where(run => string.Equals(run.FundProfileId, normalizedFundProfileId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (selectedLedgerIds.Count > 0)
        {
            runs = runs.Where(run => selectedLedgerIds.Contains(run.RunId)).ToArray();
        }

        var accountProjections = await accountProjectionsTask.ConfigureAwait(false);
        var bankSnapshots = await bankSnapshotsTask.ConfigureAwait(false);
        var accountSummaries = accountProjections
            .Select(static projection => projection.Summary)
            .ToArray();

        var baseCurrency = ResolveCurrency(query.Currency, accountSummaries);
        var displayName = ResolveDisplayName(normalizedFundProfileId, runs);
        var ledgerBook = await BuildLedgerBookAsync(normalizedFundProfileId, runs, asOf, ct).ConfigureAwait(false);
        var ledger = await BuildLedgerSummaryAsync(
            normalizedFundProfileId,
            displayName,
            query.ScopeKind,
            query.ScopeId,
            asOf,
            ledgerBook,
            ct).ConfigureAwait(false);
        var ledgerReconciliationSnapshot = ProjectReconciliationSnapshot(ledgerBook.ReconciliationSnapshot(asOf));

        var cashTask = BuildCashFinancingSummaryAsync(
            baseCurrency,
            accountProjections,
            runs,
            ct);
        var reconciliationTask = BuildReconciliationSummaryAsync(
            normalizedFundProfileId,
            accountProjections,
            runs,
            context,
            ct);
        var navTask = BuildNavSummaryAsync(
            normalizedFundProfileId,
            baseCurrency,
            ledgerBook,
            asOf,
            ct);
        var directLendingOperationsTask = _directLendingOperationsReadService?.GetOperationsAsync(ct: ct);

        await Task.WhenAll(cashTask, reconciliationTask, navTask).ConfigureAwait(false);

        var cashBuild = await cashTask.ConfigureAwait(false);
        var cashFinancing = cashBuild.Summary;
        var reconciliation = await reconciliationTask.ConfigureAwait(false);
        var nav = await navTask.ConfigureAwait(false);
        var directLendingOperations = directLendingOperationsTask is null
            ? null
            : await directLendingOperationsTask.ConfigureAwait(false);
        var allAccountProjections = await allAccountProjectionsTask.ConfigureAwait(false);
        var crossFundConsolidations = await BuildCrossFundReportingConsolidationsAsync(
            normalizedFundProfileId,
            baseCurrency,
            allAccountProjections,
            allRuns,
            asOf,
            ct).ConfigureAwait(false);
        var accountScope = await TreasuryAccountScope.ResolveAsync(accountSummaries, _brokerageSync, ct).ConfigureAwait(false);
        var reporting = BuildReportingSummary(
            normalizedFundProfileId,
            accountSummaries,
            accountScope,
            ledger,
            ledgerReconciliationSnapshot,
            cashFinancing,
            nav,
            cashBuild.RunSources,
            crossFundConsolidations,
            asOf,
            accessContext);
        var governance = await BuildGovernanceLifecycleProjectionAsync(
            normalizedFundProfileId,
            accountSummaries,
            reconciliation,
            ct).ConfigureAwait(false);
        var accountHeadline = await BuildAccountHeadlineAsync(
            query, normalizedFundProfileId, selectedLedgerIds.Count, baseCurrency, asOf, accountProjections, accountScope, ct)
            .ConfigureAwait(false);
        var workspace = BuildWorkspaceSummary(
            normalizedFundProfileId,
            displayName,
            baseCurrency,
            asOf,
            accountSummaries,
            cashFinancing,
            reconciliation,
            ledger,
            accountHeadline);

        return new FundOperationsWorkspaceDto(
            FundProfileId: normalizedFundProfileId,
            DisplayName: displayName,
            BaseCurrency: baseCurrency,
            AsOf: asOf,
            RecordedRunCount: runs.Count,
            RelatedRunIds: runs.Select(static run => run.RunId).ToArray(),
            Workspace: workspace,
            Ledger: ledger,
            LedgerReconciliationSnapshot: ledgerReconciliationSnapshot,
            Accounts: accountSummaries,
            BankSnapshots: bankSnapshots,
            CashFinancing: cashFinancing,
            Reconciliation: reconciliation,
            Nav: nav,
            Reporting: reporting,
            Governance: governance,
            DirectLendingOperations: directLendingOperations);
    }

    private static HashSet<string> NormalizeSelectedLedgerIds(IReadOnlyList<string>? selectedLedgerIds) =>
        selectedLedgerIds?
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
        ?? [];

    private static FundWorkspaceSummary BuildWorkspaceSummary(
        string fundProfileId,
        string displayName,
        string baseCurrency,
        DateTimeOffset asOf,
        IReadOnlyList<FundAccountSummary> accounts,
        CashFinancingSummary cashFinancing,
        ReconciliationSummary reconciliation,
        FundLedgerSummary ledger,
        FundAccountHeadlineDto accountHeadline)
    {
        var securityResolvedCount = ledger.TrialBalance.Count(static line => line.Security is not null);
        var securityMissingCount = ledger.TrialBalance.Count(static line =>
            (line.SecurityId.HasValue || !string.IsNullOrWhiteSpace(line.Symbol)) &&
            line.Security is null);

        return new FundWorkspaceSummary(
            FundProfileId: fundProfileId,
            FundDisplayName: displayName,
            BaseCurrency: baseCurrency,
            AsOf: asOf,
            TotalAccounts: accounts.Count,
            BankAccountCount: accounts.Count(static account => account.AccountType == AccountTypeDto.Bank),
            BrokerageAccountCount: accounts.Count(static account => account.AccountType == AccountTypeDto.Brokerage),
            CustodyAccountCount: accounts.Count(static account => account.AccountType == AccountTypeDto.Custody),
            TotalCash: cashFinancing.TotalCash,
            GrossExposure: cashFinancing.GrossExposure,
            NetExposure: cashFinancing.NetExposure,
            TotalEquity: null,
            FinancingCost: cashFinancing.FinancingCost,
            PendingSettlement: cashFinancing.PendingSettlement,
            OpenReconciliationBreaks: reconciliation.OpenBreakCount,
            ReconciliationRuns: reconciliation.RunCount,
            JournalEntryCount: ledger.JournalEntryCount,
            TrialBalanceLineCount: ledger.TrialBalance.Count,
            SecurityResolvedCount: securityResolvedCount,
            SecurityMissingCount: securityMissingCount,
            SecurityCoverageIssues: reconciliation.SecurityCoverageIssueCount,
            AccountHeadline: accountHeadline);
    }

    private async Task<GovernanceLifecycleProjectionDto> BuildGovernanceLifecycleProjectionAsync(
        string fundProfileId,
        IReadOnlyList<FundAccountSummary> accounts,
        ReconciliationSummary reconciliation,
        CancellationToken ct)
    {
        OperationsContinuityWorkflowSummaryDto? activeWorkflowSummary = null;
        OperationsContinuityWorkflowDto? activeWorkflow = null;
        IReadOnlyList<OperationsTimelineEntryDto> timeline = [];
        if (_operationsContinuityWorkflowService is not null)
        {
            var summaries = await _operationsContinuityWorkflowService
                .ListAsync(ct: ct)
                .ConfigureAwait(false);
            var accountIds = accounts
                .Select(static account => account.AccountId)
                .ToHashSet();
            var scopedSummaries = summaries
                .Where(summary => accountIds.Contains(summary.FundAccountId))
                .ToArray();

            activeWorkflowSummary = scopedSummaries
                .OrderByDescending(static item => item.UpdatedAtUtc)
                .FirstOrDefault();

            if (activeWorkflowSummary is not null)
            {
                activeWorkflow = await _operationsContinuityWorkflowService
                    .GetAsync(activeWorkflowSummary.WorkflowId, ct)
                    .ConfigureAwait(false);

                timeline = await _operationsContinuityWorkflowService
                    .GetTimelineAsync(activeWorkflowSummary.WorkflowId, ct)
                    .ConfigureAwait(false);
            }
        }

        FundReportPackHistoryItemDto? latestReportPack = null;
        if (_reportPackRepository is not null)
        {
            var history = await _reportPackRepository
                .GetHistoryAsync(fundProfileId, limit: 1, ct)
                .ConfigureAwait(false);
            latestReportPack = history.FirstOrDefault();
        }

        var evidenceReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var traceReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var evidence in activeWorkflow?.EvidenceLinks ?? [])
        {
            if (!string.IsNullOrWhiteSpace(evidence.EvidenceId))
            {
                evidenceReferences.Add(evidence.EvidenceId);
            }

            if (!string.IsNullOrWhiteSpace(evidence.Route))
            {
                traceReferences.Add(evidence.Route);
            }
        }

        foreach (var entry in timeline)
        {
            traceReferences.Add(entry.AuditId.ToString("N"));
            traceReferences.Add(entry.CurrentHash);
            foreach (var reference in entry.References)
            {
                if (!string.IsNullOrWhiteSpace(reference.EvidenceId))
                {
                    evidenceReferences.Add(reference.EvidenceId);
                }
            }
        }

        foreach (var queueItem in reconciliation.BreakQueue?.Items ?? [])
        {
            if (!string.IsNullOrWhiteSpace(queueItem.EvidenceReference))
            {
                evidenceReferences.Add(queueItem.EvidenceReference);
            }

            if (!string.IsNullOrWhiteSpace(queueItem.WorkflowId))
            {
                traceReferences.Add(queueItem.WorkflowId);
            }
        }

        var decisionPosture = activeWorkflow?.ReconciliationState switch
        {
            OperationsReconciliationStateDto.ExceptionsOpen or OperationsReconciliationStateDto.InReview
                => "Reconciliation decisions are still open in the shared workflow queue.",
            OperationsReconciliationStateDto.Cleared or OperationsReconciliationStateDto.Complete
                => "Reconciliation decisions are cleared in shared lifecycle state.",
            _ when reconciliation.OpenBreakCount > 0
                => $"{reconciliation.OpenBreakCount} reconciliation break(s) still need shared decision records.",
            _ => "Reconciliation decision posture is aligned with shared Accounting state."
        };

        var signoffPosture = activeWorkflow?.ApprovalState switch
        {
            OperationsApprovalStateDto.Approved => "Sign-off is approved in shared continuity lifecycle.",
            OperationsApprovalStateDto.Rejected => "Sign-off is rejected; approval lifecycle requires remediation.",
            OperationsApprovalStateDto.Submitted or OperationsApprovalStateDto.ReviewerAssigned
                => "Sign-off is submitted and awaiting reviewer decision in shared lifecycle.",
            _ => "Sign-off is pending shared approval evidence."
        };

        // This fund-wide query has no explicit account/book/entity/period close scope.
        // Only the shared command-center projection may attest readiness for a declared subject.
        const string closeReadiness = "Close readiness requires a scoped shared evaluation. Select the fund, book, account, entity, and period in the close command center.";

        var auditTraceability = timeline.Count > 0 || evidenceReferences.Count > 0
            ? $"Traceability is backed by {timeline.Count} lifecycle event(s) and {evidenceReferences.Count} evidence reference(s)."
            : "Traceability references are pending shared timeline and evidence responses.";

        return new GovernanceLifecycleProjectionDto(
            DecisionPosture: decisionPosture,
            SignoffPosture: signoffPosture,
            CloseReadiness: closeReadiness,
            AuditTraceability: auditTraceability,
            ActiveWorkflowId: activeWorkflowSummary?.WorkflowId.ToString(),
            WorkflowStatus: activeWorkflow?.Status ?? activeWorkflowSummary?.Status,
            ApprovalState: activeWorkflow?.ApprovalState,
            WorkflowUpdatedAtUtc: activeWorkflow?.UpdatedAtUtc ?? activeWorkflowSummary?.UpdatedAtUtc,
            TimelineEventCount: timeline.Count,
            EvidenceReferenceCount: evidenceReferences.Count,
            EvidenceReferences: evidenceReferences.OrderBy(static value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            AuditReferences: traceReferences.OrderBy(static value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            AccountingRecordSummary: activeWorkflow?.AccountingRecordSummary,
            EvidencePackages: activeWorkflow?.EvidencePackages,
            ReconciliationLanes: activeWorkflow?.ReconciliationLanes,
            BreakCases: activeWorkflow?.BreakCases,
            CloseChecklist: activeWorkflow?.CloseChecklist,
            Approvals: activeWorkflow?.Approvals,
            ReviewedAutomation: activeWorkflow?.ReviewedAutomation);
    }

    private static string NormalizeCutId(string value)
    {
        var normalized = new string(value
            .Where(static character => char.IsLetterOrDigit(character) || character is '-' or '_')
            .Select(static character => char.ToLowerInvariant(character))
            .ToArray());
        return string.IsNullOrWhiteSpace(normalized) ? "unassigned" : normalized;
    }

    private static string ResolveDisplayName(
        string fundProfileId,
        IReadOnlyList<StrategyRunEntry> runs)
        => runs
            .Select(static run => run.FundDisplayName)
            .FirstOrDefault(static name => !string.IsNullOrWhiteSpace(name))
            ?? fundProfileId;

    private static string ResolveCurrency(
        string? requestedCurrency,
        IReadOnlyList<FundAccountSummary> accounts)
        => !string.IsNullOrWhiteSpace(requestedCurrency)
            ? requestedCurrency.Trim().ToUpperInvariant()
            : accounts.Select(static account => account.BaseCurrency)
                .FirstOrDefault(static currency => !string.IsNullOrWhiteSpace(currency))
            ?? "USD";

    internal static Guid TranslateFundProfileId(string fundProfileId)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(fundProfileId));
        return new Guid(bytes);
    }
}
