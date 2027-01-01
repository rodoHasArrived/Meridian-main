import type { LedgerDimensionQueryOptions, LedgerJournalQueryOptions, LedgerTrialBalanceQueryOptions } from "./ledger-query-options";
export type { LedgerDimensionQueryOptions, LedgerJournalQueryOptions, LedgerTrialBalanceQueryOptions } from "./ledger-query-options";
import { UI_API_ROUTES } from "./ui-api-routes.generated";
import { queryString } from "./endpoint-query-string";
import { pathSegment, routeWithParam } from "./endpoint-route";
export { pathSegment, routeWithParam } from "./endpoint-route";
export { workstationAssetMarketValuationEndpoint, workstationRetainedAssetMarketValuationEndpoint } from "./workstation-endpoints.asset-valuation";
export type { AssetMarketValuationQuery } from "./workstation-endpoints.asset-valuation";
import { EXECUTION_API_ENDPOINTS } from "./workstation-endpoints.execution";
export { EXECUTION_API_ENDPOINTS } from "./workstation-endpoints.execution";

export const WORKSTATION_API_ENDPOINTS = {
  systemStatus: UI_API_ROUTES.Status,
  demoMode: UI_API_ROUTES.DemoMode,
  runtimeLifecycle: "/api/system/lifecycle",
  runtimeShutdown: "/api/system/shutdown",
  runtimeShutdownReceiptsLatest: "/api/system/shutdown/receipts/latest",
  session: UI_API_ROUTES.WorkstationSession,
  strategy: UI_API_ROUTES.WorkstationStrategy,
  strategyBriefing: UI_API_ROUTES.WorkstationStrategyBriefing,
  trading: UI_API_ROUTES.WorkstationTrading,
  tradingReadiness: UI_API_ROUTES.WorkstationTradingReadiness,
  tradingBrokerageRecovery: UI_API_ROUTES.WorkstationTradingBrokerageRecovery,
  operatorInbox: UI_API_ROUTES.WorkstationOperatorInbox,
  crossScreenCounts: UI_API_ROUTES.WorkstationCrossScreenCounts,
  scopeOptions: UI_API_ROUTES.WorkstationScopeOptions,
  portfolio: UI_API_ROUTES.WorkstationPortfolio,
  portfolioSummary: UI_API_ROUTES.WorkstationPortfolioSummary,
  portfolioMultiAssetCoverage: UI_API_ROUTES.WorkstationPortfolioMultiAssetCoverage,
  assetOperations: "/api/workstation/assets",
  firstRunStatus: "/api/workstation/first-run/",
  firstRunComplete: "/api/workstation/first-run/complete",
  firstRunOutcomeComplete: "/api/workstation/first-run/outcomes/complete",
  desktopLaunch: "/api/workstation/desktop/launch",
  financialRecordExplorer: UI_API_ROUTES.WorkstationFinancialRecordExplorer,
  financialRecordExplorerRecord: UI_API_ROUTES.WorkstationFinancialRecordExplorerRecord,
  financialRecordExplorerSavedViews: UI_API_ROUTES.WorkstationFinancialRecordExplorerSavedViews,
  data: UI_API_ROUTES.WorkstationData,
  dataQuery: UI_API_ROUTES.WorkstationDataQuery,
  dataUploadTemplates: UI_API_ROUTES.WorkstationDataUploadTemplates,
  dataUploadPreview: UI_API_ROUTES.WorkstationDataUploadPreview,
  dataUploadWorkbook: UI_API_ROUTES.WorkstationDataUploadWorkbook,
  dataUploadWorkbookPreview: UI_API_ROUTES.WorkstationDataUploadWorkbookPreview,
  ingestionOperations: UI_API_ROUTES.WorkstationIngestionOperations,
  ingestionOperation: UI_API_ROUTES.WorkstationIngestionOperationById,
  ingestionOperationAction: UI_API_ROUTES.WorkstationIngestionOperationAction,
  storageAssurance: UI_API_ROUTES.WorkstationStorageAssurance,
  storageMaintenancePreview: UI_API_ROUTES.WorkstationStorageMaintenancePreview,
  storageMaintenanceExecute: UI_API_ROUTES.WorkstationStorageMaintenanceExecute,
  accounting: UI_API_ROUTES.WorkstationAccounting,
  ledgerBooks: UI_API_ROUTES.LedgerBooks,
  ledgerPeriods: UI_API_ROUTES.LedgerPeriods,
  ledgerPeriodTrialBalance: UI_API_ROUTES.LedgerPeriodTrialBalance,
  ledgerPeriodPnlSummary: UI_API_ROUTES.LedgerPeriodPnlSummary,
  ledgerPeriodJournalEntries: UI_API_ROUTES.LedgerPeriodJournalEntries,
  accountingConfiguration: UI_API_ROUTES.LedgerAccountingConfiguration,
  accountingConfigurationChart: UI_API_ROUTES.LedgerAccountingConfigurationChart,
  accountingConfigurationTemplates: UI_API_ROUTES.LedgerAccountingConfigurationTemplates,
  accountingConfigurationPostingRules: UI_API_ROUTES.LedgerAccountingConfigurationPostingRules,
  accountingConfigurationPostingRulePromotionApprovals: UI_API_ROUTES.LedgerAccountingConfigurationPostingRulePromotionApprovals,
  accountingConfigurationPreview: UI_API_ROUTES.LedgerAccountingConfigurationPreview,
  accountingConfigurationPostingRuleDryRun: UI_API_ROUTES.LedgerAccountingConfigurationPostingRuleDryRun,
  accountingConfigurationPostingRuleCandidates: UI_API_ROUTES.LedgerAccountingConfigurationPostingRuleCandidates,
  accountingConfigurationPostingRuleTests: UI_API_ROUTES.LedgerAccountingConfigurationPostingRuleTests,
  accountingConfigurationPostingRuleTestCases: UI_API_ROUTES.LedgerAccountingConfigurationPostingRuleTestCases,
  accountingConfigurationActivate: UI_API_ROUTES.LedgerAccountingConfigurationActivate,
  accountingConfigurationAudit: UI_API_ROUTES.LedgerAccountingConfigurationAudit,
  ledgerAuditIntegrity: UI_API_ROUTES.LedgerAuditIntegrity,
  ledgerAuditChecks: UI_API_ROUTES.LedgerAuditChecks,
  closeManagementPeriodPlan: UI_API_ROUTES.LedgerCloseManagementPeriodPlan,
  closeManagementPeriodPlanConfiguration: UI_API_ROUTES.LedgerCloseManagementPeriodPlanConfiguration,
  closeManagementLateAdjustments: UI_API_ROUTES.LedgerCloseManagementLateAdjustments,
  closeManagementLateAdjustmentReview: UI_API_ROUTES.LedgerCloseManagementLateAdjustmentReview,
  closeManagementTaskSignOffs: UI_API_ROUTES.LedgerCloseManagementTaskSignOffs,
  closeManagementEvidenceReview: UI_API_ROUTES.LedgerCloseManagementEvidenceReview,
  closeManagementPeriodLock: UI_API_ROUTES.LedgerCloseManagementPeriodLock,
  closeManagementPeriodReopen: UI_API_ROUTES.LedgerCloseManagementPeriodReopen,
  periodAdjustmentPrepare: UI_API_ROUTES.LedgerPeriodAdjustmentPrepare,
  periodAdjustmentScheduleMarkReversal: UI_API_ROUTES.LedgerPeriodAdjustmentScheduleMarkReversal,
  manualJournalEntryWorkbench: UI_API_ROUTES.LedgerManualJournalEntryWorkbench,
  privateCapitalActivity: UI_API_ROUTES.LedgerPrivateCapitalActivity,
  privateCapitalFundEventRecord: UI_API_ROUTES.LedgerPrivateCapitalFundEventRecord,
  privateCapitalFundEventCommandCenter: UI_API_ROUTES.LedgerPrivateCapitalFundEventCommandCenter,
  privateCapitalCapitalAccountSubledger: UI_API_ROUTES.LedgerPrivateCapitalCapitalAccountSubledger,
  privateCapitalReportOutput: UI_API_ROUTES.LedgerPrivateCapitalReportOutput,
  privateCapitalCapitalAccountWorkbench: UI_API_ROUTES.LedgerPrivateCapitalCapitalAccountWorkbench,
  manualJournalEntryDrafts: UI_API_ROUTES.LedgerManualJournalEntryDrafts,
  manualJournalEntryValidate: UI_API_ROUTES.LedgerManualJournalEntryValidate,
  manualJournalEntrySubmitApproval: UI_API_ROUTES.LedgerManualJournalEntrySubmitApproval,
  manualJournalEntryEvidence: UI_API_ROUTES.LedgerManualJournalEntryEvidence,
  manualJournalEntryLifecycleAction: UI_API_ROUTES.LedgerManualJournalEntryLifecycleAction,
  dailyValuationSchedules: UI_API_ROUTES.LedgerJournalAutomationDailyMarkToMarketSchedules,
  dailyValuationRunDue: UI_API_ROUTES.LedgerJournalAutomationDailyMarkToMarketRunDue,
  dailyValuationBatchLifecycle: UI_API_ROUTES.LedgerJournalAutomationDailyMarkToMarketBatchLifecycle,
  accountingReportPackage: UI_API_ROUTES.LedgerReportsAccountingPackage,
  accountingReportPackages: UI_API_ROUTES.LedgerReportsAccountingPackages,
  accountingReportPackageExport: UI_API_ROUTES.LedgerReportsAccountingPackageExport,
  accountingReportPackageCertification: UI_API_ROUTES.LedgerReportsAccountingPackageCertification,
  reporting: UI_API_ROUTES.WorkstationReporting,
  reportingStructuredExport: UI_API_ROUTES.WorkstationReportingStructuredExport,
  workflowSummary: UI_API_ROUTES.WorkstationWorkflowSummary,
  featureCapabilities: UI_API_ROUTES.WorkstationFeatureCapabilities,
  extensibilityCatalog: UI_API_ROUTES.WorkstationExtensibilityCatalog,
  extensibilityTenantTemplates: UI_API_ROUTES.WorkstationExtensibilityTenantTemplates,
  extensibilityTenantTemplate: UI_API_ROUTES.WorkstationExtensibilityTenantTemplateById,
  extensibilityTenantTemplateActivate: UI_API_ROUTES.WorkstationExtensibilityTenantTemplateActivate,
  extensibilityTenantTemplateActivations: UI_API_ROUTES.WorkstationExtensibilityTenantTemplateActivations,
  extensibilityTenantTemplateReadiness: UI_API_ROUTES.WorkstationExtensibilityTenantTemplateReadiness,
  workflowLibrary: UI_API_ROUTES.WorkstationWorkflowLibrary,
  workflowPresets: UI_API_ROUTES.WorkstationWorkflowPresets,
  operationsContinuity: UI_API_ROUTES.OperationsContinuity,
  operationsContinuityApprovalPolicyMatrix: UI_API_ROUTES.OperationsContinuityApprovalPolicyMatrix,
  operationsContinuityApprovalPolicyRules: UI_API_ROUTES.OperationsContinuityApprovalPolicyRules,
  operationsContinuityCloseCalendar: UI_API_ROUTES.OperationsContinuityCloseCalendar,
  operationsContinuityCloseCalendarItems: UI_API_ROUTES.OperationsContinuityCloseCalendarItems,
  financialOperationsCommandCenter: UI_API_ROUTES.FinancialOperationsCommandCenter,
  operationsPrivateCapitalCloseCockpit: UI_API_ROUTES.OperationsPrivateCapitalCloseCockpit,
  runHistory: UI_API_ROUTES.RunHistory,
  runTimeline: UI_API_ROUTES.RunsTimeline,
  runSweeps: UI_API_ROUTES.RunsSweeps,
  evidenceSubjects: UI_API_ROUTES.WorkstationEvidenceSubjects,
  evidenceVaultSearch: UI_API_ROUTES.WorkstationEvidenceVaultSearch,
  evidenceVaultIntake: UI_API_ROUTES.WorkstationEvidenceVaultIntake,
  evidenceVaultRequestLists: UI_API_ROUTES.WorkstationEvidenceVaultRequestLists,
  evidenceVaultDocuments: UI_API_ROUTES.WorkstationEvidenceVaultDocuments,
  evidenceTemplates: UI_API_ROUTES.WorkstationEvidenceTemplates
} as const;

export function workstationIngestionOperationEndpoint(jobId: string): string {
  return routeWithParam(WORKSTATION_API_ENDPOINTS.ingestionOperation, "jobId", jobId);
}

export function ledgerPeriodsEndpoint(query: { ledgerBookId?: string | null; status?: string | null } = {}): string {
  const params = new URLSearchParams();
  if (query.ledgerBookId) {
    params.set("ledgerBookId", query.ledgerBookId);
  }
  if (query.status) {
    params.set("status", query.status);
  }

  const suffix = params.toString();
  return suffix ? `${WORKSTATION_API_ENDPOINTS.ledgerPeriods}?${suffix}` : WORKSTATION_API_ENDPOINTS.ledgerPeriods;
}

export function ledgerPeriodTrialBalanceEndpoint(periodId: string): string {
  return routeWithParam(WORKSTATION_API_ENDPOINTS.ledgerPeriodTrialBalance, "periodId", periodId);
}

export function ledgerPeriodPnlSummaryEndpoint(periodId: string): string {
  return routeWithParam(WORKSTATION_API_ENDPOINTS.ledgerPeriodPnlSummary, "periodId", periodId);
}

export function ledgerPeriodJournalEntriesEndpoint(periodId: string, query: { instrumentId?: string | null; accountId?: string | null } = {}): string {
  const route = routeWithParam(WORKSTATION_API_ENDPOINTS.ledgerPeriodJournalEntries, "periodId", periodId);
  const params = new URLSearchParams();
  if (query.instrumentId) params.set("instrumentId", query.instrumentId);
  if (query.accountId) params.set("dimensionAccountId", query.accountId);
  return params.size ? `${route}?${params}` : route;
}

export function workstationIngestionOperationActionEndpoint(jobId: string, action: string): string {
  return routeWithParam(
    routeWithParam(WORKSTATION_API_ENDPOINTS.ingestionOperationAction, "jobId", jobId),
    "action",
    action
  );
}

export const AUTH_API_ENDPOINTS = {
  roles: UI_API_ROUTES.AuthApiRoles,
  roleProfiles: UI_API_ROUTES.AuthApiRoleProfiles,
  accounts: UI_API_ROUTES.AuthApiAccounts,
  accountByUsername: UI_API_ROUTES.AuthApiAccountByUsername,
  accountPasswordReset: UI_API_ROUTES.AuthApiAccountPasswordReset,
  accountDisable: UI_API_ROUTES.AuthApiAccountDisable,
  sessionsRevoke: UI_API_ROUTES.AuthApiSessionsRevoke,
  audit: UI_API_ROUTES.AuthApiAudit,
  accessAssignments: UI_API_ROUTES.AuthApiAccessAssignments,
  accessAssignmentRevoke: UI_API_ROUTES.AuthApiAccessAssignmentRevoke
} as const;

export const FUND_STRUCTURE_API_ENDPOINTS = {
  setupDraftValidate: UI_API_ROUTES.FundStructureSetupDraftValidate,
  setupDraftCreate: UI_API_ROUTES.FundStructureSetupDraftCreate,
  ledgerMappingWorkbench: "/api/fund-structure/ledger-mapping-view",
  ledgerMappingAssignments: UI_API_ROUTES.FundStructureLedgerMappingAssignments,
  transactionLabPreview: "/api/fund-structure/accounting/transaction-lab/preview",
  reportingStructuredExport: UI_API_ROUTES.ReportingStructuredExport,
  reportingTemplateDrafts: "/api/fund-structure/reporting/templates/drafts",
  reportingTemplateRender: "/api/fund-structure/reporting/templates/render",
  reportingRuns: UI_API_ROUTES.ReportingRuns,
  reportingRunReadiness: UI_API_ROUTES.ReportingRunReadiness,
  reportingRunAuditTrail: UI_API_ROUTES.ReportingRunAuditTrail,
  reportingRunReportWriterGrid: UI_API_ROUTES.ReportingRunReportWriterGrid,
  reportingStarterKits: UI_API_ROUTES.ReportingStarterKits,
  reportingStarterKitProvision: UI_API_ROUTES.ReportingStarterKitProvision,
  reportingSchedules: UI_API_ROUTES.ReportingSchedules,
  reportingSchedulePause: UI_API_ROUTES.ReportingSchedulePause,
  reportingScheduleResume: UI_API_ROUTES.ReportingScheduleResume,
  reportingScheduleDisable: UI_API_ROUTES.ReportingScheduleDisable,
  reportingScheduleDelete: UI_API_ROUTES.ReportingScheduleDelete,
  reportingScheduleRunNow: UI_API_ROUTES.ReportingScheduleRunNow
} as const;

export const FAMILY_OFFICE_API_ENDPOINTS = {
  overview: UI_API_ROUTES.WorkstationFamilyOfficeOverview,
  returns: UI_API_ROUTES.WorkstationFamilyOfficeReturns
} as const;

export const WORKSTATION_API_ENDPOINT_TEMPLATES = {
  runLedger: UI_API_ROUTES.RunsLedger,
  runContinuity: UI_API_ROUTES.RunsContinuity,
  runReviewPacket: UI_API_ROUTES.RunsReviewPacket,
  runReconciliation: UI_API_ROUTES.RunsReconciliation
} as const;

export function evidenceVaultDocumentReviewEndpoint(vaultId: string, documentId: string): string {
  return `/api/workstation/evidence/vault/${encodeURIComponent(vaultId)}/documents/${encodeURIComponent(documentId)}/review`;
}

export const BANKING_API_ENDPOINTS = {
  pendingPayments: "/api/banking/payments/pending",
  paymentApprove: "/api/banking/payments/{pendingPaymentId}/approve",
  paymentReject: "/api/banking/payments/{pendingPaymentId}/reject",
  transactions: "/api/banking/transactions"
} as const;

export function bankingPendingPaymentsEndpoint(entityId: string): string {
  return `${BANKING_API_ENDPOINTS.pendingPayments}${bankingEntityQuery(entityId)}`;
}

export function bankingPaymentApproveEndpoint(pendingPaymentId: string, entityId: string): string {
  return `${routeWithParam(BANKING_API_ENDPOINTS.paymentApprove, "pendingPaymentId", pendingPaymentId)}${bankingEntityQuery(entityId)}`;
}

export function bankingPaymentRejectEndpoint(pendingPaymentId: string, entityId: string): string {
  return `${routeWithParam(BANKING_API_ENDPOINTS.paymentReject, "pendingPaymentId", pendingPaymentId)}${bankingEntityQuery(entityId)}`;
}

function bankingEntityQuery(entityId: string): string {
  if (!entityId.trim()) {
    throw new Error("Select an entity before reviewing payments.");
  }
  return queryString({ entityId: entityId.trim() });
}

export function bankingTransactionsEndpoint(entityId?: string): string {
  return `${BANKING_API_ENDPOINTS.transactions}${queryString({ entityId })}`;
}

export const RISK_API_ENDPOINTS = {
  rules: "/api/risk/rules",
  headroom: "/api/risk/headroom",
  escalations: "/api/risk/escalations"
} as const;

/** Approve endpoint for a parked governed-approval escalation. */
export function riskEscalationApproveEndpoint(escalationId: string): string {
  return `${RISK_API_ENDPOINTS.escalations}/${pathSegment(escalationId, "escalationId")}/approve`;
}

/** Deny endpoint for a parked governed-approval escalation. */
export function riskEscalationDenyEndpoint(escalationId: string): string {
  return `${RISK_API_ENDPOINTS.escalations}/${pathSegment(escalationId, "escalationId")}/deny`;
}

export const REPLAY_API_ENDPOINTS = {
  files: UI_API_ROUTES.ReplayFiles,
  start: UI_API_ROUTES.ReplayStart
} as const;

export const PROMOTION_API_ENDPOINTS = {
  approve: UI_API_ROUTES.PromotionApprove,
  evaluate: "/api/promotion/evaluate",
  reject: UI_API_ROUTES.PromotionReject,
  history: UI_API_ROUTES.PromotionHistory,
  readiness: UI_API_ROUTES.PromotionApprovalReadiness
} as const;

export const PORTFOLIO_API_ENDPOINTS = {
  aggregate: UI_API_ROUTES.PortfolioAggregate,
  exposure: UI_API_ROUTES.PortfolioExposure,
  household: "/api/portfolio/household",
  cashLadder: UI_API_ROUTES.PortfolioCashLadder,
  cashLadderScenarios: UI_API_ROUTES.PortfolioCashLadderScenarios
} as const;

export const EXPORT_API_ENDPOINTS = {
  analysis: UI_API_ROUTES.ExportAnalysis,
  formats: UI_API_ROUTES.ExportFormats,
  preview: UI_API_ROUTES.ExportPreview,
  reportPacks: UI_API_ROUTES.FundReportPacks,
  reportPackEvidenceBundle: UI_API_ROUTES.FundReportPackEvidenceBundle
} as const;

export const BROKERAGE_CONNECTION_API_ENDPOINTS = {
  base: "/api/brokerage-connections"
} as const;

export const STRATEGY_API_ENDPOINTS = {
  paperReplay: UI_API_ROUTES.WorkstationPaperReplay,
  base: "/api/strategies"
} as const;

export const STRATEGY_DESIGNER_API_ENDPOINTS = {
  templates: UI_API_ROUTES.WorkstationStrategyDesignerTemplates,
  fieldCatalog: UI_API_ROUTES.WorkstationStrategyDesignerFieldCatalog,
  drafts: UI_API_ROUTES.WorkstationStrategyDesignerDrafts,
  validate: UI_API_ROUTES.WorkstationStrategyDesignerValidate,
  preview: UI_API_ROUTES.WorkstationStrategyDesignerPreview,
  replay: UI_API_ROUTES.WorkstationStrategyDesignerReplay,
  runBacktest: UI_API_ROUTES.WorkstationStrategyDesignerRunBacktest
} as const;

export const STRATEGY_ENGINE_API_ENDPOINTS = {
  definitions: UI_API_ROUTES.WorkstationStrategyEngineDefinitions,
  validateRun: UI_API_ROUTES.WorkstationStrategyEngineValidateRun
} as const;

export const SECURITY_MASTER_API_ENDPOINTS = {
  base: UI_API_ROUTES.SecurityMasterCreate,
  assetProfiles: UI_API_ROUTES.SecurityMasterAssetProfiles,
  assetProfileDrafts: UI_API_ROUTES.SecurityMasterAssetProfileDrafts,
  assetProfileApprove: UI_API_ROUTES.SecurityMasterAssetProfileApprove,
  assetProfileRollback: UI_API_ROUTES.SecurityMasterAssetProfileRollback,
  workstationSecurities: UI_API_ROUTES.WorkstationSecurityMasterSearch,
  workstationConflictsBulkResolve: UI_API_ROUTES.WorkstationSecurityMasterBulkResolveConflicts,
  corporateActionInbox: UI_API_ROUTES.SecurityMasterCorporateActionsInbox,
  qualityReportLatest: UI_API_ROUTES.SecurityMasterQualityReportLatest,
  qualityReportRun: UI_API_ROUTES.SecurityMasterQualityReportRun
} as const;

/** Coverage draft route carries a `{symbol}` path segment substituted client-side. */
export function securityMasterCoverageDraftEndpoint(symbol: string): string {
  return UI_API_ROUTES.SecurityMasterCoverageDraft.replace("{symbol}", encodeURIComponent(symbol));
}

export function securityMasterCorporateActionCaseConflictsEndpoint(
  caseId: string,
  query: { state?: string | null; take?: number | null } = {}
): string {
  const route = UI_API_ROUTES.SecurityMasterCorporateActionCaseConflicts.replace(
    "{caseId:guid}",
    encodeURIComponent(caseId)
  );
  const params = new URLSearchParams();
  if (query.state) {
    params.set("state", query.state);
  }
  if (query.take != null) {
    params.set("take", String(query.take));
  }
  const suffix = params.toString();
  return suffix ? `${route}?${suffix}` : route;
}

export function securityMasterCorporateActionCaseConflictEndpoint(
  caseId: string,
  conflictId: string
): string {
  return UI_API_ROUTES.SecurityMasterCorporateActionCaseConflict
    .replace("{caseId:guid}", encodeURIComponent(caseId))
    .replace("{conflictId:guid}", encodeURIComponent(conflictId));
}

export function securityMasterCorporateActionSourceProposalRejectEndpoint(proposalId: string): string {
  return UI_API_ROUTES.SecurityMasterCorporateActionSourceProposalReject.replace(
    "{proposalId:guid}",
    encodeURIComponent(proposalId)
  );
}

export function securityMasterCorporateActionSourceProposalAcceptEndpoint(proposalId: string): string {
  return UI_API_ROUTES.SecurityMasterCorporateActionSourceProposalAccept.replace(
    "{proposalId:guid}",
    encodeURIComponent(proposalId)
  );
}

export function securityMasterCorporateActionSourceProposalImpactEndpoint(proposalId: string): string {
  return UI_API_ROUTES.SecurityMasterCorporateActionSourceProposalImpact.replace("{proposalId:guid}", encodeURIComponent(proposalId));
}

export * from "./workstation-endpoints.security-master-review";
export * from "./workstation-endpoints.strategy-builder";
export * from "./workstation-endpoints.quality-watch";
export * from "./workstation-endpoints.obligation-agenda";
export * from "./workstation-endpoints.activity-exchange";
export * from "./workstation-endpoints.lot-exchange";

export const REFERENCE_DATA_API_ENDPOINTS = {
  edgarFiler: UI_API_ROUTES.ReferenceDataEdgarFiler,
  edgarFacts: UI_API_ROUTES.ReferenceDataEdgarFacts,
  edgarSecurityData: UI_API_ROUTES.ReferenceDataEdgarSecurityData,
  bondReference: UI_API_ROUTES.ReferenceDataBondReference,
  bondLifecycle: UI_API_ROUTES.ReferenceDataBondLifecycle,
  bondAccrualConvention: UI_API_ROUTES.ReferenceDataBondAccrualConvention,
  bondIssuerLadder: UI_API_ROUTES.ReferenceDataBondIssuerLadder,
  bondMaturityLadder: UI_API_ROUTES.ReferenceDataBondMaturityLadder,
  optionContract: UI_API_ROUTES.ReferenceDataOptionContract,
  optionSeries: UI_API_ROUTES.ReferenceDataOptionSeries,
  optionUnderlyingLinkage: UI_API_ROUTES.ReferenceDataOptionUnderlyingLinkage,
  optionExpiryLadder: UI_API_ROUTES.ReferenceDataOptionExpiryLadder,
  optionChainImport: UI_API_ROUTES.ReferenceDataOptionChainImport,
  optionChainSnapshot: UI_API_ROUTES.ReferenceDataOptionChainSnapshot,
  equityReference: UI_API_ROUTES.ReferenceDataEquityReference,
  equityByExchange: UI_API_ROUTES.ReferenceDataEquityByExchange,
  equityByIssuer: UI_API_ROUTES.ReferenceDataEquityByIssuer,
  futureReference: UI_API_ROUTES.ReferenceDataFutureReference,
  futuresByRoot: UI_API_ROUTES.ReferenceDataFuturesByRoot,
  futureExpiryLadder: UI_API_ROUTES.ReferenceDataFutureExpiryLadder,
  futureFrontMonth: UI_API_ROUTES.ReferenceDataFutureFrontMonth,
  fxSpotReference: UI_API_ROUTES.ReferenceDataFxSpotReference,
  fxSpotByPairCode: UI_API_ROUTES.ReferenceDataFxSpotByPairCode,
  fxSpotByCurrency: UI_API_ROUTES.ReferenceDataFxSpotByCurrency,
  swapReference: UI_API_ROUTES.ReferenceDataSwapReference,
  swapsByType: UI_API_ROUTES.ReferenceDataSwapsByType,
  swapsMaturingBefore: UI_API_ROUTES.ReferenceDataSwapsMaturingBefore,
  commodityReference: UI_API_ROUTES.ReferenceDataCommodityReference,
  commoditiesByType: UI_API_ROUTES.ReferenceDataCommoditiesByType,
  commoditiesByExchange: UI_API_ROUTES.ReferenceDataCommoditiesByExchange,
  cryptoReference: UI_API_ROUTES.ReferenceDataCryptoReference,
  cryptoByNetwork: UI_API_ROUTES.ReferenceDataCryptoByNetwork,
  cryptoByBaseCurrency: UI_API_ROUTES.ReferenceDataCryptoByBaseCurrency,
  depositReference: UI_API_ROUTES.ReferenceDataDepositReference,
  depositsByInstitution: UI_API_ROUTES.ReferenceDataDepositsByInstitution,
  depositsMaturingBefore: UI_API_ROUTES.ReferenceDataDepositsMaturingBefore,
  moneyMarketFundReference: UI_API_ROUTES.ReferenceDataMoneyMarketFundReference,
  moneyMarketFundsByFamily: UI_API_ROUTES.ReferenceDataMoneyMarketFundsByFamily,
  moneyMarketFundsBySweepEligibility: UI_API_ROUTES.ReferenceDataMoneyMarketFundsBySweepEligibility,
  certificateOfDepositReference: UI_API_ROUTES.ReferenceDataCertificateOfDepositReference,
  certificatesOfDepositByIssuer: UI_API_ROUTES.ReferenceDataCertificatesOfDepositByIssuer,
  certificatesOfDepositMaturingBefore: UI_API_ROUTES.ReferenceDataCertificatesOfDepositMaturingBefore,
  edgarIngest: UI_API_ROUTES.SecurityMasterEdgarIngest
} as const;

export type ReferenceDataEndpointFamily =
  | "Bonds"
  | "Options"
  | "Equities"
  | "Futures"
  | "FX spot"
  | "Swaps"
  | "Commodities"
  | "Crypto"
  | "Deposits"
  | "Money-market funds"
  | "Certificates of deposit"
  | "EDGAR";

export interface ReferenceDataWorkbenchEndpointSeed {
  securityId: string;
  displayName?: string | null;
  primaryIdentifierKind?: string | null;
  primaryIdentifierValue?: string | null;
  currency?: string | null;
  issuerName?: string | null;
  optionContractSymbol?: string | null;
  optionChainId?: string | null;
  optionExpiryDate?: string | null;
  underlyingSymbol?: string | null;
  exchangeCode?: string | null;
  rootSymbol?: string | null;
  fxPairCode?: string | null;
  swapType?: string | null;
  commodityType?: string | null;
  network?: string | null;
  baseCurrency?: string | null;
  institutionName?: string | null;
  fundFamily?: string | null;
  cik?: string | null;
  maturityFrom?: string | null;
  maturityTo?: string | null;
  beforeDate?: string | null;
}

export interface ReferenceDataEndpointDefinition {
  id: string;
  family: ReferenceDataEndpointFamily;
  label: string;
  method: "GET" | "POST";
  path: string;
  requestLabel: string;
  probe: boolean;
  mutation?: boolean;
}

export const RECONCILIATION_API_ENDPOINTS = {
  runs: UI_API_ROUTES.ReconciliationRuns,
  statementRuns: UI_API_ROUTES.ReconciliationStatementRuns,
  statementExceptions: UI_API_ROUTES.ReconciliationStatementExceptions,
  breakQueue: UI_API_ROUTES.ReconciliationBreakQueue,
  breakQueueTaxonomy: UI_API_ROUTES.ReconciliationCaseTaxonomy,
  calibrationSummary: UI_API_ROUTES.ReconciliationCalibrationSummary,
  openCases: UI_API_ROUTES.ReconciliationOpenCases,
  queueStatus: UI_API_ROUTES.ReconciliationQueueStatus
} as const;

export const STATEMENT_CONNECTOR_API_ENDPOINTS = {
  connectors: UI_API_ROUTES.ReconciliationStatementConnectors,
  mappingProfiles: UI_API_ROUTES.ReconciliationStatementMappingProfiles,
  mappingProfile: UI_API_ROUTES.ReconciliationStatementMappingProfileById,
  importAccounts: UI_API_ROUTES.ReconciliationStatementImportAccounts,
  importPreview: UI_API_ROUTES.ReconciliationStatementImportPreview,
  importCommit: UI_API_ROUTES.ReconciliationStatementImportCommit,
  fetchPreview: UI_API_ROUTES.ReconciliationStatementFetchPreview,
  fetchSchedules: UI_API_ROUTES.ReconciliationStatementFetchSchedules,
  fetchSchedule: UI_API_ROUTES.ReconciliationStatementFetchScheduleById,
  fetchScheduleRun: UI_API_ROUTES.ReconciliationStatementFetchScheduleRun,
  marginControl: UI_API_ROUTES.ReconciliationMarginControl,
  marginCertifications: UI_API_ROUTES.ReconciliationMarginCertifications,
  financingCosts: UI_API_ROUTES.ReconciliationFinancingCosts,
  marginStressRuns: UI_API_ROUTES.ReconciliationMarginStressRuns,
  marginStressCompare: UI_API_ROUTES.ReconciliationMarginStressCompare
} as const;

export function marginStressRunEndpoint(runId: string): string {
  return UI_API_ROUTES.ReconciliationMarginStressRunById.replace("{runId}", encodeURIComponent(runId));
}

export function marginStressRunVerifyEndpoint(runId: string): string {
  return UI_API_ROUTES.ReconciliationMarginStressRunVerify.replace("{runId}", encodeURIComponent(runId));
}

export function financingCostsEndpoint(options: { from?: string; to?: string; includeEvents?: boolean } = {}): string {
  return `${STATEMENT_CONNECTOR_API_ENDPOINTS.financingCosts}${queryString({ from: options.from, to: options.to, includeEvents: options.includeEvents })}`;
}

export const BACKFILL_API_ENDPOINTS = {
  checkpoints: UI_API_ROUTES.BackfillCheckpoints,
  checkpointsResumable: UI_API_ROUTES.BackfillCheckpointsResumable,
  checkpointsValidation: UI_API_ROUTES.BackfillCheckpointsValidation,
  executions: UI_API_ROUTES.BackfillExecutions,
  receipts: UI_API_ROUTES.BackfillReceipts,
  clone: UI_API_ROUTES.BackfillClone,
  progress: UI_API_ROUTES.BackfillProgress,
  run: UI_API_ROUTES.BackfillRun,
  runPreview: UI_API_ROUTES.BackfillRunPreview
} as const;

export function backfillExecutionReceiptEndpoint(executionId: string, revisionId: string): string {
  return UI_API_ROUTES.BackfillExecutionReceipt
    .replace("{executionId}", encodeURIComponent(executionId))
    .replace("{revisionId}", encodeURIComponent(revisionId));
}

export function backfillCloneEndpoint(receiptId: string): string {
  return BACKFILL_API_ENDPOINTS.clone.replace("{receiptId:guid}", encodeURIComponent(receiptId));
}

export const PROVIDER_API_ENDPOINTS = {
  configure: UI_API_ROUTES.ProviderConfigure,
  status: UI_API_ROUTES.ProviderStatus,
  catalog: UI_API_ROUTES.ProviderCatalog,
  rateLimits: UI_API_ROUTES.ProviderRateLimits,
  health: UI_API_ROUTES.ProviderHealth,
  connections: UI_API_ROUTES.ProviderConnections,
  readiness: UI_API_ROUTES.ProviderReadiness,
  capabilityMatrix: UI_API_ROUTES.ProviderCapabilityMatrix,
  instrumentAvailability: UI_API_ROUTES.ProviderInstrumentAvailability
} as const;

export const ACCOUNTING_SYSTEM_API_ENDPOINTS = {
  providers: UI_API_ROUTES.AccountingSystemProviders,
  productionReadiness: UI_API_ROUTES.AccountingSystemProductionReadiness,
  importPreview: UI_API_ROUTES.AccountingSystemImportPreview,
  importLatest: UI_API_ROUTES.AccountingSystemImportLatest,
  reconciliationLatest: UI_API_ROUTES.AccountingSystemReconciliationLatest,
  mappingProfiles: UI_API_ROUTES.AccountingSystemMappingProfiles,
  exportPackages: UI_API_ROUTES.AccountingSystemExportPackages,
  exportPackageManifest: UI_API_ROUTES.AccountingSystemExportPackageManifest,
  exportPackageCertification: UI_API_ROUTES.AccountingSystemExportPackageCertification,
  migrationRunArtifacts: UI_API_ROUTES.AccountingSystemMigrationRunArtifacts,
  migrationWorkerPlans: UI_API_ROUTES.AccountingSystemMigrationWorkerPlans,
  tenantAdministrationProfile: UI_API_ROUTES.AccountingSystemTenantAdministrationProfile,
  productionCertificationProfile: UI_API_ROUTES.AccountingSystemProductionCertificationProfile
} as const;

export const PLAID_API_ENDPOINTS = {
  institutionSearch: UI_API_ROUTES.PlaidInstitutionSearch,
  linkToken: UI_API_ROUTES.PlaidLinkToken,
  publicTokenExchange: UI_API_ROUTES.PlaidPublicTokenExchange
} as const;

export const PROVIDER_ROUTING_API_ENDPOINTS = {
  connections: UI_API_ROUTES.ProviderRoutingConnections,
  bindings: UI_API_ROUTES.ProviderRoutingBindings,
  trustSnapshots: UI_API_ROUTES.ProviderRoutingTrustSnapshots,
  preview: UI_API_ROUTES.ProviderRoutingPreview
} as const;

export const PROVIDER_INTEGRATION_API_ENDPOINTS = {
  templates: UI_API_ROUTES.WorkstationProviderIntegrationTemplates,
  template: UI_API_ROUTES.WorkstationProviderIntegrationTemplateById,
  openApiImport: UI_API_ROUTES.WorkstationProviderIntegrationOpenApiImport,
  setupSave: UI_API_ROUTES.WorkstationProviderIntegrationSetupSave,
  manifestReadiness: UI_API_ROUTES.WorkstationProviderIntegrationManifestReadiness,
  manualCsvDryRun: UI_API_ROUTES.WorkstationProviderIntegrationManualCsvDryRun,
  restDryRun: UI_API_ROUTES.WorkstationProviderIntegrationRestDryRun,
  activate: UI_API_ROUTES.WorkstationProviderIntegrationActivate,
  connectionMonitor: UI_API_ROUTES.WorkstationProviderIntegrationConnectionMonitor,
  connectionSyncRuns: UI_API_ROUTES.WorkstationProviderIntegrationConnectionSyncRuns,
  connectionSyncPlan: UI_API_ROUTES.WorkstationProviderIntegrationConnectionSyncPlan,
  connectionRunDueSync: UI_API_ROUTES.WorkstationProviderIntegrationConnectionRunDueSync,
  schemaDriftCheck: UI_API_ROUTES.WorkstationProviderIntegrationSchemaDriftCheck,
  stagingReview: UI_API_ROUTES.WorkstationProviderIntegrationStagingReview,
  identityResolution: UI_API_ROUTES.WorkstationProviderIntegrationIdentityResolution,
  promotionReadiness: UI_API_ROUTES.WorkstationProviderIntegrationPromotionReadiness,
  reconciliationHandoffHistory: UI_API_ROUTES.WorkstationProviderIntegrationReconciliationHandoffHistory,
  reconciliationHandoff: UI_API_ROUTES.WorkstationProviderIntegrationReconciliationHandoff,
  quarantineReview: UI_API_ROUTES.WorkstationProviderIntegrationQuarantineReview,
  quarantineResolve: UI_API_ROUTES.WorkstationProviderIntegrationQuarantineResolve,
  quarantineReplay: UI_API_ROUTES.WorkstationProviderIntegrationQuarantineReplay
} as const;

export const SYMBOL_API_ENDPOINTS = {
  symbols: UI_API_ROUTES.Symbols,
  registry: UI_API_ROUTES.CanonicalSymbolRegistry,
  statistics: UI_API_ROUTES.SymbolsStatistics,
  search: UI_API_ROUTES.SymbolsSearch,
  add: UI_API_ROUTES.SymbolsAdd,
  bulkAdd: UI_API_ROUTES.SymbolsBulkAdd
} as const;

/** Direct-lending read surface. Servicing commands are in api/loan-servicing.api.ts. */
export const DIRECT_LENDING_API_ENDPOINTS = {
  portfolioSummary: UI_API_ROUTES.DirectLendingPortfolioSummary,
  obligations: UI_API_ROUTES.DirectLendingObligations,
  obligationAgenda: UI_API_ROUTES.DirectLendingObligationAgenda
} as const;

export function directLendingPortfolioSummaryEndpoint(): string {
  return DIRECT_LENDING_API_ENDPOINTS.portfolioSummary;
}

/** Read-only obligation view for one loan; `asOf` is a bare `YYYY-MM-DD` date. */
export function directLendingObligationsEndpoint(loanId: string, query: { asOf?: string | null; horizonDays?: number | null } = {}): string {
  const params = new URLSearchParams();
  if (query.asOf) params.set("asOf", query.asOf);
  if (query.horizonDays !== undefined && query.horizonDays !== null) params.set("horizonDays", String(query.horizonDays));
  const route = DIRECT_LENDING_API_ENDPOINTS.obligations.replace("{loanId:guid}", encodeURIComponent(loanId));
  const search = params.toString();
  return search ? `${route}?${search}` : route;
}

/** Read-only debt-service agenda across the loan book; `asOf` is a bare `YYYY-MM-DD` date. */
export function directLendingObligationAgendaEndpoint(query: { asOf?: string | null; horizonDays?: number | null; dueSoonDays?: number | null } = {}): string {
  const params = new URLSearchParams();
  if (query.asOf) params.set("asOf", query.asOf);
  if (query.horizonDays !== undefined && query.horizonDays !== null) params.set("horizonDays", String(query.horizonDays));
  if (query.dueSoonDays !== undefined && query.dueSoonDays !== null) params.set("dueSoonDays", String(query.dueSoonDays));
  const search = params.toString();
  return search ? `${DIRECT_LENDING_API_ENDPOINTS.obligationAgenda}?${search}` : DIRECT_LENDING_API_ENDPOINTS.obligationAgenda;
}

export const QUALITY_API_ENDPOINTS = {
  dashboard: UI_API_ROUTES.QualityDashboard,
  gaps: UI_API_ROUTES.QualityGaps,
  anomalies: UI_API_ROUTES.QualityAnomalies,
  anomaliesStale: UI_API_ROUTES.QualityAnomaliesStale,
  anomaliesUnacknowledged: UI_API_ROUTES.QualityAnomaliesUnacknowledged,
  completeness: UI_API_ROUTES.QualityCompleteness,
  completenessLow: UI_API_ROUTES.QualityCompletenessLow,
  completenessSummary: UI_API_ROUTES.QualityCompletenessSummary,
  drops: UI_API_ROUTES.QualityDrops,
  errorsTopSymbols: UI_API_ROUTES.QualityErrorsTopSymbols,
  health: UI_API_ROUTES.QualityHealth,
  healthUnhealthy: UI_API_ROUTES.QualityHealthUnhealthy,
  latencyHigh: UI_API_ROUTES.QualityLatencyHigh,
  latencyStatistics: UI_API_ROUTES.QualityLatencyStatistics
} as const;

export const MARKET_DATA_API_ENDPOINTS = {
  quotes: "/api/data/quotes",
  trades: "/api/data/trades",
  orderbook: "/api/data/orderbook",
  quotesSnapshot: UI_API_ROUTES.DataQuotesSnapshot,
  historical: UI_API_ROUTES.HistoricalData
} as const;

export const QUANT_API_ENDPOINTS = {
  templates: UI_API_ROUTES.QuantTemplates,
  parameters: UI_API_ROUTES.QuantParameters,
  run: UI_API_ROUTES.QuantRun
} as const;

export const COVERED_CALL_API_ENDPOINTS = {
  runs: UI_API_ROUTES.CoveredCallRuns,
  chainPreview: UI_API_ROUTES.CoveredCallChainPreview,
  runStatus: coveredCallRunStatusEndpoint,
  runResult: coveredCallRunResultEndpoint,
  runCancel: coveredCallRunCancelEndpoint
} as const;

export const CONFIG_API_ENDPOINTS = {
  config: UI_API_ROUTES.Config
} as const;

export const ADMIN_OPERATIONS_API_ENDPOINTS = {
  maintenanceSchedule: UI_API_ROUTES.AdminMaintenanceSchedule,
  maintenanceRun: UI_API_ROUTES.AdminMaintenanceRun,
  maintenanceRunById: UI_API_ROUTES.AdminMaintenanceRunById,
  maintenanceHistory: UI_API_ROUTES.AdminMaintenanceHistory,
  storageTiers: UI_API_ROUTES.AdminStorageTiers,
  storageMigrate: UI_API_ROUTES.AdminStorageMigrate,
  storageUsage: UI_API_ROUTES.AdminStorageUsage,
  retention: UI_API_ROUTES.AdminRetention,
  retentionDelete: UI_API_ROUTES.AdminRetentionDelete,
  retentionApply: UI_API_ROUTES.AdminRetentionApply,
  cleanupPreview: UI_API_ROUTES.AdminCleanupPreview,
  cleanupExecute: UI_API_ROUTES.AdminCleanupExecute,
  storagePermissions: UI_API_ROUTES.AdminStoragePermissions,
  selftest: UI_API_ROUTES.AdminSelftest,
  errorCodes: UI_API_ROUTES.AdminErrorCodes,
  showConfig: UI_API_ROUTES.AdminShowConfig,
  quickCheck: UI_API_ROUTES.AdminQuickCheck
} as const;

export const MAINTENANCE_API_ENDPOINTS = {
  schedules: UI_API_ROUTES.MaintenanceSchedules,
  schedule: UI_API_ROUTES.MaintenanceSchedulesById,
  scheduleDelete: UI_API_ROUTES.MaintenanceSchedulesDelete,
  scheduleEnable: UI_API_ROUTES.MaintenanceSchedulesEnable,
  scheduleDisable: UI_API_ROUTES.MaintenanceSchedulesDisable,
  scheduleRun: UI_API_ROUTES.MaintenanceSchedulesRun,
  scheduleHistory: UI_API_ROUTES.MaintenanceSchedulesHistory,
  scheduleSummary: "/api/maintenance/schedules/summary",
  status: "/api/maintenance/status",
  statistics: "/api/maintenance/statistics",
  taskTypes: "/api/maintenance/task-types",
  executions: "/api/maintenance/executions",
  failedExecutions: "/api/maintenance/executions/failed",
  execute: "/api/maintenance/execute",
  executionCancel: "/api/maintenance/executions/{executionId}/cancel"
} as const;

export function maintenanceExecutionsEndpoint(limit?: number): string {
  return `${MAINTENANCE_API_ENDPOINTS.executions}${queryString({ limit })}`;
}

export function maintenanceFailedExecutionsEndpoint(limit?: number): string {
  return `${MAINTENANCE_API_ENDPOINTS.failedExecutions}${queryString({ limit })}`;
}

export function maintenanceStatisticsEndpoint(hours?: number): string {
  return `${MAINTENANCE_API_ENDPOINTS.statistics}${queryString({ hours })}`;
}

export function maintenanceExecutionCancelEndpoint(executionId: string): string {
  return routeWithParam(MAINTENANCE_API_ENDPOINTS.executionCancel, "executionId", executionId);
}

export const DIAGNOSTICS_API_ENDPOINTS = {
  quickCheck: UI_API_ROUTES.DiagnosticsQuickCheck,
  showConfig: UI_API_ROUTES.DiagnosticsShowConfig,
  errorCodes: UI_API_ROUTES.DiagnosticsErrorCodes,
  selftest: UI_API_ROUTES.DiagnosticsSelftest,
  storage: UI_API_ROUTES.DiagnosticsStorage,
  bundle: UI_API_ROUTES.DiagnosticsBundle,
  bundles: UI_API_ROUTES.DiagnosticsBundles,
  bundleDownload: UI_API_ROUTES.DiagnosticsBundleDownload,
  metrics: UI_API_ROUTES.DiagnosticsMetrics,
  validate: UI_API_ROUTES.DiagnosticsValidate,
  validateCredentials: UI_API_ROUTES.DiagnosticsValidateCredentials,
  testConnectivity: UI_API_ROUTES.DiagnosticsTestConnectivity,
  validateConfig: UI_API_ROUTES.DiagnosticsValidateConfig,
  coordination: UI_API_ROUTES.DiagnosticsCoordination
} as const;

export function diagnosticsBundleDownloadEndpoint(bundleId: string): string {
  return routeWithParam(DIAGNOSTICS_API_ENDPOINTS.bundleDownload, "bundleId", bundleId);
}

export const PACKAGING_API_ENDPOINTS = {
  create: "/api/packaging/create",
  import: "/api/packaging/import",
  validate: "/api/packaging/validate",
  contents: "/api/packaging/contents",
  list: "/api/packaging/list",
  delete: "/api/packaging/{fileName}",
  download: "/api/packaging/download/{fileName}"
} as const;

export type BrokerageConnectionProvider = "alpaca" | "robinhood";

export function brokerageConnectionEndpoint(provider: BrokerageConnectionProvider): string {
  return `${BROKERAGE_CONNECTION_API_ENDPOINTS.base}/${pathSegment(provider, "provider")}`;
}

export function brokerageConnectionStatusEndpoint(provider: BrokerageConnectionProvider): string {
  return `${brokerageConnectionEndpoint(provider)}/status`;
}

export function brokerageConnectionConnectEndpoint(provider: BrokerageConnectionProvider): string {
  return `${brokerageConnectionEndpoint(provider)}/connect`;
}

export function adminMaintenanceRunEndpoint(runId: string): string {
  return routeWithParam(ADMIN_OPERATIONS_API_ENDPOINTS.maintenanceRunById, "runId", runId);
}

export function adminMaintenanceHistoryEndpoint(limit?: number): string {
  return `${ADMIN_OPERATIONS_API_ENDPOINTS.maintenanceHistory}${queryString({ limit })}`;
}

export function adminStorageMigrateEndpoint(targetTier: string): string {
  return routeWithParam(ADMIN_OPERATIONS_API_ENDPOINTS.storageMigrate, "targetTier", targetTier);
}

export function adminRetentionDeleteEndpoint(policyId: string): string {
  return routeWithParam(ADMIN_OPERATIONS_API_ENDPOINTS.retentionDelete, "policyId", policyId);
}

export function maintenanceScheduleEndpoint(scheduleId: string): string {
  return routeWithParam(MAINTENANCE_API_ENDPOINTS.schedule, "id", scheduleId);
}

export function maintenanceScheduleDeleteEndpoint(scheduleId: string): string {
  return routeWithParam(MAINTENANCE_API_ENDPOINTS.scheduleDelete, "id", scheduleId);
}

export function maintenanceScheduleEnableEndpoint(scheduleId: string): string {
  return routeWithParam(MAINTENANCE_API_ENDPOINTS.scheduleEnable, "id", scheduleId);
}

export function maintenanceScheduleDisableEndpoint(scheduleId: string): string {
  return routeWithParam(MAINTENANCE_API_ENDPOINTS.scheduleDisable, "id", scheduleId);
}

export function maintenanceScheduleRunEndpoint(scheduleId: string): string {
  return routeWithParam(MAINTENANCE_API_ENDPOINTS.scheduleRun, "id", scheduleId);
}

export function maintenanceScheduleHistoryEndpoint(scheduleId: string, limit?: number): string {
  return `${routeWithParam(MAINTENANCE_API_ENDPOINTS.scheduleHistory, "id", scheduleId)}${queryString({ limit })}`;
}

export function packagingContentsEndpoint(packagePath: string): string {
  return `${PACKAGING_API_ENDPOINTS.contents}${queryString({ path: packagePath })}`;
}

export function packagingListEndpoint(directory?: string | null): string {
  return `${PACKAGING_API_ENDPOINTS.list}${queryString({ directory })}`;
}

export function packagingDeleteEndpoint(fileName: string, directory?: string | null): string {
  return `${routeWithParam(PACKAGING_API_ENDPOINTS.delete, "fileName", fileName)}${queryString({ directory })}`;
}

export function packagingDownloadEndpoint(fileName: string, directory?: string | null): string {
  return `${routeWithParam(PACKAGING_API_ENDPOINTS.download, "fileName", fileName)}${queryString({ directory })}`;
}

export function providerCredentialEndpoint(providerId: string): string {
  return routeWithParam(UI_API_ROUTES.ProviderCredentialMutation, "providerId", providerId);
}

export function providerVerifyEndpoint(providerId: string): string {
  return routeWithParam(UI_API_ROUTES.ProviderCredentialVerify, "providerId", providerId);
}

export function workstationProviderIntegrationTemplateEndpoint(manifestId: string): string {
  return routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.template, "manifestId", manifestId);
}

export function workstationProviderIntegrationReadinessEndpoint(
  manifestId: string,
  connectionId?: string | null
): string {
  return `${routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.manifestReadiness, "manifestId", manifestId)}${queryString({ connectionId })}`;
}

export function workstationProviderIntegrationConnectionMonitorEndpoint(
  connectionId: string,
  recentRunLimit?: number
): string {
  return `${routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.connectionMonitor, "connectionId", connectionId)}${queryString({ recentRunLimit })}`;
}

export function workstationProviderIntegrationConnectionSyncRunsEndpoint(
  connectionId: string,
  recentRunLimit?: number
): string {
  return `${routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.connectionSyncRuns, "connectionId", connectionId)}${queryString({ recentRunLimit })}`;
}

export function workstationProviderIntegrationConnectionSyncPlanEndpoint(
  connectionId: string,
  evaluatedAt?: string | null
): string {
  return `${routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.connectionSyncPlan, "connectionId", connectionId)}${queryString({ evaluatedAt })}`;
}

export function workstationProviderIntegrationConnectionRunDueSyncEndpoint(connectionId: string): string {
  return routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.connectionRunDueSync, "connectionId", connectionId);
}

export function workstationProviderIntegrationStagingReviewEndpoint(
  connectionId: string,
  recentRunLimit?: number
): string {
  return `${routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.stagingReview, "connectionId", connectionId)}${queryString({ recentRunLimit })}`;
}

export function workstationProviderIntegrationIdentityResolutionEndpoint(
  connectionId: string,
  recentRunLimit?: number
): string {
  return `${routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.identityResolution, "connectionId", connectionId)}${queryString({ recentRunLimit })}`;
}

export function workstationProviderIntegrationPromotionReadinessEndpoint(
  connectionId: string,
  recentRunLimit?: number
): string {
  return `${routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.promotionReadiness, "connectionId", connectionId)}${queryString({ recentRunLimit })}`;
}

export function workstationProviderIntegrationReconciliationHandoffHistoryEndpoint(connectionId: string): string {
  return routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.reconciliationHandoffHistory, "connectionId", connectionId);
}

export function workstationProviderIntegrationQuarantineReviewEndpoint(
  connectionId: string,
  recentRunLimit?: number
): string {
  return `${routeWithParam(PROVIDER_INTEGRATION_API_ENDPOINTS.quarantineReview, "connectionId", connectionId)}${queryString({ recentRunLimit })}`;
}

export function workstationTradingEndpoint(fundAccountId?: string): string {
  return fundAccountId
    ? `${WORKSTATION_API_ENDPOINTS.trading}${queryString({ fundAccountId })}`
    : WORKSTATION_API_ENDPOINTS.trading;
}

export function workstationTradingReadinessEndpoint(fundAccountId?: string): string {
  return fundAccountId
    ? `${WORKSTATION_API_ENDPOINTS.tradingReadiness}${queryString({ fundAccountId })}`
    : WORKSTATION_API_ENDPOINTS.tradingReadiness;
}

export function workstationOperatorInboxEndpoint(fundAccountId?: string): string {
  return fundAccountId
    ? `${WORKSTATION_API_ENDPOINTS.operatorInbox}${queryString({ fundAccountId })}`
    : WORKSTATION_API_ENDPOINTS.operatorInbox;
}

export function riskRuleEndpoint(ruleName: string): string {
  return `${RISK_API_ENDPOINTS.rules}/${pathSegment(ruleName, "ruleName")}`;
}

export function riskRuleStatusEndpoint(ruleName: string): string {
  return `${riskRuleEndpoint(ruleName)}/status`;
}

export function riskRuleConfigEndpoint(ruleName: string): string {
  return `${riskRuleEndpoint(ruleName)}/config`;
}

export function workstationWorkflowSummaryEndpoint(options: {
  hasOperatingContext?: boolean;
  operatingContext?: string;
  fundProfileId?: string;
  fundAccountId?: string;
  fundDisplayName?: string;
} = {}): string {
  return `${WORKSTATION_API_ENDPOINTS.workflowSummary}${queryString(options)}`;
}

export function workstationWorkflowPresetEndpoint(presetId?: string): string {
  return presetId
    ? `${WORKSTATION_API_ENDPOINTS.workflowPresets}/${pathSegment(presetId, "presetId")}`
    : WORKSTATION_API_ENDPOINTS.workflowPresets;
}

export function workstationWorkflowPresetPinEndpoint(presetId: string): string {
  return `${workstationWorkflowPresetEndpoint(presetId)}/pin`;
}

export function workstationWorkflowPresetUsedEndpoint(presetId: string): string {
  return `${workstationWorkflowPresetEndpoint(presetId)}/used`;
}

export function workstationExtensibilityTenantTemplateEndpoint(tenantTemplateId: string): string {
  return routeWithParam(WORKSTATION_API_ENDPOINTS.extensibilityTenantTemplate, "tenantTemplateId", tenantTemplateId);
}

export function workstationExtensibilityTenantTemplateActivateEndpoint(tenantTemplateId: string): string {
  return routeWithParam(
    WORKSTATION_API_ENDPOINTS.extensibilityTenantTemplateActivate,
    "tenantTemplateId",
    tenantTemplateId
  );
}

export function workstationExtensibilityTenantTemplateActivationsEndpoint(tenantTemplateId: string): string {
  return routeWithParam(
    WORKSTATION_API_ENDPOINTS.extensibilityTenantTemplateActivations,
    "tenantTemplateId",
    tenantTemplateId
  );
}

export function workstationExtensibilityTenantTemplateReadinessEndpoint(tenantTemplateId: string): string {
  return routeWithParam(
    WORKSTATION_API_ENDPOINTS.extensibilityTenantTemplateReadiness,
    "tenantTemplateId",
    tenantTemplateId
  );
}

export function workstationOperationsContinuityEndpoint(options: {
  fundAccountId?: string;
  ledgerBookId?: string;
  periodId?: string;
  status?: string;
} = {}): string {
  return `${WORKSTATION_API_ENDPOINTS.operationsContinuity}${queryString(options)}`;
}

export function reportingTemplateSubmitEndpoint(templateName: string, version: number): string {
  return reportingTemplateLifecycleEndpoint(templateName, version, "submit");
}

export function reportingTemplateApproveEndpoint(templateName: string, version: number): string {
  return reportingTemplateLifecycleEndpoint(templateName, version, "approve");
}

export function reportingTemplateRejectEndpoint(templateName: string, version: number): string {
  return reportingTemplateLifecycleEndpoint(templateName, version, "reject");
}

export function workstationOperationsContinuityDetailEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityById, "workflowId", workflowId);
}

export function workstationOperationsContinuityApprovalApproveEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityApprovalApprove, "workflowId", workflowId);
}

export function workstationOperationsContinuityApprovalRejectEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityApprovalReject, "workflowId", workflowId);
}

export function workstationOperationsContinuityCloseEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityClose, "workflowId", workflowId);
}

export function workstationOperationsContinuityReopenEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityReopen, "workflowId", workflowId);
}

export function workstationOperationsContinuityTimelineEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityTimeline, "workflowId", workflowId);
}

export function workstationOperationsContinuityBreaksEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityBreaks, "workflowId", workflowId);
}

export function workstationOperationsContinuityChecklistEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityChecklist, "workflowId", workflowId);
}

export function workstationOperationsContinuityCloseReadinessEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityCloseReadiness, "workflowId", workflowId);
}

export function workstationOperationsContinuityBrokerImportEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityBrokerImport, "workflowId", workflowId);
}

export function workstationOperationsContinuityBrokerNormalizeEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityBrokerNormalize, "workflowId", workflowId);
}

export function workstationOperationsContinuityPostureRefreshEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityPostureRefresh, "workflowId", workflowId);
}

export function workstationOperationsContinuitySecurityMasterResolveEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuitySecurityMasterResolve, "workflowId", workflowId);
}

export function workstationOperationsContinuitySecurityMasterOverrideApproveEndpoint(
  workflowId: string,
  overrideId: string
): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.OperationsContinuitySecurityMasterOverrideApprove, "workflowId", workflowId),
    "overrideId",
    overrideId
  );
}

export function workstationOperationsContinuityLedgerDraftEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityLedgerDraft, "workflowId", workflowId);
}

export function workstationOperationsContinuityLedgerValidateEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityLedgerValidate, "workflowId", workflowId);
}

export function workstationOperationsContinuityLedgerPostEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityLedgerPost, "workflowId", workflowId);
}

export function workstationOperationsContinuityReconciliationRunEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityReconciliationRun, "workflowId", workflowId);
}

export function workstationOperationsContinuityApprovalSubmitEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityApprovalSubmit, "workflowId", workflowId);
}

export function workstationOperationsContinuityChecklistAcknowledgeEndpoint(workflowId: string, taskId: string): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.OperationsContinuityChecklistAcknowledge, "workflowId", workflowId),
    "taskId",
    taskId
  );
}

export function workstationOperationsContinuityBreakAssignEndpoint(workflowId: string, breakId: string): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.OperationsContinuityReconciliationBreakAssign, "workflowId", workflowId),
    "breakId",
    breakId
  );
}

export function workstationOperationsContinuityBreakResolveEndpoint(workflowId: string, breakId: string): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.OperationsContinuityReconciliationBreakResolve, "workflowId", workflowId),
    "breakId",
    breakId
  );
}

export function workstationOperationsContinuityLedgerPreviewEndpoint(workflowId: string): string {
  return routeWithParam(UI_API_ROUTES.OperationsContinuityLedgerPreview, "workflowId", workflowId);
}

export function workstationOperationsContinuityCloseCalendarEndpoint(options: {
  fundAccountId?: string;
  periodId?: string;
} = {}): string {
  return `${WORKSTATION_API_ENDPOINTS.operationsContinuityCloseCalendar}${queryString(options)}`;
}

export function workstationFinancialOperationsCommandCenterEndpoint(options: {
  fundProfileId?: string;
  ledgerBookId?: string;
  fundAccountId?: string;
  periodId?: string;
  entityId?: string;
} = {}): string {
  return `${WORKSTATION_API_ENDPOINTS.financialOperationsCommandCenter}${queryString(options)}`;
}

export function workstationOperationsPrivateCapitalCloseCockpitEndpoint(options: {
  fundProfileId?: string;
  ledgerBookId?: string;
  fundAccountId?: string;
  periodId?: string;
  entityId?: string;
} = {}): string {
  return `${WORKSTATION_API_ENDPOINTS.operationsPrivateCapitalCloseCockpit}${queryString(options)}`;
}

function ledgerDimensionQueryParams(options: LedgerDimensionQueryOptions): Record<string, string | undefined> {
  const params: Record<string, string | undefined> = {
    fundId: options.fundId,
    entityId: options.entityId,
    sleeveId: options.sleeveId,
    strategyId: options.strategyId,
    portfolioId: options.portfolioId,
    accountId: options.accountId,
    investorId: options.investorId,
    capitalAccountId: options.capitalAccountId,
    instrumentId: options.instrumentId,
    taxLotId: options.taxLotId,
    costCenterId: options.costCenterId,
    counterpartyId: options.counterpartyId
  };

  for (const [key, value] of Object.entries(options.externalGlDimensions ?? {}).sort(([left], [right]) =>
    left.localeCompare(right)
  )) {
    if (key.trim()) {
      params[`externalGl.${key.trim()}`] = value ?? undefined;
    }
  }

  return params;
}

export function workstationRunLedgerEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsLedger, "runId", runId);
}

export function workstationRunLedgerExportEndpoint(runId: string, format: string = "Csv", asOf?: string): string {
  return `${routeWithParam(UI_API_ROUTES.RunsLedgerExport, "runId", runId)}${queryString({ format, asOf })}`;
}

export function workstationRunLedgerJournalEndpoint(runId: string, options: LedgerJournalQueryOptions = {}): string {
  return `${workstationRunLedgerEndpoint(runId)}/journal${queryString({
    from: options.from,
    to: options.to,
    asOf: options.asOf,
    ...ledgerDimensionQueryParams(options)
  })}`;
}

export function workstationRunContinuityEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsContinuity, "runId", runId);
}

export function workstationRunReviewPacketEndpoint(runId: string, fundAccountId?: string): string {
  return `${routeWithParam(UI_API_ROUTES.RunsReviewPacket, "runId", runId)}${queryString({ fundAccountId })}`;
}

export function workstationRunStrategyVersionDiffEndpoint(runId: string, againstRunId?: string | null): string {
  return `${routeWithParam(UI_API_ROUTES.RunsStrategyVersionDiff, "runId", runId)}${queryString({ againstRunId: againstRunId ?? undefined })}`;
}

export function workstationRunReconciliationEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsReconciliation, "runId", runId);
}

export function workstationRunReconciliationHistoryEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsReconciliationHistory, "runId", runId);
}

export function workstationRunHistoryEndpoint(options: { mode?: string; status?: string; limit?: number; strategyId?: string } = {}): string {
  return `${WORKSTATION_API_ENDPOINTS.runHistory}${queryString(options)}`;
}

export function workstationRunTimelineEndpoint(
  options: { mode?: string; status?: string; strategyId?: string; limit?: number } = {}
): string {
  return `${WORKSTATION_API_ENDPOINTS.runTimeline}${queryString(options)}`;
}

export function workstationRunSweepsEndpoint(limit?: number): string {
  return `${WORKSTATION_API_ENDPOINTS.runSweeps}${queryString({ limit })}`;
}

export function workstationEvidenceSubjectBaseEndpoint(subjectKind: string, subjectId: string): string {
  return `${WORKSTATION_API_ENDPOINTS.evidenceSubjects}/${pathSegment(subjectKind, "subjectKind")}/${pathSegment(subjectId, "subjectId")}`;
}

export function workstationEvidencePacketEndpoint(subjectKind: string, subjectId: string): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.WorkstationEvidenceSubjectPacket, "subjectKind", subjectKind),
    "subjectId",
    subjectId
  );
}

export function workstationEvidenceGraphEndpoint(subjectKind: string, subjectId: string): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.WorkstationEvidenceSubjectGraph, "subjectKind", subjectKind),
    "subjectId",
    subjectId
  );
}

export function workstationEvidenceValidateEndpoint(subjectKind: string, subjectId: string): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.WorkstationEvidenceSubjectValidate, "subjectKind", subjectKind),
    "subjectId",
    subjectId
  );
}

export function workstationEvidenceExportManifestEndpoint(subjectKind: string, subjectId: string): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.WorkstationEvidenceSubjectExportManifest, "subjectKind", subjectKind),
    "subjectId",
    subjectId
  );
}

export function coveredCallRunsEndpoint(limit?: number): string {
  return `${COVERED_CALL_API_ENDPOINTS.runs}${queryString({ limit })}`;
}

export function coveredCallRunEndpoint(runId: string): string {
  return `${COVERED_CALL_API_ENDPOINTS.runs}/${pathSegment(runId, "runId")}`;
}

export function coveredCallRunStatusEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.CoveredCallRunStatus, "runId", runId);
}

export function coveredCallRunResultEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.CoveredCallRunResult, "runId", runId);
}

export function coveredCallRunCancelEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.CoveredCallRunCancel, "runId", runId);
}

export function promotionEvaluateEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.PromotionEvaluate, "runId", runId);
}

export function promotionWalkForwardReportsEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.PromotionWalkForwardReports, "runId", runId);
}

export function promotionWalkForwardEvidenceEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.PromotionWalkForwardEvidence, "runId", runId);
}

export function promotionLiveAuthorizationRevokeEndpoint(authorizationId: string): string {
  return routeWithParam(UI_API_ROUTES.PromotionLiveAuthorizationRevoke, "id", authorizationId);
}

export function executionOrderCancelEndpoint(orderId: string): string {
  return routeWithParam(UI_API_ROUTES.ExecutionOrderCancel, "orderId", orderId);
}

export function executionPositionCloseEndpoint(): string {
  return EXECUTION_API_ENDPOINTS.positionsActionClose;
}

export function executionSessionEndpoint(sessionId: string): string {
  return routeWithParam(UI_API_ROUTES.ExecutionSessionById, "sessionId", sessionId);
}

export function executionSessionCloseEndpoint(sessionId: string): string {
  return routeWithParam(UI_API_ROUTES.ExecutionSessionClose, "sessionId", sessionId);
}

export function executionSessionReplayEndpoint(sessionId: string): string {
  return routeWithParam(UI_API_ROUTES.ExecutionSessionReplay, "sessionId", sessionId);
}

export function executionSessionTcaEndpoint(sessionId: string): string {
  return routeWithParam(UI_API_ROUTES.ExecutionSessionTca, "sessionId", sessionId);
}

export function executionAuditEndpoint(take = 20): string {
  return `${EXECUTION_API_ENDPOINTS.audit}${queryString({ take })}`;
}

export function executionAuditSearchEndpoint(
  query: Record<string, string | number | undefined> = {}
): string {
  return `${EXECUTION_API_ENDPOINTS.audit}/search${queryString(query)}`;
}

export function executionCancelIncidentsEndpoint(fundAccountId: string): string {
  return `${EXECUTION_API_ENDPOINTS.cancelIncidents}${queryString({ fundAccountId })}`;
}

export function executionCancelIncidentEndpoint(incidentId: string, fundAccountId: string): string {
  return `${EXECUTION_API_ENDPOINTS.cancelIncidents}/${encodeURIComponent(incidentId)}${queryString({ fundAccountId })}`;
}

export function executionManualOverrideClearEndpoint(overrideId: string): string {
  return routeWithParam(UI_API_ROUTES.ExecutionControlsManualOverrideClear, "overrideId", overrideId);
}

export function executionSymbolPositionLimitEndpoint(symbol: string): string {
  return routeWithParam(UI_API_ROUTES.ExecutionControlsSymbolPositionLimit, "symbol", symbol);
}

export function replayFilesEndpoint(symbol?: string): string {
  return `${REPLAY_API_ENDPOINTS.files}${queryString({ symbol })}`;
}

export function portfolioHouseholdEndpoint(provider = "alpaca", fundAccountId?: string | null): string {
  return `${PORTFOLIO_API_ENDPOINTS.household}${queryString({ provider, fundAccountId })}`;
}

export function portfolioSymbolExposureEndpoint(symbol: string): string {
  return `${PORTFOLIO_API_ENDPOINTS.exposure.replace(/\/exposure$/, "/symbols")}/${pathSegment(symbol, "symbol")}/exposure`;
}

export function portfolioCashLadderEndpoint(options: {
  scenario?: string;
  horizonDays?: number;
  minimumCash?: number;
  bucketDays?: number;
  fundAccountId?: string;
} = {}): string {
  return `${PORTFOLIO_API_ENDPOINTS.cashLadder}${queryString({
    scenario: options.scenario,
    horizonDays: options.horizonDays,
    minimumCash: options.minimumCash,
    bucketDays: options.bucketDays,
    fundAccountId: options.fundAccountId
  })}`;
}

export function exportPreviewEndpoint(profile?: string): string {
  return `${EXPORT_API_ENDPOINTS.preview}${queryString({ profile })}`;
}

export function reportPackEvidenceBundleEndpoint(reportId?: string): string {
  return reportId
    ? routeWithParam(UI_API_ROUTES.FundReportPackEvidenceBundle, "reportId", reportId)
    : EXPORT_API_ENDPOINTS.reportPackEvidenceBundle;
}

export function reportingRunAuditTrailEndpoint(runId: string): string {
  return routeWithParam(FUND_STRUCTURE_API_ENDPOINTS.reportingRunAuditTrail, "runId", runId);
}

export function reportingRunReportWriterGridEndpoint(
  runId: string,
  gridId: string,
  format?: "json" | "csv" | "pdf" | "xls" | "xlsx"
): string {
  const route = routeWithParam(
    routeWithParam(FUND_STRUCTURE_API_ENDPOINTS.reportingRunReportWriterGrid, "runId", runId),
    "gridId",
    gridId
  );
  return format && format !== "json" ? `${route}${queryString({ format })}` : route;
}

export function reportingStarterKitProvisionEndpoint(kitId: string): string {
  return routeWithParam(FUND_STRUCTURE_API_ENDPOINTS.reportingStarterKitProvision, "kitId", kitId);
}

export function strategyEndpoint(strategyId: string): string {
  return `${STRATEGY_API_ENDPOINTS.base}/${pathSegment(strategyId, "strategyId")}`;
}

export function strategyActionEndpoint(strategyId: string, action: "pause" | "stop"): string {
  return `${strategyEndpoint(strategyId)}/${action}`;
}

export function strategyRunsEndpoint(strategyId: string, type?: "backtest" | "paper" | "live"): string {
  return `${strategyEndpoint(strategyId)}/runs${queryString({ type })}`;
}

export function strategyDesignerDraftEndpoint(documentId?: string): string {
  return documentId
    ? `${STRATEGY_DESIGNER_API_ENDPOINTS.drafts}/${pathSegment(documentId, "documentId")}`
    : STRATEGY_DESIGNER_API_ENDPOINTS.drafts;
}

export function replaySessionActionEndpoint(
  sessionId: string,
  action: "pause" | "resume" | "stop" | "seek" | "speed" | "status"
): string {
  return `/api/replay/${pathSegment(sessionId, "sessionId")}/${action}`;
}

export function workstationRunCompareEndpoint(): string {
  return UI_API_ROUTES.RunsCompare;
}

export function workstationRunDiffEndpoint(): string {
  return UI_API_ROUTES.RunsDiff;
}

export function workstationRunAttributionEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsAttribution, "runId", runId);
}

export function workstationRunFillsEndpoint(runId: string, symbol?: string): string {
  return `${routeWithParam(UI_API_ROUTES.RunsFills, "runId", runId)}${queryString({ symbol })}`;
}

export function workstationRunEquityCurveEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsEquityCurve, "runId", runId);
}

export function portfolioRunCashFlowsEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioCashFlows, "runId", runId);
}

export function workstationRunLedgerTrialBalanceEndpoint(
  runId: string,
  accountTypeOrOptions?: string | LedgerTrialBalanceQueryOptions
): string {
  const options =
    typeof accountTypeOrOptions === "string" ? { accountType: accountTypeOrOptions } : accountTypeOrOptions ?? {};
  return `${routeWithParam(UI_API_ROUTES.RunsLedgerTrialBalance, "runId", runId)}${queryString({
    accountType: options.accountType,
    asOf: options.asOf,
    ...ledgerDimensionQueryParams(options)
  })}`;
}

export function workstationSecurityMasterSearchEndpoint(options: {
  query?: string;
  take?: number;
  activeOnly?: boolean;
  assetClass?: string;
  skip?: number;
} = {}): string {
  return `${SECURITY_MASTER_API_ENDPOINTS.workstationSecurities}${queryString(options)}`;
}

export function workstationSecurityMasterEntryEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.WorkstationSecurityMasterById, "securityId", securityId);
}

export function workstationAssetOperationsEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.WorkstationAssetOperations, "securityId", securityId);
}

/** Exact-security economic terms, preserving source numeric tokens and schema state. */
export function securityInstrumentTermsEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.SecurityMasterInstrumentTerms, "securityId", securityId);
}

/**
 * One explorer-side filter to send with an explorer request, so the explorer answers for the same
 * subject the screen is showing. The ledger explorer reads `run`; without it it answers for
 * whichever run is newest, whatever run the panels beside it are reading.
 */
export interface ExplorerFilterSelection {
  filterId: string;
  value: string;
}

export function workstationFinancialRecordExplorerEndpoint(
  explorerId: string,
  filters: readonly ExplorerFilterSelection[] = []
): string {
  const base = routeWithParam(WORKSTATION_API_ENDPOINTS.financialRecordExplorer, "explorerId", explorerId);
  // The endpoint parses each `filter` as one "filterId:value" pair, so the id must not contain a
  // colon and the value keeps everything after the first one.
  const query = filters
    .filter((filter) => filter.filterId && filter.value)
    .map((filter) => `filter=${encodeURIComponent(`${filter.filterId}:${filter.value}`)}`)
    .join("&");
  return query ? `${base}?${query}` : base;
}

export function workstationFinancialRecordExplorerRecordEndpoint(explorerId: string, recordId: string): string {
  return routeWithParam(
    routeWithParam(WORKSTATION_API_ENDPOINTS.financialRecordExplorerRecord, "explorerId", explorerId),
    "recordId",
    recordId
  );
}

export function workstationFinancialRecordExplorerSavedViewsEndpoint(explorerId: string): string {
  return routeWithParam(WORKSTATION_API_ENDPOINTS.financialRecordExplorerSavedViews, "explorerId", explorerId);
}

export function workstationSecurityMasterIdentityEndpoint(securityId: string): string {
  return `${workstationSecurityMasterEntryEndpoint(securityId)}/identity`;
}

export function workstationSecurityMasterHistoryEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.WorkstationSecurityMasterHistory, "securityId", securityId);
}

export function workstationSecurityMasterEconomicDefinitionEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.WorkstationSecurityMasterEconomicDefinition, "securityId", securityId);
}

export function workstationSecurityMasterTrustSnapshotEndpoint(securityId: string, fundProfileId?: string | null): string {
  const path = routeWithParam(UI_API_ROUTES.WorkstationSecurityMasterTrustSnapshot, "securityId", securityId);
  return withReferenceQuery(path, { fundProfileId: fundProfileId?.trim() || undefined });
}

export function workstationSecurityMasterInstrumentPassportEndpoint(securityId: string, fundProfileId?: string | null): string {
  const path = routeWithParam(UI_API_ROUTES.WorkstationSecurityMasterInstrumentPassport, "securityId", securityId);
  return withReferenceQuery(path, { fundProfileId: fundProfileId?.trim() || undefined });
}

export function securityMasterEntryEndpoint(): string {
  return SECURITY_MASTER_API_ENDPOINTS.base;
}

export function securityMasterAmendEndpoint(): string {
  return `${SECURITY_MASTER_API_ENDPOINTS.base}/amend`;
}

export function securityMasterAssetProfilesEndpoint(): string {
  return SECURITY_MASTER_API_ENDPOINTS.assetProfiles;
}

export function securityMasterAssetProfileLineageEndpoint(profileId: string): string {
  return routeWithParam(UI_API_ROUTES.SecurityMasterAssetProfileLineage, "profileId", profileId);
}

export function securityMasterAssetProfileDraftsEndpoint(): string {
  return SECURITY_MASTER_API_ENDPOINTS.assetProfileDrafts;
}

export function securityMasterAssetProfileApproveEndpoint(): string {
  return SECURITY_MASTER_API_ENDPOINTS.assetProfileApprove;
}

export function securityMasterAssetProfileRollbackEndpoint(): string {
  return SECURITY_MASTER_API_ENDPOINTS.assetProfileRollback;
}

export function securityMasterAliasUpsertEndpoint(): string {
  return UI_API_ROUTES.SecurityMasterAliasesUpsert;
}

export function securityMasterCorporateActionsEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.SecurityMasterCorporateActions, "securityId", securityId);
}

export function securityMasterTradingParametersEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.SecurityMasterTradingParameters, "securityId", securityId);
}

export function securityMasterOperatorOverridesEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.SecurityMasterOperatorOverrides, "securityId", securityId);
}

export function securityMasterConflictsEndpoint(): string {
  return UI_API_ROUTES.SecurityMasterConflicts;
}
export function buildReferenceDataWorkbenchEndpoints(
  seed: ReferenceDataWorkbenchEndpointSeed
): ReferenceDataEndpointDefinition[] {
  const issuerName = coalesceReferenceSeedValue(seed.issuerName, seed.displayName, "Meridian");
  const symbol = normalizeReferenceSymbol(coalesceReferenceSeedValue(seed.primaryIdentifierValue, seed.displayName, "AAPL"));
  const currency = normalizeReferenceSymbol(seed.currency || "USD");
  const optionContractSymbol = normalizeReferenceSymbol(
    coalesceReferenceSeedValue(seed.optionContractSymbol, `${symbol}20261219C00150000`)
  );
  const optionChainId = coalesceReferenceSeedValue(seed.optionChainId, `${symbol}-20261219`);
  const optionExpiryDate = seed.optionExpiryDate || "2026-12-19";
  const underlyingSymbol = normalizeReferenceSymbol(coalesceReferenceSeedValue(seed.underlyingSymbol, symbol));
  const exchangeCode = normalizeReferenceSymbol(seed.exchangeCode || "XNYS");
  const rootSymbol = normalizeReferenceSymbol(seed.rootSymbol || inferReferenceRootSymbol(symbol) || "ES");
  const fxPairCode = normalizeReferenceSymbol(seed.fxPairCode || `${currency === "USD" ? "EUR" : currency}USD`);
  const swapType = coalesceReferenceSeedValue(seed.swapType, "InterestRate");
  const commodityType = coalesceReferenceSeedValue(seed.commodityType, "Energy");
  const network = coalesceReferenceSeedValue(seed.network, "Ethereum");
  const baseCurrency = normalizeReferenceSymbol(seed.baseCurrency || (currency === "USD" ? "BTC" : currency));
  const institutionName = coalesceReferenceSeedValue(seed.institutionName, issuerName);
  const fundFamily = coalesceReferenceSeedValue(seed.fundFamily, issuerName);
  const cik = normalizeReferenceSymbol(
    seed.cik || inferCikFromIdentifier(seed.primaryIdentifierKind, seed.primaryIdentifierValue) || "789019"
  );
  const maturityFrom = seed.maturityFrom || "2026-01-01";
  const maturityTo = seed.maturityTo || "2036-12-31";
  const beforeDate = seed.beforeDate || "2031-12-31";
  const endpoint = (
    id: string,
    family: ReferenceDataEndpointFamily,
    label: string,
    path: string,
    requestLabel: string
  ): ReferenceDataEndpointDefinition => ({ id, family, label, method: "GET", path, requestLabel, probe: true });
  const mutation = (
    id: string,
    family: ReferenceDataEndpointFamily,
    label: string,
    path: string,
    requestLabel: string
  ): ReferenceDataEndpointDefinition => ({ id, family, label, method: "POST", path, requestLabel, probe: false, mutation: true });

  return [
    endpoint("bond-reference", "Bonds", "Bond reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.bondReference, "securityId", seed.securityId), `GET bond reference for ${seed.securityId}`),
    endpoint("bond-lifecycle", "Bonds", "Bond lifecycle", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.bondLifecycle, "securityId", seed.securityId), `GET bond lifecycle for ${seed.securityId}`),
    endpoint("bond-accrual-convention", "Bonds", "Bond accrual convention", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.bondAccrualConvention, "securityId", seed.securityId), `GET bond accrual convention for ${seed.securityId}`),
    endpoint("bond-issuer-ladder", "Bonds", "Bond issuer ladder", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.bondIssuerLadder, { issuerName }), `GET bond issuer ladder for ${issuerName}`),
    endpoint("bond-maturity-ladder", "Bonds", "Bond maturity ladder", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.bondMaturityLadder, { from: maturityFrom, to: maturityTo }), `GET bond maturity ladder from ${maturityFrom} to ${maturityTo}`),
    endpoint("bond-issuer-ladder-page", "Bonds", "Bond issuer ladder (keyset page)", withReferenceQuery(UI_API_ROUTES.ReferenceDataBondIssuerLadderPage, { issuerName, pageSize: 100 }), `GET first keyset page of the bond issuer ladder for ${issuerName}`),
    endpoint("bond-maturity-ladder-page", "Bonds", "Bond maturity ladder (keyset page)", withReferenceQuery(UI_API_ROUTES.ReferenceDataBondMaturityLadderPage, { from: maturityFrom, to: maturityTo, pageSize: 100 }), `GET first keyset page of the bond maturity ladder from ${maturityFrom} to ${maturityTo}`),
    endpoint("option-contract", "Options", "Option contract", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.optionContract, "contractSymbol", optionContractSymbol), `GET option contract ${optionContractSymbol}`),
    endpoint("option-series", "Options", "Option series", withReferenceQuery(routeWithParam(REFERENCE_DATA_API_ENDPOINTS.optionSeries, "optionChainId", optionChainId), { expiryDate: optionExpiryDate }), `GET option series ${optionChainId} expiring ${optionExpiryDate}`),
    endpoint("option-underlying-linkage", "Options", "Option underlying linkage", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.optionUnderlyingLinkage, "contractSymbol", optionContractSymbol), `GET underlying linkage for ${optionContractSymbol}`),
    endpoint("option-expiry-ladder", "Options", "Option expiry ladder", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.optionExpiryLadder, { underlyingSymbol }), `GET option expiry ladder for ${underlyingSymbol}`),
    endpoint("option-chain-snapshot", "Options", "Option chain snapshot", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.optionChainSnapshot, { underlyingSymbol, expiryDate: optionExpiryDate }), `GET option chain snapshot for ${underlyingSymbol} on ${optionExpiryDate}`),
    mutation("option-chain-import", "Options", "Option chain import", REFERENCE_DATA_API_ENDPOINTS.optionChainImport, "POST option chain import endpoint catalogued; not invoked by this read-only workbench."),
    endpoint("equity-reference", "Equities", "Equity reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.equityReference, "securityId", seed.securityId), `GET equity reference for ${seed.securityId}`),
    endpoint("equity-by-exchange", "Equities", "Equities by exchange", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.equityByExchange, { exchangeCode }), `GET equities listed on ${exchangeCode}`),
    endpoint("equity-by-issuer", "Equities", "Equities by issuer", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.equityByIssuer, { issuerName }), `GET equities issued by ${issuerName}`),
    endpoint("future-reference", "Futures", "Future reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.futureReference, "securityId", seed.securityId), `GET future reference for ${seed.securityId}`),
    endpoint("futures-by-root", "Futures", "Futures by root", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.futuresByRoot, { rootSymbol }), `GET futures for root ${rootSymbol}`),
    endpoint("future-expiry-ladder", "Futures", "Future expiry ladder", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.futureExpiryLadder, { rootSymbol }), `GET futures expiry ladder for ${rootSymbol}`),
    endpoint("future-front-month", "Futures", "Future front month", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.futureFrontMonth, { rootSymbol }), `GET futures front month for ${rootSymbol}`),
    endpoint("fxspot-reference", "FX spot", "FX spot reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.fxSpotReference, "securityId", seed.securityId), `GET FX spot reference for ${seed.securityId}`),
    endpoint("fxspot-by-pair", "FX spot", "FX spot by pair", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.fxSpotByPairCode, "pairCode", fxPairCode), `GET FX spot pair ${fxPairCode}`),
    endpoint("fxspot-by-currency", "FX spot", "FX spot by currency", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.fxSpotByCurrency, { currency }), `GET FX spot pairs involving ${currency}`),
    endpoint("swap-reference", "Swaps", "Swap reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.swapReference, "securityId", seed.securityId), `GET swap reference for ${seed.securityId}`),
    endpoint("swaps-by-type", "Swaps", "Swaps by type", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.swapsByType, { swapType }), `GET swaps by type ${swapType}`),
    endpoint("swaps-maturing-before", "Swaps", "Swaps maturing before", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.swapsMaturingBefore, { beforeDate }), `GET swaps maturing before ${beforeDate}`),
    endpoint("commodity-reference", "Commodities", "Commodity reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.commodityReference, "securityId", seed.securityId), `GET commodity reference for ${seed.securityId}`),
    endpoint("commodities-by-type", "Commodities", "Commodities by type", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.commoditiesByType, { commodityType }), `GET commodities by type ${commodityType}`),
    endpoint("commodities-by-exchange", "Commodities", "Commodities by exchange", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.commoditiesByExchange, { exchangeCode }), `GET commodities on ${exchangeCode}`),
    endpoint("crypto-reference", "Crypto", "Crypto reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.cryptoReference, "securityId", seed.securityId), `GET crypto reference for ${seed.securityId}`),
    endpoint("crypto-by-network", "Crypto", "Crypto by network", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.cryptoByNetwork, { network }), `GET crypto instruments on ${network}`),
    endpoint("crypto-by-base-currency", "Crypto", "Crypto by base currency", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.cryptoByBaseCurrency, { baseCurrency }), `GET crypto instruments by base ${baseCurrency}`),
    endpoint("deposit-reference", "Deposits", "Deposit reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.depositReference, "securityId", seed.securityId), `GET deposit reference for ${seed.securityId}`),
    endpoint("deposits-by-institution", "Deposits", "Deposits by institution", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.depositsByInstitution, { institutionName }), `GET deposits by ${institutionName}`),
    endpoint("deposits-maturing-before", "Deposits", "Deposits maturing before", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.depositsMaturingBefore, { beforeDate }), `GET deposits maturing before ${beforeDate}`),
    endpoint("money-market-fund-reference", "Money-market funds", "Money-market fund reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.moneyMarketFundReference, "securityId", seed.securityId), `GET money-market fund reference for ${seed.securityId}`),
    endpoint("money-market-funds-by-family", "Money-market funds", "Money-market funds by family", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.moneyMarketFundsByFamily, { fundFamily }), `GET money-market funds in ${fundFamily}`),
    endpoint("money-market-funds-by-sweep-eligibility", "Money-market funds", "Money-market funds by sweep eligibility", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.moneyMarketFundsBySweepEligibility, { sweepEligible: true }), "GET sweep-eligible money-market funds"),
    endpoint("certificate-of-deposit-reference", "Certificates of deposit", "Certificate of deposit reference", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.certificateOfDepositReference, "securityId", seed.securityId), `GET certificate of deposit reference for ${seed.securityId}`),
    endpoint("certificates-of-deposit-by-issuer", "Certificates of deposit", "Certificates of deposit by issuer", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.certificatesOfDepositByIssuer, { issuerName }), `GET certificates of deposit issued by ${issuerName}`),
    endpoint("certificates-of-deposit-maturing-before", "Certificates of deposit", "Certificates of deposit maturing before", withReferenceQuery(REFERENCE_DATA_API_ENDPOINTS.certificatesOfDepositMaturingBefore, { beforeDate }), `GET certificates of deposit maturing before ${beforeDate}`),
    endpoint("edgar-filer", "EDGAR", "EDGAR filer", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.edgarFiler, "cik", cik), `GET EDGAR filer ${cik}`),
    endpoint("edgar-facts", "EDGAR", "EDGAR facts", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.edgarFacts, "cik", cik), `GET EDGAR facts for ${cik}`),
    endpoint("edgar-security-data", "EDGAR", "EDGAR security data", routeWithParam(REFERENCE_DATA_API_ENDPOINTS.edgarSecurityData, "cik", cik), `GET EDGAR security data for ${cik}`),
    mutation("edgar-ingest", "EDGAR", "EDGAR ingest", REFERENCE_DATA_API_ENDPOINTS.edgarIngest, "POST EDGAR ingest endpoint catalogued; not invoked by this read-only workbench.")
  ];
}

function withReferenceQuery(path: string, options: Record<string, string | number | boolean | null | undefined>): string {
  return `${path}${queryString(options)}`;
}

function coalesceReferenceSeedValue(...values: Array<string | null | undefined>): string {
  for (const value of values) {
    const trimmed = value?.trim();
    if (trimmed) {
      return trimmed;
    }
  }

  return "";
}

function normalizeReferenceSymbol(value: string): string {
  const normalized = value.replace(/[^A-Za-z0-9]/g, "").toUpperCase();
  return normalized || "AAPL";
}

function inferReferenceRootSymbol(symbol: string): string | null {
  const match = symbol.match(/^[A-Z]+/);
  return match?.[0] ?? null;
}

function inferCikFromIdentifier(kind: string | null | undefined, value: string | null | undefined): string | null {
  if (kind?.toLowerCase() !== "cik") {
    return null;
  }

  const normalized = value?.replace(/\D/g, "");
  return normalized || null;
}

export function securityMasterConflictResolveEndpoint(conflictId: string): string {
  return routeWithParam(UI_API_ROUTES.SecurityMasterConflictResolve, "conflictId", conflictId);
}

export function reconciliationRunEndpoint(reconciliationRunId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationRunById, "reconciliationRunId", reconciliationRunId);
}

export function reconciliationStatementRunsEndpoint(): string {
  return RECONCILIATION_API_ENDPOINTS.statementRuns;
}

export function reconciliationStatementRunEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationStatementRunById, "runId", runId);
}

export function reconciliationQueueStatusEndpoint(): string {
  return RECONCILIATION_API_ENDPOINTS.queueStatus;
}

export function reconciliationOpenCasesEndpoint(): string {
  return RECONCILIATION_API_ENDPOINTS.openCases;
}

export function reconciliationBreakQueueTaxonomyEndpoint(): string {
  return RECONCILIATION_API_ENDPOINTS.breakQueueTaxonomy;
}

export function qualityDropsEndpoint(): string {
  return QUALITY_API_ENDPOINTS.drops;
}

export function qualityHealthEndpoint(): string {
  return QUALITY_API_ENDPOINTS.health;
}

export function qualityUnhealthySymbolsEndpoint(): string {
  return QUALITY_API_ENDPOINTS.healthUnhealthy;
}

export function qualityLatencyStatisticsEndpoint(): string {
  return QUALITY_API_ENDPOINTS.latencyStatistics;
}

export function qualityHighLatencySymbolsEndpoint(thresholdMs?: number): string {
  return `${QUALITY_API_ENDPOINTS.latencyHigh}${queryString({ thresholdMs })}`;
}

export function qualityTopErrorSymbolsEndpoint(count?: number): string {
  return `${QUALITY_API_ENDPOINTS.errorsTopSymbols}${queryString({ count })}`;
}

export function qualityCompletenessSummaryEndpoint(): string {
  return QUALITY_API_ENDPOINTS.completenessSummary;
}

export function qualityLowCompletenessEndpoint(options: { date?: string; threshold?: number } = {}): string {
  return `${QUALITY_API_ENDPOINTS.completenessLow}${queryString({ ...options })}`;
}

export function qualityUnacknowledgedAnomaliesEndpoint(count?: number): string {
  return `${QUALITY_API_ENDPOINTS.anomaliesUnacknowledged}${queryString({ count })}`;
}

export function qualityStaleSymbolsEndpoint(): string {
  return QUALITY_API_ENDPOINTS.anomaliesStale;
}

export function qualityCrossProviderPolicyEndpoint(): string {
  return UI_API_ROUTES.QualityCrossProviderPolicy;
}

export function qualityCrossProviderPreviewEndpoint(): string {
  return UI_API_ROUTES.QualityCrossProviderPreview;
}

export function reconciliationBreakRebuiltSnapshotEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakRebuiltSnapshot, "breakId", breakId);
}

export function reconciliationStatementRunValidationEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationStatementRunValidation, "runId", runId);
}

export function reconciliationStatementRunBreaksEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationStatementRunBreaks, "runId", runId);
}

export function reconciliationStatementRunManualMatchEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationStatementRunManualMatch, "runId", runId);
}

export function bankStatementReportEndpoint(workflowId: string, resume = false): string {
  const route = resume
    ? UI_API_ROUTES.ReconciliationStatementReconciliationReportResume
    : UI_API_ROUTES.ReconciliationStatementReconciliationReportById;
  return routeWithParam(route, "workflowId", workflowId);
}

export function reconciliationStatementRunReconcileEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationStatementRunReconcile, "runId", runId);
}

export function reconciliationStatementExceptionsEndpoint(): string {
  return RECONCILIATION_API_ENDPOINTS.statementExceptions;
}

export function reconciliationStatementMappingProfileEndpoint(profileId: string): string {
  return routeWithParam(STATEMENT_CONNECTOR_API_ENDPOINTS.mappingProfile, "profileId", profileId);
}

export function reconciliationStatementFetchScheduleEndpoint(scheduleId: string): string {
  return routeWithParam(STATEMENT_CONNECTOR_API_ENDPOINTS.fetchSchedule, "scheduleId", scheduleId);
}

export function reconciliationStatementFetchScheduleRunEndpoint(scheduleId: string): string {
  return routeWithParam(STATEMENT_CONNECTOR_API_ENDPOINTS.fetchScheduleRun, "scheduleId", scheduleId);
}

export function reconciliationBreakQueueEndpoint(options: { status?: string; fundAccountId?: string } = {}): string {
  return `${RECONCILIATION_API_ENDPOINTS.breakQueue}${queryString(options)}`;
}

export function reconciliationBreakEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakQueueById, "breakId", breakId);
}

export function reconciliationBreakAuditEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakAudit, "breakId", breakId);
}

export function reconciliationBreakReviewEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakReview, "breakId", breakId);
}

export function reconciliationBreakAdjustmentEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakAdjustingJournal, "breakId", breakId);
}

export function reconciliationBreakResolveEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakResolve, "breakId", breakId);
}

export function reconciliationBreakWaiveEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakWaive, "breakId", breakId);
}

export function reconciliationBreakSupersedeEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakSupersede, "breakId", breakId);
}

export function reconciliationBreakAssignEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakAssign, "breakId", breakId);
}

export function reconciliationBreakTransitionEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakTransition, "breakId", breakId);
}

export function reconciliationBreakCommentsEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakComments, "breakId", breakId);
}

export function reconciliationBreakCommentEndpoint(breakId: string, commentId: string): string {
  return routeWithParam(
    routeWithParam(UI_API_ROUTES.ReconciliationBreakComment, "breakId", breakId),
    "commentId",
    commentId
  );
}

export function reconciliationBreakRootCauseEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakRootCause, "breakId", breakId);
}

export function reconciliationBreakResolutionEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakResolution, "breakId", breakId);
}

export function reconciliationBreakSignOffEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakSignOff, "breakId", breakId);
}

export function reconciliationBreakReopenEndpoint(breakId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakReopen, "breakId", breakId);
}

export function reconciliationBreakBulkDryRunEndpoint(): string {
  return UI_API_ROUTES.ReconciliationBreakBulkDryRun;
}

export function reconciliationBreakBulkExecuteEndpoint(): string {
  return UI_API_ROUTES.ReconciliationBreakBulkExecute;
}

export function reconciliationBreakBulkStatusEndpoint(bulkActionId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakBulkStatus, "bulkActionId", bulkActionId);
}

export function reconciliationBreakBulkResultEndpoint(bulkActionId: string): string {
  return routeWithParam(UI_API_ROUTES.ReconciliationBreakBulkResult, "bulkActionId", bulkActionId);
}

export function backfillCheckpointEndpoint(jobId: string): string {
  return routeWithParam(UI_API_ROUTES.BackfillCheckpointById, "jobId", jobId);
}

export function backfillCheckpointPendingEndpoint(jobId: string): string {
  return routeWithParam(UI_API_ROUTES.BackfillCheckpointPending, "jobId", jobId);
}

export function backfillCheckpointResumeEndpoint(jobId: string): string {
  return routeWithParam(UI_API_ROUTES.BackfillCheckpointResume, "jobId", jobId);
}

export function providerEndpoint(providerId: string): string {
  return `/api/providers/${pathSegment(providerId, "providerId")}`;
}

export function providerRemoveEndpoint(providerId: string): string {
  return `${providerEndpoint(providerId)}/remove`;
}

export function providerTestEndpoint(providerId: string): string {
  return `${providerEndpoint(providerId)}/test`;
}

export function symbolSearchEndpoint(query: string): string {
  return `${SYMBOL_API_ENDPOINTS.search}${queryString({ q: query })}`;
}

export function symbolEndpoint(symbol: string): string {
  return `${SYMBOL_API_ENDPOINTS.symbols}/${pathSegment(symbol, "symbol")}`;
}

export function symbolRemoveEndpoint(symbol: string): string {
  return routeWithParam(UI_API_ROUTES.SymbolRemove, "symbol", symbol);
}

export function symbolArchiveEndpoint(symbol: string): string {
  return routeWithParam(UI_API_ROUTES.SymbolArchive, "symbol", symbol);
}

export function qualityAnomalyAcknowledgeEndpoint(anomalyId: string): string {
  return routeWithParam(UI_API_ROUTES.QualityAnomaliesAcknowledge, "anomalyId", anomalyId);
}

export function marketDataQuoteEndpoint(symbol: string): string {
  return routeWithParam(UI_API_ROUTES.DataQuotes, "symbol", symbol);
}

export function marketDataTradesEndpoint(symbol: string, limit = 25): string {
  return `${MARKET_DATA_API_ENDPOINTS.trades}/${pathSegment(symbol, "symbol")}${queryString({ limit })}`;
}

export function marketDataOrderbookEndpoint(symbol: string, levels = 10): string {
  return `${MARKET_DATA_API_ENDPOINTS.orderbook}/${pathSegment(symbol, "symbol")}${queryString({ levels })}`;
}

export function marketDataQuotesSnapshotEndpoint(symbols?: readonly string[]): string {
  const trimmed = symbols?.map((symbol) => symbol.trim()).filter(Boolean) ?? [];
  return `${MARKET_DATA_API_ENDPOINTS.quotesSnapshot}${queryString({ symbols: trimmed })}`;
}

export function historicalBarsEndpoint(
  symbol: string,
  request: { intervalMinutes: number; from?: string; to?: string; maxBars?: number }
): string {
  return `${MARKET_DATA_API_ENDPOINTS.historical}/${pathSegment(symbol, "symbol")}/bars${queryString(request)}`;
}

function reportingTemplateLifecycleEndpoint(
  templateName: string,
  version: number,
  action: "submit" | "approve" | "reject"
): string {
  if (!Number.isInteger(version) || version < 1) {
    throw new Error("Cannot build Meridian API endpoint: report template version must be a positive integer.");
  }

  return `${FUND_STRUCTURE_API_ENDPOINTS.reportingTemplateDrafts.replace(/\/drafts$/, "")}/${pathSegment(
    templateName,
    "templateName"
  )}/versions/${version}/${action}`;
}

// File-based holdings migration (Portfolio → Holdings migration). Staging and reconciliation are
// read-only evidence; only the accept endpoint runs the governed account import.
export function holdingsMigrationProfileEndpoint(profileId: string, revision?: number | null): string {
  return `${routeWithParam(UI_API_ROUTES.PortfolioHoldingsMigrationProfile, "profileId", profileId)}${queryString({ revision: revision ?? undefined })}`;
}

export function holdingsMigrationStageUploadEndpoint(profileId: string, fileName: string): string {
  pathSegment(profileId, "profileId");
  return `${UI_API_ROUTES.PortfolioHoldingsMigrationStages}${queryString({ profileId, fileName })}`;
}

export function holdingsMigrationStageEndpoint(stageId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioHoldingsMigrationStage, "stageId", stageId);
}

export function holdingsMigrationStageRejectionsCsvEndpoint(stageId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioHoldingsMigrationStageRejectionsCsv, "stageId", stageId);
}

export function holdingsMigrationStageHoldingsExportEndpoint(stageId: string, format: "csv" | "xlsx"): string {
  const route = format === "xlsx"
    ? UI_API_ROUTES.PortfolioHoldingsMigrationStageHoldingsXlsx
    : UI_API_ROUTES.PortfolioHoldingsMigrationStageHoldingsCsv;
  return routeWithParam(route, "stageId", stageId);
}

export function holdingsMigrationStageAcceptEndpoint(stageId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioHoldingsMigrationStageAccept, "stageId", stageId);
}

export function holdingsMigrationRunHoldingsExportEndpoint(runId: string, format: "csv" | "xlsx"): string {
  const route = format === "xlsx"
    ? UI_API_ROUTES.PortfolioHoldingsMigrationRunHoldingsXlsx
    : UI_API_ROUTES.PortfolioHoldingsMigrationRunHoldingsCsv;
  return routeWithParam(route, "runId", runId);
}

export function portfolioImportRunEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioImportRunById, "runId", runId);
}

export function workstationRunPortfolioDrillInEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsPortfolioDrillIn, "runId", runId);
}

export function securityLifecycleEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.SecurityMasterWorkbenchLifecycle, "securityId", securityId);
}

export function securityIdentifierChangeEndpoint(securityId: string): string {
  return routeWithParam(UI_API_ROUTES.SecurityMasterWorkbenchIdentifierChange, "securityId", securityId);
}
