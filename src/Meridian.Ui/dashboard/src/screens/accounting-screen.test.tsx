import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { useEffect } from "react";
import { Link, useLocation, useNavigate } from "react-router-dom";
import { ApiError } from "@/lib/api-errors";
import * as reviewQueueApi from "@/lib/api/security-master-review-queues.api";
import * as api from "@/lib/api";
import * as bondReferenceApi from "@/lib/api/bond-reference.api";
import * as approvalCollaboration from "@/lib/approval-collaboration";
import * as ledgerReportsApi from "@/lib/ledger-reports-api";
import * as markFreshnessApi from "@/lib/api/mark-freshness.api";
import * as recurringJournalsApi from "@/lib/api/recurring-journals.api";
import * as accrualSchedulesApi from "@/lib/api/accrual-schedules.api";
import * as assetAccountingWorkflowApi from "@/lib/api/asset-accounting-workflow.api";
import { AccountingScreen } from "@/screens/accounting-screen";
import { bondLadderRowId } from "@/components/meridian/bond-reference-ladder-panel";
import { resetSinceLastVisitCache } from "@/lib/since-last-visit";
import { getOperatorSurfaceVisit, recordOperatorSurfaceVisit } from "@/lib/api/operator-workstation.api";
import { TestMemoryRouter, renderWithRouter, waitForAsyncEffects } from "@/test/render";
import { buildSuccessfulVerifiedOperationOutcome } from "@/test/verified-operation-outcome";
import { backToBreakQueue, inspectReconciliationBreak } from "@/test/narrow-workbench";
import type {
  AccountingSystemImportDetail,
  AccountingSystemProvider,
  AccountingSystemReconciliationSummary,
  CorporateAction,
  AccountingWorkspaceResponse,
  AccountingConfigurationWorkspace,
  AccountingProductionReadiness,
  ExternalGlExportPackage,
  ExternalGlExportPackageManifest,
  ExternalGlMappingProfile,
  ClosePeriodPlan,
  DailyValuationScheduleWorkItem,
  ReconciliationCalibrationSummary,
  OperationsContinuityWorkflow,
  OperationsContinuityWorkflowSummary,
  PrivateCapitalCloseCockpit,
  CapitalAccountWorkbench,
  GeneratedPostingLine,
  PostingRuleJournalCandidateResult,
  ReconciliationBreakQueueItem,
  RuleDryRunResult,
  ReconciliationCaseworkOperationResult,
  ManualJournalEntryDraft,
  ManualJournalEntryWorkbench,
  SecurityIdentityDrillIn,
  SecurityMasterConflict,
  SecurityMasterEntry,
  SecurityMasterTrustSnapshot,
  SessionInfo
} from "@/types";
import { requireFirst, requirePresent } from "@/test/fixtures";

/**
 * Finds the alert carrying a given message. The screen renders several alert
 * regions at once — a failed section load and a failed action are independent —
 * so a bare `getByRole("alert")` only resolves while exactly one happens to be
 * on screen.
 */
async function findAlertContaining(text: string): Promise<HTMLElement> {
  const alerts = await screen.findAllByRole("alert");
  const match = alerts.find((alert) => alert.textContent?.includes(text));
  if (!match) {
    throw new Error(`No alert contains "${text}". Alerts: ${alerts.map((a) => a.textContent).join(" | ")}`);
  }

  return match;
}

// The signed-in username, deliberately different from any session desk label. Null by default
// so screens without a signed-in operator keep their existing behaviour.
const signedInUsername = vi.hoisted(() => ({ value: null as string | null }));
vi.mock("@/lib/api/auth.api", () => ({ getSignedInUsername: vi.fn(async () => signedInUsername.value) }));

vi.mock("@/lib/api/asset-accounting-workflow.api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/asset-accounting-workflow.api")>("@/lib/api/asset-accounting-workflow.api");
  return { ...actual, getAssetAccountingDraftCapabilities: vi.fn(actual.getAssetAccountingDraftCapabilities) };
});

vi.mock("@/lib/api/reconciliation-readiness.api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/reconciliation-readiness.api")>("@/lib/api/reconciliation-readiness.api");
  return { ...actual, getReconciliationTaxonomy: vi.fn().mockResolvedValue({ version: 1,
    rootCauses: [{ code: "BrokerCashTiming", displayName: "Broker cash timing", version: 1, isActive: true }],
    resolutionCodes: [{ code: "EvidenceAccepted", displayName: "Evidence accepted", version: 1, isActive: true }] }) };
});

const DEFAULT_BOOK_ID = vi.hoisted(() => "00000000-0000-0000-0000-0000000000aa");

vi.mock("@/lib/ledger-reports-api", () => ({
  getLedgerBooks: vi.fn().mockResolvedValue([{
    ledgerBookId: DEFAULT_BOOK_ID,
    fundProfileId: "fund-alpha",
    fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
    fundStructureNodeKind: "Fund",
    displayName: "Master Fund",
    baseCurrency: "USD",
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
    accountingBasis: "Primary",
    accountingPolicyId: "legacy-v1",
    accountingPolicyVersion: "legacy-v1"
  }]),
  getLedgerPeriods: vi.fn().mockResolvedValue([]),
  getLedgerPeriodTrialBalance: vi.fn().mockResolvedValue([]),
  getLedgerPeriodPnlSummary: vi.fn().mockResolvedValue(null),
  getLedgerPeriodJournalEntries: vi.fn().mockResolvedValue([])
}));

vi.mock("@/lib/api/security-master-review-queues.api", async () => ({
  ...await vi.importActual<typeof import("@/lib/api/security-master-review-queues.api")>("@/lib/api/security-master-review-queues.api"),
  listSecurityMasterExceptionCases: vi.fn().mockResolvedValue([]),
  listSecurityMasterHeldAmendments: vi.fn().mockResolvedValue([])
}));

vi.mock("@/lib/api/security-master-workbench.api", async () => ({
  ...await vi.importActual<typeof import("@/lib/api/security-master-workbench.api")>("@/lib/api/security-master-workbench.api"),
  listPendingSecurityMasterRevisions: vi.fn().mockResolvedValue([])
}));

vi.mock("@/lib/api/recurring-journals.api", () => ({
  getRecurringJournalQueue: vi.fn(async (scope) => ({ ...scope, occurrences: [] }))
}));

vi.mock("@/lib/api/accrual-schedules.api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/accrual-schedules.api")>("@/lib/api/accrual-schedules.api");
  return { ...actual, getAccrualSchedules: vi.fn(actual.getAccrualSchedules) };
});

// The journal automation entity picker reads the organization structure; it is unavailable by
// default here (a typed entity ID), and a test can make it ready.
const scopeStructureState = vi.hoisted(() => ({ current: null as null | { structure: unknown; loading: boolean } }));
vi.mock("@/lib/operating-scope/use-scope-structure", async () => {
  const options = await vi.importActual<typeof import("@/lib/operating-scope/structure-options")>("@/lib/operating-scope/structure-options");
  return { useScopeStructure: () => scopeStructureState.current ?? { structure: options.UNAVAILABLE_SCOPE_STRUCTURE, loading: false } };
});

vi.mock("@/lib/api/operator-workstation.api", () => ({
  getCrossScreenCounts: vi.fn().mockResolvedValue(null),
  getOperatorScopePreference: vi.fn().mockResolvedValue({ defaultScope: null, updatedAt: null }),
  saveOperatorScopePreference: vi.fn().mockResolvedValue({ defaultScope: null, updatedAt: null }),
  recordOperatorSurfaceVisit: vi.fn().mockRejectedValue(new Error("offline")),
  getOperatorSurfaceVisit: vi.fn().mockRejectedValue(new Error("offline"))
}));

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  const createFinancialRecordExplorer = (explorerId: string) => ({
    explorerId,
    title: explorerId === "security-instrument" ? "Security & Instrument Explorer" : "Strategy Run Ledger Explorer",
    description: "Explore retained financial records and proof links.",
    sourceState: `Source-backed ${explorerId} projection from run run-42.`,
    isBlocked: false,
    blockedReason: "",
    scopeItems: [
      ...(explorerId === "security-instrument"
        ? []
        : [{ label: "Ledger source", value: "Strategy run (simulation) — not the posted journal", tone: "Default" }]),
      { label: "Workstream", value: "Accounting", tone: "Info" },
      { label: "Source", value: explorerId === "security-instrument" ? "Security Master instruments" : "Journal entries and ledger detail", tone: "Default" }
    ],
    savedViews: [
      {
        viewId: `system-${explorerId}-default`,
        label: explorerId === "security-instrument" ? "Instrument proof" : "Controller review",
        description: "Source-backed system view.",
        isSystem: true,
        isActive: true,
        filters: [],
        searchText: ""
      }
    ],
    summaryItems: [
      { label: explorerId === "security-instrument" ? "Security coverage" : "Records", value: "1", detail: "Retained source-backed rows.", tone: "Success" }
    ],
    filters: [
      { filterId: "all-records", label: explorerId === "security-instrument" ? "No selection" : "All accounts", value: explorerId === "security-instrument" ? "No selection" : "All accounts", operator: "equals", tone: "Info" }
    ],
    columns: [
      { columnId: "name", header: explorerId === "security-instrument" ? "Security" : "Account", cellKind: "text", width: 220, isRightAligned: false },
      { columnId: "status", header: "Status", cellKind: "text", width: 110, isRightAligned: false }
    ],
    rows: [
      {
        recordId: `${explorerId}:run-42:1`,
        recordType: explorerId,
        label: explorerId === "security-instrument" ? "Apple Inc." : "Cash",
        source: explorerId === "security-instrument" ? "Security Master" : "Trial balance",
        status: "Ready",
        tone: "Success",
        cells: [
          { columnId: "name", displayValue: explorerId === "security-instrument" ? "Apple Inc." : "Cash", rawValue: "", tone: "Success", linkHref: "" },
          { columnId: "status", displayValue: "Ready", rawValue: "Ready", tone: "Success", linkHref: "" }
        ],
        detail: {
          recordId: `${explorerId}:run-42:1`,
          recordType: explorerId === "security-instrument" ? "Security instrument" : "Ledger account",
          title: explorerId === "security-instrument" ? "Apple Inc." : "Cash",
          subtitle: "run-42",
          description: "Source-backed record detail.",
          tone: "Success",
          fields: [{ label: "Status", value: "Ready", detail: "Retained source projection.", tone: "Success" }],
          proofActions: [
            {
              actionId: "open-source",
              label: "Open source record",
              description: "Open retained source.",
              href: "/accounting/ledger",
              isEnabled: true,
              disabledReason: "",
              tone: "Info"
            }
          ],
          usedIn: [{ relationshipId: "accounting", label: "Accounting", description: "Used by Accounting close.", href: "/accounting", tone: "Info" }],
          impacts: [{ relationshipId: "audit", label: "Audit trail", description: "Supports retained proof.", href: "/reporting/evidence", tone: "Info" }],
          fullRecordHref: "/accounting/ledger"
        }
      }
    ],
    selectedRecord: null,
    proofActions: [
      {
        actionId: "evidence",
        label: explorerId === "security-instrument" ? "Open search" : "Evidence packet",
        description: "Open retained evidence.",
        href: "/reporting/evidence",
        isEnabled: true,
        disabledReason: "",
        tone: "Info"
      }
    ],
    recordGraph: { nodes: [], edges: [] }
  });
  return {
    ...actual,
    getFinancialRecordExplorer: vi.fn((explorerId: string) => Promise.resolve(createFinancialRecordExplorer(explorerId))),
    saveFinancialRecordExplorerView: vi.fn((_explorerId: string, request: { label: string; description: string; filters: unknown[]; searchText: string }) =>
      Promise.resolve({
        viewId: "operator-test-view",
        label: request.label,
        description: request.description,
        isSystem: false,
        isActive: false,
        filters: request.filters,
        searchText: request.searchText
      })
    ),
    searchSecurities: vi.fn().mockResolvedValue([
      {
        securityId: "22222222-2222-2222-2222-222222222222",
        displayName: "Apple Inc.",
        status: "Active",
        classification: {
          assetClass: "Equity",
          subType: "CommonStock",
          primaryIdentifierKind: "Ticker",
          primaryIdentifierValue: "AAPL"
        },
        economicDefinition: {
          currency: "USD",
          version: 1,
          effectiveFrom: "2026-01-01T00:00:00Z",
          effectiveTo: null,
          subType: "CommonStock",
          assetFamily: "Equity",
          issuerType: "Corporate"
        }
      }
    ]),
    getSecurityDetail: vi.fn().mockImplementation(async (securityId: string) => ({
      securityId, displayName: "Apple Inc.", status: "Active",
      classification: { assetClass: "Equity", subType: "CommonStock", primaryIdentifierKind: "Ticker", primaryIdentifierValue: "AAPL" },
      economicDefinition: { currency: "USD", version: 1, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, subType: "CommonStock", assetFamily: "Equity", issuerType: "Corporate" }
    })),
    getSecurityIdentity: vi.fn().mockResolvedValue(null),
    getOperatorOverrides: vi.fn().mockResolvedValue({
      securityId: "sec-1",
      values: {},
      updatedBy: "",
      updatedAt: ""
    }),
    patchOperatorOverrides: vi.fn(),
    getSecurityConflicts: vi.fn().mockResolvedValue([]),
    getReconciliationBreakQueue: vi.fn().mockResolvedValue([]),
    getReconciliationBreakDetail: vi.fn(),
    getReconciliationBreakAudit: vi.fn().mockResolvedValue([]),
    assignReconciliationBreak: vi.fn(),
    transitionReconciliationBreak: vi.fn(),
    getReconciliationStatementRuns: vi.fn().mockResolvedValue([]),
    getReconciliationStatementRun: vi.fn(),
    getReconciliationCalibrationSummary: vi.fn().mockResolvedValue({
      asOf: "2026-01-01T00:00:00Z",
      status: "Ready",
      summary: "Calibration metadata is available for reconciliation workflows.",
      totalBreakCount: 1,
      activeBreakCount: 1,
      openBreakCount: 1,
      inReviewBreakCount: 0,
      resolvedBreakCount: 0,
      dismissedBreakCount: 0,
      criticalOpenBreakCount: 0,
      pendingSignoffCount: 0,
      signedOffCount: 0,
      missingCalibrationMetadataCount: 0,
      profiles: []
    }),
    resolveReconciliationBreak: vi.fn(),
    reviewReconciliationBreak: vi.fn(),
    runAnalysisExport: vi.fn(),
    getRunTrialBalance: vi.fn().mockResolvedValue([]),
    getAccountingSystemProviders: vi.fn().mockResolvedValue([]),
    previewAccountingSystemImport: vi.fn(),
    getLatestAccountingSystemImport: vi.fn().mockResolvedValue(null),
    getLatestAccountingSystemReconciliation: vi.fn().mockResolvedValue(null),
    getAccountingSystemMappingProfiles: vi.fn().mockResolvedValue([]),
    listAccountingSystemExportPackages: vi.fn().mockResolvedValue([]),
    getAccountingMigrationRunArtifacts: vi.fn().mockResolvedValue({ fundProfileId: "default-fund", ledgerBookId: null, artifacts: [] }),
    getAccountingMigrationWorkerPlans: vi.fn().mockResolvedValue({ fundProfileId: "default-fund", ledgerBookId: null, kind: null, plans: [] }),
    createAccountingSystemExportPackage: vi.fn(),
    getAccountingSystemExportPackageManifest: vi.fn(),
    certifyAccountingSystemExportPackage: vi.fn(),
    assessAccountingProductionReadiness: vi.fn(),
    getAccountingProductionCertificationProfile: vi.fn(),
    upsertAccountingProductionCertificationProfile: vi.fn(),
    getAccountingTenantAdministrationProfile: vi.fn(),
    upsertAccountingTenantAdministrationProfile: vi.fn(),
    getAccountingConfiguration: vi.fn(),
    previewAccountingConfigurationTemplate: vi.fn(),
    dryRunAccountingConfigurationPostingRule: vi.fn(),
    buildAccountingPostingRuleJournalCandidate: vi.fn(),
    executeAccountingConfigurationPostingRuleTests: vi.fn(),
    upsertAccountingConfigurationPostingRule: vi.fn(),
    upsertAccountingConfigurationPostingRuleTestCase: vi.fn(),
    approveAccountingConfigurationPostingRulePromotion: vi.fn(),
    activateAccountingConfiguration: vi.fn(),
    getManualJournalEntryWorkbench: vi.fn(),
    getCapitalAccountWorkbench: vi.fn(),
    saveManualJournalEntryDraft: vi.fn(),
    validateManualJournalEntryDraft: vi.fn(),
    submitManualJournalEntryApproval: vi.fn(),
    attachManualJournalEntryEvidence: vi.fn(),
    applyManualJournalEntryLifecycleAction: vi.fn(),
    getLedgerCloseManagementPeriodPlan: vi.fn(),
    configureLedgerCloseManagementPeriodPlan: vi.fn(),
    lockLedgerCloseManagementPeriod: vi.fn(),
    createLedgerCloseManagementLateAdjustment: vi.fn(),
    reviewLedgerCloseManagementLateAdjustment: vi.fn(),
    signOffLedgerCloseManagementTask: vi.fn(),
    listLedgerAccountingReportPackages: vi.fn().mockResolvedValue([]),
    buildLedgerAccountingReportPackage: vi.fn(),
    certifyLedgerAccountingReportPackage: vi.fn(),
    getLedgerAccountingReportPackageExport: vi.fn(),
    getCorporateActions: vi.fn().mockResolvedValue([]),
    getReferenceDataWorkbenchCoverage: vi.fn().mockResolvedValue({
      requestedAtUtc: "2026-05-21T15:00:00Z",
      endpoints: [
        {
          id: "bond-reference",
          family: "Bonds",
          label: "Bond reference",
          method: "GET",
          path: "/api/reference-data/bonds/22222222-2222-2222-2222-222222222222",
          requestLabel: "GET bond reference for 22222222-2222-2222-2222-222222222222",
          probe: true,
          status: "Ready",
          statusCode: 200,
          durationMs: 12,
          responseCount: 1,
          responseSummary: "1 fields returned.",
          responsePreview: "{\n  \"couponRate\": 5.25\n}",
          errorSummary: null,
          errorDetails: []
        },
        {
          id: "option-chain-import",
          family: "Options",
          label: "Option chain import",
          method: "POST",
          path: "/api/reference-data/options/chains/import",
          requestLabel: "POST option chain import endpoint catalogued; not invoked by this read-only workbench.",
          probe: false,
          mutation: true,
          status: "Deferred",
          statusCode: null,
          durationMs: null,
          responseCount: null,
          responseSummary: "POST option chain import endpoint catalogued; not invoked by this read-only workbench.",
          responsePreview: null,
          errorSummary: null,
          errorDetails: []
        }
      ]
    }),
    getOperationsContinuityWorkflows: vi.fn().mockResolvedValue([]),
    getOperationsContinuityWorkflow: vi.fn(),
    getPrivateCapitalCloseCockpit: vi.fn().mockResolvedValue(null),
    listDailyValuationSchedules: vi.fn().mockResolvedValue([]),
    configureDailyValuationSchedule: vi.fn(),
    runDueDailyValuationSchedules: vi.fn(),
    approveAndPostDailyValuationBatch: vi.fn(),
    getFinancialOperationsCommandCenter: vi.fn().mockResolvedValue({
      generatedAtUtc: "2026-06-01T12:00:00Z",
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-alpha",
      fundAccountId: "fund-alpha",
      periodId: "2026-05",
      status: "ReviewRequired",
      isReadyToComplete: false,
      summary: "Financial Operations command center is ready for workflow review.",
      activeItemCount: 1,
      blockedItemCount: 0,
      reviewItemCount: 1,
      metrics: [],
      queueRows: [],
      activeWorkflow: null,
      closeCalendar: null,
      privateCapitalCloseCockpit: null,
      closeSupportDecision: null
    }),
    approveOperationsContinuityWorkflow: vi.fn(),
    rejectOperationsContinuityWorkflow: vi.fn(),
    getSecurityInstrumentPassport: vi.fn().mockResolvedValue(null),
    getTradingParameters: vi.fn().mockResolvedValue(null),
    getSecurityTrustSnapshot: vi.fn().mockResolvedValue({
      securityId: "sec-1",
      retrievedAtUtc: "2026-05-21T15:00:00Z",
      scheduleBook: null,
      openLotReadModel: null
    }),
    resolveSecurityConflict: vi.fn()
  };
});

const data: AccountingWorkspaceResponse = {
  metrics: [
    { id: "breaks", label: "Open Breaks", value: "2", delta: "+1", tone: "warning" },
    { id: "drift", label: "Timing Drift", value: "1", delta: "0%", tone: "warning" },
    { id: "coverage", label: "Security Gaps", value: "0", delta: "0%", tone: "success" },
    { id: "audit", label: "Audit Ready", value: "4", delta: "+2", tone: "success" }
  ],
  reconciliationQueue: [
    {
      runId: "run-42",
      strategyName: "Paper Index Mean Reversion",
      mode: "paper",
      status: "Running",
      lastUpdated: "3m ago",
      breakCount: 2,
      openBreakCount: 1,
      reconciliationStatus: "BreaksOpen"
    },
    {
      runId: "run-57",
      strategyName: "Intraday Vol Carry",
      mode: "paper",
      status: "Paused",
      lastUpdated: "7m ago",
      breakCount: 1,
      openBreakCount: 0,
      reconciliationStatus: "Resolved"
    }
  ],
  breakQueue: [
    {
      breakId: "run-42:cash",
      runId: "run-42",
      strategyName: "Paper Index Mean Reversion",
      category: "AmountMismatch",
      status: "Open",
      variance: 500,
      reason: "Cash variance over tolerance.",
      assignedTo: null,
      detectedAt: "2026-01-01T00:00:00Z",
      lastUpdatedAt: "2026-01-01T00:00:00Z",
      reviewedBy: null,
      reviewedAt: null,
      resolvedBy: null,
      resolvedAt: null,
      resolutionNote: null,
      routingTarget: "FundTrialBalance",
      routingDetail: "Open the accounting trial balance for evidence review.",
      recommendedAction: "Review cash ledger entries before resolving.",
      commentCount: 2,
      evidenceCount: 3,
      signoffStatus: "Pending"
    }
  ],
  cashFlow: {
    totalCash: 120000,
    totalLedgerCash: 120500,
    netVariance: 500,
    totalFinancing: 1400,
    runsWithCashSignals: 4,
    runsWithCashVariance: 1,
    tone: "warning",
    summary: "Cash-flow coverage is available for 4 runs; 1 run needs variance review."
  },
  reporting: {
    profileCount: 4,
    recommendedProfiles: ["excel"],
    profiles: [
      {
        id: "excel",
        name: "Excel",
        targetTool: "Excel",
        format: "Xlsx",
        description: "Board-ready workbook export.",
        loaderScript: false,
        dataDictionary: true
      }
    ],
    reportPackTargets: ["board"],
    summary: "4 export/reporting profiles are available for Accounting and Reporting workflows."
  }
};

const calibrationSummary: ReconciliationCalibrationSummary = {
  asOf: "2026-01-01T00:00:00Z",
  status: "ReviewRequired",
  summary: "Two tolerance profiles loaded for operator review.",
  totalBreakCount: 5,
  activeBreakCount: 2,
  openBreakCount: 1,
  inReviewBreakCount: 1,
  resolvedBreakCount: 3,
  dismissedBreakCount: 0,
  criticalOpenBreakCount: 1,
  pendingSignoffCount: 1,
  signedOffCount: 2,
  missingCalibrationMetadataCount: 0,
  profiles: [
    {
      toleranceProfileId: "tp-cash-variance",
      exceptionRoute: "cash",
      highestSeverity: "Critical",
      maxToleranceBand: 250,
      totalBreakCount: 2,
      openBreakCount: 1,
      inReviewBreakCount: 0,
      resolvedBreakCount: 1,
      dismissedBreakCount: 0,
      pendingSignoffCount: 1,
      signedOffCount: 1,
      lastUpdatedAt: "2026-01-01T00:00:00Z"
    },
    {
      toleranceProfileId: "tp-settlement-lag",
      exceptionRoute: "settlement",
      highestSeverity: "Info",
      maxToleranceBand: null,
      totalBreakCount: 3,
      openBreakCount: 0,
      inReviewBreakCount: 1,
      resolvedBreakCount: 2,
      dismissedBreakCount: 0,
      pendingSignoffCount: 0,
      signedOffCount: 1,
      lastUpdatedAt: "2026-01-01T00:05:00Z"
    }
  ]
};

const approvalWorkflowSummary: OperationsContinuityWorkflowSummary = {
  workflowId: "workflow-approval-1",
  fundAccountId: "fund-alpha",
  periodId: "2026-05",
  ledgerBookId: "book-alpha",
  securityMasterSnapshotId: "sm-snapshot-1",
  brokerSource: "Northern Trust",
  status: "ApprovalPending",
  version: 7,
  createdAtUtc: "2026-05-31T10:00:00Z",
  updatedAtUtc: "2026-06-01T12:00:00Z",
  gates: [
    {
      gateKey: "Approval",
      displayName: "Approval",
      status: "ReviewRequired",
      isRequired: true,
      description: "Controller sign-off is required.",
      blockers: [],
      nextActions: [
        {
          code: "approve-close",
          label: "Approve close package",
          route: "/accounting/approvals?approvalId=approval-close-1",
          gate: "Approval"
        }
      ],
      completedAtUtc: null,
      completedBy: null
    }
  ],
  nextActions: [
    {
      code: "approve-close",
      label: "Approve close package",
      route: "/accounting/approvals?approvalId=approval-close-1",
      gate: "Approval"
    }
  ]
};

const approvalWorkflowDetail: OperationsContinuityWorkflow = {
  ...approvalWorkflowSummary,
  brokerIntakeState: "Complete",
  securityMasterState: "Complete",
  ledgerPostingState: "Complete",
  reconciliationState: "Complete",
  approvalState: "Submitted",
  timeline: [
    {
      auditId: "audit-approval-1",
      occurredAtUtc: "2026-06-01T12:00:00Z",
      workflowId: "workflow-approval-1",
      fundAccountId: "fund-alpha",
      periodId: "2026-05",
      eventType: "approval-submitted",
      fromState: "ReconciliationActive",
      toState: "ApprovalPending",
      gate: "Approval",
      fromGateStatus: "InProgress",
      toGateStatus: "ReviewRequired",
      actor: "ops.controller",
      rationale: "Submitted for controller sign-off.",
      correlationId: "corr-approval-1",
      references: [],
      previousHash: "prev-hash",
      currentHash: "current-hash"
    }
  ],
  breakCases: [],
  ledgerPreview: null,
  approvals: [
    {
      approvalId: "approval-close-1",
      status: "Submitted",
      operator: "ops.operator",
      reviewer: "ops.controller",
      rationale: "Controller sign-off required before release.",
      submittedAtUtc: "2026-06-01T12:00:00Z",
      decidedAtUtc: null,
      evidenceLinks: [
        {
          evidenceId: "evidence-close-1",
          label: "Close packet",
          route: "/reporting/evidence?subject=workflow-approval-1",
          source: "operations-continuity",
          capturedAtUtc: "2026-06-01T12:00:00Z"
        }
      ]
    }
  ],
  reportPackReadiness: {
    isReady: true,
    reportPackId: "report-pack-2026-05",
    blockingReason: null,
    evidenceLinks: []
  },
  closeChecklist: [],
  closeReadiness: null,
  closePackage: null,
  accountingRecordSummary: null,
  evidenceLinks: [],
  blockers: []
};

const securityTrustSnapshot: SecurityMasterTrustSnapshot = {
  securityId: "sec-1",
  retrievedAtUtc: "2026-05-21T15:00:00Z",
  trustPosture: { tone: "Blocked", trustScore: 65, summary: "Trust is blocked by 1 open conflict.", openConflictCount: 1 },
  scheduleBook: {
    supportsCashflowSchedule: true,
    supportsFactorHistory: true,
    hasEconomicScheduleTerms: true,
    currency: "USD",
    currentFactor: 0.9,
    currentFactorDate: "2026-11-15",
    nextLifecycleDate: "2031-12-15",
    sourceSummary: "Schedule source EDM-123 is current.",
    summary: "Schedule book includes current cash-flow and factor evidence.",
    events: [
      {
        eventId: "sched-1-coupon",
        eventType: "Coupon",
        effectiveDate: "2026-05-15",
        payDate: "2026-05-15",
        accrualStartDate: "2025-11-15",
        accrualEndDate: "2026-05-15",
        expectedAmount: 26250,
        actualAmount: 26250,
        varianceAmount: 0,
        factorStart: 1,
        factorEnd: 1,
        currency: "USD",
        postingStatus: "Posted",
        sourceSystem: "golden-edm",
        sourceRecordId: "EDM-123",
        sourceAsOfUtc: "2026-05-21T14:00:00Z",
        sourceUpdatedBy: "workflow.bot",
        sourceReason: "Trustee schedule matched.",
        isDerivedFromEconomicTerms: true,
        isCurrentProjection: false
      },
      {
        eventId: "sched-1-principal",
        eventType: "Principal",
        effectiveDate: "2026-11-15",
        payDate: "2026-11-15",
        accrualStartDate: "2026-05-15",
        accrualEndDate: "2026-11-15",
        expectedAmount: 126250,
        actualAmount: null,
        varianceAmount: null,
        factorStart: 1,
        factorEnd: 0.9,
        currency: "USD",
        postingStatus: "Pending",
        sourceSystem: "golden-edm",
        sourceRecordId: "EDM-123",
        sourceAsOfUtc: "2026-05-21T14:00:00Z",
        sourceUpdatedBy: "workflow.bot",
        sourceReason: "Projected amortization row.",
        isDerivedFromEconomicTerms: true,
        isCurrentProjection: true
      }
    ],
    factorHistory: [],
    provenanceHistory: [
      {
        provenanceId: "schedule-source-1",
        category: "Schedule",
        summary: "Loaded from golden EDM schedule source.",
        effectiveDate: "2026-05-15",
        sourceSystem: "golden-edm",
        sourceRecordId: "EDM-123",
        sourceAsOfUtc: "2026-05-21T14:00:00Z",
        sourceUpdatedBy: "workflow.bot",
        sourceReason: "Trustee schedule matched.",
        streamVersion: 4,
        eventType: "SecurityAmended"
      }
    ]
  },
  openLotReadModel: {
    quantityModel: "FactorAdjustedFace",
    lotSize: 1,
    contractMultiplier: null,
    usesFaceValue: true,
    supportsFactorAdjustedExposure: true,
    requiresResolvedSecurityId: true,
    currentFactor: 0.9,
    currentFactorDate: "2026-11-15",
    asOfUtc: "2026-05-21T15:00:00Z",
    summary: "Open lots reconcile by factor-adjusted face for account scope Fund Alpha.",
    lots: [
      {
        securityId: "sec-1",
        portfolioId: "portfolio-alpha",
        runId: "run-42",
        accountScopeId: "acct-alpha",
        accountScopeDisplayName: "Fund Alpha - Main",
        vehicleScopeId: null,
        vehicleScopeDisplayName: null,
        lotId: "lot-1",
        symbol: "AAPL",
        tradeDate: "2026-04-20T14:30:00Z",
        settleDate: "2026-04-22T00:00:00Z",
        originalQuantity: 100000,
        currentQuantity: 95000,
        originalFace: 100000,
        currentFace: 95000,
        factorAdjustedQuantity: 85500,
        factorAdjustedFace: 85500,
        costBasis: 99000,
        entryPrice: 99,
        unrealizedPnl: 1250,
        isShort: false,
        currency: "USD",
        lotStatus: "Open",
        sourceSystem: "ledger",
        sourceRecordId: "LOT-1",
        asOfUtc: "2026-05-21T15:00:00Z",
        sourceUpdatedBy: "workflow.bot",
        sourceReason: "Latest paper ledger lot.",
        isLongTerm: false,
        notes: "Primary scoped lot."
      }
    ],
    provenanceHistory: [
      {
        provenanceId: "lot-source-1",
        runId: "run-42",
        portfolioId: "portfolio-alpha",
        accountScopeId: "acct-alpha",
        accountScopeDisplayName: "Fund Alpha - Main",
        sourceSystem: "ledger",
        sourceRecordId: "LOT-1",
        asOfUtc: "2026-05-21T15:00:00Z",
        summary: "Lot sourced from latest ledger read model."
      }
    ]
  }
};

const securityConflict: SecurityMasterConflict = {
  conflictId: "conflict-1",
  securityId: "sec-1",
  conflictKind: "IdentifierCollision",
  fieldPath: "identifiers.CUSIP",
  providerA: "Bloomberg",
  valueA: "sec-1",
  providerB: "Refinitiv",
  valueB: "sec-2",
  detectedAt: "2026-01-01T00:00:00Z",
  status: "Open"
};

const corporateActions: CorporateAction[] = [
  {
    corpActId: "ca-div-1",
    securityId: "sec-1",
    eventType: "Dividend",
    exDate: "2026-05-01T00:00:00Z",
    payDate: "2026-05-15T00:00:00Z",
    dividendPerShare: 0.24,
    currency: "USD",
    splitRatio: null,
    newSecurityId: null,
    distributionRatio: null,
    acquirerSecurityId: null,
    exchangeRatio: null,
    subscriptionPricePerShare: null,
    rightsPerShare: null,
    recordDate: null,
    lifecycleState: null,
    supersedesCorpActId: null,
    redemptionPricePercentOfPar: null,
    payload: null,
    payloadSchemaVersion: 1
  },
  {
    corpActId: "ca-split-1",
    securityId: "sec-1",
    eventType: "StockSplit",
    exDate: "2026-06-01T00:00:00Z",
    payDate: null,
    dividendPerShare: null,
    currency: null,
    splitRatio: 4,
    newSecurityId: null,
    distributionRatio: null,
    acquirerSecurityId: null,
    exchangeRatio: null,
    subscriptionPricePerShare: null,
    rightsPerShare: null,
    recordDate: null,
    lifecycleState: null,
    supersedesCorpActId: null,
    redemptionPricePercentOfPar: null,
    payload: null,
    payloadSchemaVersion: 1
  }
];

const manualJournalDraft: ManualJournalEntryDraft = {
  journalEntryId: "manual-je-1",
  status: "Draft",
  fundProfileId: "fund-alpha",
  ledgerBookId: "book-alpha",
  accountingBasis: "Primary",
  accountingDate: "2026-06-30",
  periodId: "2026-06",
  entityId: "entity-master",
  fundNodeId: "fund-alpha",
  currency: "USD",
  memo: "Manual close adjustment",
  preparedBy: "browser-user",
  createdAtUtc: "2026-06-30T00:00:00Z",
  updatedAtUtc: "2026-06-30T00:00:00Z",
  version: 1,
  lines: [
    { lineId: "line-debit", side: "Debit", amount: 100, currency: "USD", accountPath: "Assets:Cash", securityId: "11111111-1111-1111-1111-111111111111", securityDisplayName: "Microsoft Corp.", description: "Security-linked cash debit" },
    { lineId: "line-credit", side: "Credit", amount: 100, currency: "USD", accountPath: "Income:Interest", securityId: null, description: "Interest income credit" }
  ],
  evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
  evidenceAttachments: [
    {
      attachmentId: "source-doc-1",
      displayName: "Controller support package",
      evidenceKind: "SourceDocument",
      uri: "/api/workstation/evidence/subjects/accounting-record/manual-je-1",
      sourceSystem: "EvidenceVault",
      addedAtUtc: "2026-06-30T00:00:00Z",
      addedBy: "browser-user",
      lineId: "line-debit",
      description: null
    }
  ],
  validationIssues: [],
  totalDebits: 100,
  totalCredits: 100,
  imbalance: 0,
  approvalId: null,
  submittedAtUtc: null,
  submittedBy: null,
  entryType: "Distribution",
  treasuryContext: {
    effectiveDate: "2026-06-30",
    idempotencyKey: "browser:fund-alpha:distribution:manual-je-1",
    fundEventId: "fund-event:fund-alpha:distribution:20260630",
    fundEventType: "Distribution",
    capitalAccountId: "capital-account:fund-alpha:lp-1",
    investorId: "investor:lp-1",
    paymentIntentId: "payment:fund-alpha:distribution:manual-je-1",
    settlementReference: "settlement:fund-alpha:distribution:20260630"
  }
};

const manualJournalWorkbench: ManualJournalEntryWorkbench = {
  fundProfileId: "fund-alpha",
  ledgerBookId: "book-alpha",
  loadedAtUtc: "2026-06-30T00:00:00Z",
  ledgerBooks: [],
  chartOfAccounts: [
    { nodeId: "cash", path: "Assets:Cash", accountName: "Cash", accountType: "Asset", isArchived: false },
    { nodeId: "interest-income", path: "Income:Interest", accountName: "Interest Income", accountType: "Revenue", isArchived: false }
  ],
  drafts: [manualJournalDraft],
  auditTrail: [],
  privateCapitalActivity: {
    fundProfileId: "fund-alpha",
    ledgerBookId: "book-alpha",
    projectedAtUtc: "2026-06-30T00:00:00Z",
    fundEventCount: 1,
    capitalAccountCount: 1,
    submittedFundEventCount: 0,
    approvalQueueCount: 0,
    postedFundEventCount: 0,
    publishedReportOutputCount: 0,
    netCapitalActivity: -100,
    currency: "USD",
    fundEvents: [
      {
        fundEventId: "fund-event:fund-alpha:distribution:20260630",
        fundEventType: "Distribution",
        entryType: "Distribution",
        journalStatus: "Draft",
        journalEntryId: "manual-je-1",
        effectiveDate: "2026-06-30",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        currency: "USD",
        grossAmount: 100,
        netCapitalActivity: -100,
        memo: "Manual close adjustment",
        paymentIntentId: "payment:fund-alpha:distribution:manual-je-1",
        settlementReference: "settlement:fund-alpha:distribution:20260630",
        evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
        validationIssues: [],
        updatedAtUtc: "2026-06-30T00:00:00Z"
      }
    ],
    capitalAccounts: [
      {
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        currency: "USD",
        contributions: 0,
        distributions: 100,
        subscriptions: 0,
        redemptions: 0,
        managementFees: 0,
        netActivity: -100,
        fundEventCount: 1,
        lastEffectiveDate: "2026-06-30",
        lastFundEventType: "Distribution",
        fundEventIds: ["fund-event:fund-alpha:distribution:20260630"]
      }
    ],
    capitalAccountSubledgerEntries: [
      {
        subledgerEntryId: "capital-account-subledger:fund-event:fund-alpha:distribution:20260630",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        currency: "USD",
        fundEventId: "fund-event:fund-alpha:distribution:20260630",
        fundEventType: "Distribution",
        entryType: "Distribution",
        approvalState: "Draft",
        journalEntryId: "manual-je-1",
        effectiveDate: "2026-06-30",
        grossAmount: 100,
        netCapitalActivity: -100,
        runningNetActivity: -100,
        memo: "Manual close adjustment",
        evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
        validationIssues: [],
        updatedAtUtc: "2026-06-30T00:00:00Z"
      }
    ],
    ledgerImpacts: [
      {
        ledgerImpactId: "ledger-impact:fund-event:fund-alpha:distribution:20260630:manual-je-1",
        journalEntryId: "manual-je-1",
        fundEventId: "fund-event:fund-alpha:distribution:20260630",
        fundEventType: "Distribution",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        approvalState: "Draft",
        effectiveDate: "2026-06-30",
        currency: "USD",
        totalDebits: 100,
        totalCredits: 100,
        imbalance: 0,
        lineCount: 2,
        isBalanced: true,
        isPostingReady: false,
        evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
        lines: [
          {
            lineId: "line-debit",
            accountPath: "Equity:Distributions",
            side: "Debit",
            amount: 100,
            currency: "USD",
            entityId: null,
            securityId: null,
            securityDisplayName: null,
            evidenceLink: null
          },
          {
            lineId: "line-credit",
            accountPath: "Assets:Cash",
            side: "Credit",
            amount: 100,
            currency: "USD",
            entityId: null,
            securityId: null,
            securityDisplayName: null,
            evidenceLink: null
          }
        ],
        validationIssues: [
          {
            code: "manual-je.private-capital-ledger-impact-approval-pending",
            severity: "Warning",
            message: "Approval is pending.",
            targetId: "manual-je-1",
            suggestedAction: "Submit approval."
          }
        ]
      }
    ],
    reportOutputs: [
      {
        reportOutputId: "report-output:fund-event:fund-alpha:distribution:20260630:distributionnotice",
        reportOutputType: "DistributionNotice",
        displayName: "DistributionNotice for Distribution",
        reportRoute: "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
        reportOutputRoute: "/api/ledger/private-capital/report-output?fundProfileId=fund-alpha&reportOutputId=report-output%3Afund-event%3Afund-alpha%3Adistribution%3A20260630%3Adistributionnotice&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
        fundEventId: "fund-event:fund-alpha:distribution:20260630",
        fundEventType: "Distribution",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        approvalState: "Draft",
        effectiveDate: "2026-06-30",
        currency: "USD",
        netCapitalActivity: -100,
        evidenceLinkCount: 2,
        evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
        isReportReady: false,
        reportWorkflowState: "Draft",
        reportLineProvenanceCount: 1,
        validationIssues: [
          {
            code: "manual-je.private-capital-report-approval-pending",
            severity: "Warning",
            message: "Approval is pending.",
            targetId: "fund-event:fund-alpha:distribution:20260630",
            suggestedAction: "Submit approval."
          }
        ]
      }
    ],
    fundEventRecords: [
      {
        fundEventRecordId: "fund-event-ledger-record:fund-event:fund-alpha:distribution:20260630",
        fundEventId: "fund-event:fund-alpha:distribution:20260630",
        fundEventType: "Distribution",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        approvalState: "Draft",
        journalEntryId: "manual-je-1",
        effectiveDate: "2026-06-30",
        currency: "USD",
        grossAmount: 100,
        netCapitalActivity: -100,
        capitalAccountOpeningNetActivity: 0,
        capitalAccountEndingNetActivity: -100,
        memo: "Manual close adjustment",
        paymentIntentId: "payment:fund-alpha:distribution:manual-je-1",
        settlementReference: "settlement:fund-alpha:distribution:20260630",
        activityRoute: "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
        evidenceRoute: "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Adistribution%3A20260630/packet",
        approvalId: null,
        approvalRoute: null,
        isPosted: false,
        isPostingReady: false,
        isReportReady: false,
        isPublished: false,
        readiness: "ApprovalPending",
        readinessLabel: "Approval pending",
        readinessReason: "Submit the fund-event journal for approval before posting or stakeholder report output.",
        nextAction: "Submit approval",
        nextActionRoute: "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
        evidenceLinkCount: 2,
        capitalAccountSubledgerEntryCount: 1,
        ledgerImpactCount: 1,
        reportOutputCount: 1,
        validationIssueCount: 2,
        primaryReportOutputId: "report-output:fund-event:fund-alpha:distribution:20260630:distributionnotice",
        primaryReportOutputType: "DistributionNotice",
        primaryReportRoute: "/api/ledger/private-capital/report-output?fundProfileId=fund-alpha&reportOutputId=report-output%3Afund-event%3Afund-alpha%3Adistribution%3A20260630%3Adistributionnotice&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
        reportWorkflowState: "Draft",
        publicationManifestId: null,
        retainedManifestPath: null,
        reportLineProvenanceCount: 1,
        evidenceLinks: [
          "/api/workstation/evidence/subjects/accounting-record/manual-je-1",
          "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"
        ],
        evidenceCategories: [
          {
            categoryId: "source-support",
            label: "Source support",
            isReady: true,
            summary: "Source documents or retained evidence links support the fund event.",
            evidenceLinkCount: 2,
            evidenceLinks: [
              "/api/workstation/evidence/subjects/accounting-record/manual-je-1",
              "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"
            ],
            requiredEvidence: ["Source document or retained evidence link"]
          },
          {
            categoryId: "capital-account-subledger",
            label: "Capital-account subledger",
            isReady: true,
            summary: "Capital-account impact is represented in the subledger.",
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            requiredEvidence: ["Capital-account impact"]
          },
          {
            categoryId: "ledger-impact",
            label: "Ledger impact",
            isReady: false,
            summary: "Balanced ledger impact and line evidence are available for the fund event.",
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            requiredEvidence: ["Balanced ledger impact", "Ledger line evidence"]
          },
          {
            categoryId: "approval-state",
            label: "Approval state",
            isReady: false,
            summary: "Approval reference is missing for the fund event.",
            evidenceLinkCount: 0,
            evidenceLinks: [],
            requiredEvidence: ["Approval reference"]
          },
          {
            categoryId: "payment-intent",
            label: "Payment intent",
            isReady: true,
            summary: "Payment intent and settlement reference are captured.",
            evidenceLinkCount: 2,
            evidenceLinks: [
              "payment:fund-alpha:distribution:manual-je-1",
              "settlement:fund-alpha:distribution:20260630"
            ],
            requiredEvidence: ["Payment intent id", "Settlement reference"]
          },
          {
            categoryId: "cash-evidence",
            label: "Cash evidence",
            isReady: true,
            summary: "Payment intent payment:fund-alpha:distribution:manual-je-1 and settlement settlement:fund-alpha:distribution:20260630 have 1 retained cash evidence link(s); live execution remains deferred.",
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"],
            requiredEvidence: []
          },
          {
            categoryId: "report-output",
            label: "Report output",
            isReady: false,
            summary: "Governed report output is linked to the fund event.",
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            requiredEvidence: ["Governed report output"]
          }
        ],
        paymentIntentEvidence: {
          paymentIntentId: "payment:fund-alpha:distribution:manual-je-1",
          settlementReference: "settlement:fund-alpha:distribution:20260630",
          status: "SettlementMatched",
          isReady: true,
          direction: "Outflow",
          amount: 100,
          currency: "USD",
          effectiveDate: "2026-06-30",
          summary: "Payment intent payment:fund-alpha:distribution:manual-je-1 and settlement settlement:fund-alpha:distribution:20260630 have 1 retained cash evidence link(s); live execution remains deferred.",
          cashEvidenceLinkCount: 1,
          cashEvidenceLinks: ["/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"],
          requiredEvidence: [],
          evidenceRoute: "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Adistribution%3A20260630/packet"
        },
        fundEvent: {
          fundEventId: "fund-event:fund-alpha:distribution:20260630",
          fundEventType: "Distribution",
          entryType: "Distribution",
          journalStatus: "Draft",
          journalEntryId: "manual-je-1",
          effectiveDate: "2026-06-30",
          capitalAccountId: "capital-account:fund-alpha:lp-1",
          investorId: "investor:lp-1",
          currency: "USD",
          grossAmount: 100,
          netCapitalActivity: -100,
          memo: "Manual close adjustment",
          paymentIntentId: "payment:fund-alpha:distribution:manual-je-1",
          settlementReference: "settlement:fund-alpha:distribution:20260630",
          evidenceLinks: [
            "/api/workstation/evidence/subjects/accounting-record/manual-je-1",
            "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"
          ],
          validationIssues: [],
          updatedAtUtc: "2026-06-30T00:00:00Z"
        },
        capitalAccountSubledgerEntries: [
          {
            subledgerEntryId: "capital-account-subledger:fund-event:fund-alpha:distribution:20260630",
            capitalAccountId: "capital-account:fund-alpha:lp-1",
            investorId: "investor:lp-1",
            currency: "USD",
            fundEventId: "fund-event:fund-alpha:distribution:20260630",
            fundEventType: "Distribution",
            entryType: "Distribution",
            approvalState: "Draft",
            journalEntryId: "manual-je-1",
            effectiveDate: "2026-06-30",
            grossAmount: 100,
            netCapitalActivity: -100,
            runningNetActivity: -100,
            memo: "Manual close adjustment",
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            validationIssues: [],
            updatedAtUtc: "2026-06-30T00:00:00Z"
          }
        ],
        ledgerImpacts: [
          {
            ledgerImpactId: "ledger-impact:fund-event:fund-alpha:distribution:20260630:manual-je-1",
            journalEntryId: "manual-je-1",
            fundEventId: "fund-event:fund-alpha:distribution:20260630",
            fundEventType: "Distribution",
            capitalAccountId: "capital-account:fund-alpha:lp-1",
            investorId: "investor:lp-1",
            approvalState: "Draft",
            effectiveDate: "2026-06-30",
            currency: "USD",
            totalDebits: 100,
            totalCredits: 100,
            imbalance: 0,
            lineCount: 2,
            isBalanced: true,
            isPostingReady: false,
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            lines: [
              {
                lineId: "line-debit",
                accountPath: "Equity:Distributions",
                side: "Debit",
                amount: 100,
                currency: "USD",
                entityId: null,
                securityId: null,
                securityDisplayName: null,
                evidenceLink: null
              },
              {
                lineId: "line-credit",
                accountPath: "Assets:Cash",
                side: "Credit",
                amount: 100,
                currency: "USD",
                entityId: null,
                securityId: null,
                securityDisplayName: null,
                evidenceLink: null
              }
            ],
            validationIssues: [
              {
                code: "manual-je.private-capital-ledger-impact-approval-pending",
                severity: "Warning",
                message: "Approval is pending.",
                targetId: "manual-je-1",
                suggestedAction: "Submit approval."
              }
            ]
          }
        ],
        reportOutputs: [
          {
            reportOutputId: "report-output:fund-event:fund-alpha:distribution:20260630:distributionnotice",
            reportOutputType: "DistributionNotice",
            displayName: "DistributionNotice for Distribution",
            reportRoute: "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
            fundEventId: "fund-event:fund-alpha:distribution:20260630",
            fundEventType: "Distribution",
            capitalAccountId: "capital-account:fund-alpha:lp-1",
            investorId: "investor:lp-1",
            approvalState: "Draft",
            effectiveDate: "2026-06-30",
            currency: "USD",
            netCapitalActivity: -100,
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            isReportReady: false,
            reportWorkflowState: "Draft",
            reportLineProvenanceCount: 1,
            validationIssues: [
              {
                code: "manual-je.private-capital-report-approval-pending",
                severity: "Warning",
                message: "Approval is pending.",
                targetId: "fund-event:fund-alpha:distribution:20260630",
                suggestedAction: "Submit approval."
              }
            ]
          }
        ],
        validationIssues: [
          {
            code: "manual-je.private-capital-ledger-impact-approval-pending",
            severity: "Warning",
            message: "Approval is pending.",
            targetId: "manual-je-1",
            suggestedAction: "Submit approval."
          },
          {
            code: "manual-je.private-capital-report-approval-pending",
            severity: "Warning",
            message: "Approval is pending.",
            targetId: "fund-event:fund-alpha:distribution:20260630",
            suggestedAction: "Submit approval."
          }
        ]
      }
    ],
    capitalAccountSubledgers: [
      {
        subledgerId: "capital-account-subledger:capital-account:fund-alpha:lp-1:investor:lp-1:usd",
        fundProfileId: "fund-alpha",
        ledgerBookId: "book-alpha",
        projectedAtUtc: "2026-06-30T00:00:00Z",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        currency: "USD",
        activityRoute: "/api/ledger/private-capital/capital-account-subledger?fundProfileId=fund-alpha&ledgerBookId=book-alpha&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1&currency=USD",
        contributions: 0,
        distributions: 100,
        subscriptions: 0,
        redemptions: 0,
        managementFees: 0,
        openingNetActivity: 0,
        endingNetActivity: -100,
        netCapitalActivity: -100,
        fundEventCount: 1,
        approvalQueueCount: 0,
        postedFundEventCount: 0,
        publishedReportOutputCount: 0,
        evidenceLinkCount: 1,
        validationIssueCount: 2,
        firstEffectiveDate: "2026-06-30",
        lastEffectiveDate: "2026-06-30",
        lastFundEventType: "Distribution",
        evidenceLinks: [
          "/api/workstation/evidence/subjects/accounting-record/manual-je-1",
          "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"
        ],
        evidenceCategories: [
          {
            categoryId: "source-support",
            label: "Source support",
            isReady: true,
            summary: "Source support is retained for this capital account's fund events.",
            evidenceLinkCount: 2,
            evidenceLinks: [
              "/api/workstation/evidence/subjects/accounting-record/manual-je-1",
              "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"
            ],
            requiredEvidence: ["Source document or retained evidence link"]
          },
          {
            categoryId: "capital-account-subledger",
            label: "Capital-account subledger",
            isReady: true,
            summary: "Capital-account impacts are represented in the running subledger.",
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            requiredEvidence: ["Capital-account impact"]
          },
          {
            categoryId: "ledger-impact",
            label: "Ledger impact",
            isReady: false,
            summary: "Ledger impacts are linked to this capital account.",
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            requiredEvidence: ["Balanced ledger impact", "Ledger line evidence"]
          },
          {
            categoryId: "approval-state",
            label: "Approval state",
            isReady: false,
            summary: "Approval references are missing for this capital account.",
            evidenceLinkCount: 0,
            evidenceLinks: [],
            requiredEvidence: ["Approval reference"]
          },
          {
            categoryId: "payment-intent",
            label: "Payment intent",
            isReady: true,
            summary: "Payment intent and settlement reference are captured.",
            evidenceLinkCount: 2,
            evidenceLinks: [
              "payment:fund-alpha:distribution:manual-je-1",
              "settlement:fund-alpha:distribution:20260630"
            ],
            requiredEvidence: ["Payment intent id", "Settlement reference"]
          },
          {
            categoryId: "cash-evidence",
            label: "Cash evidence",
            isReady: true,
            summary: "1 payment intent(s), 1 settlement reference(s), and 1 retained cash evidence link(s) support this subledger; live execution remains deferred.",
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"],
            requiredEvidence: []
          },
          {
            categoryId: "report-output",
            label: "Report output",
            isReady: false,
            summary: "Governed report outputs are linked to this capital account.",
            evidenceLinkCount: 1,
            evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/manual-je-1"],
            requiredEvidence: ["Governed report output"]
          }
        ],
        paymentIntentEvidence: {
          paymentIntentId: "payment:fund-alpha:distribution:manual-je-1",
          settlementReference: "settlement:fund-alpha:distribution:20260630",
          status: "SettlementMatched",
          isReady: true,
          direction: "Outflow",
          amount: 100,
          currency: "USD",
          effectiveDate: "2026-06-30",
          summary: "1 payment intent(s), 1 settlement reference(s), and 1 retained cash evidence link(s) support this subledger; live execution remains deferred.",
          cashEvidenceLinkCount: 1,
          cashEvidenceLinks: ["/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"],
          requiredEvidence: [],
          evidenceRoute: "/api/ledger/private-capital/capital-account-subledger?fundProfileId=fund-alpha&ledgerBookId=book-alpha&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1&currency=USD"
        },
        capitalAccount: null,
        fundEventRecords: [],
        subledgerEntries: [],
        ledgerImpacts: [],
        reportOutputs: [],
        validationIssues: [
          {
            code: "manual-je.private-capital-ledger-impact-approval-pending",
            severity: "Warning",
            message: "Approval is pending.",
            targetId: "manual-je-1",
            suggestedAction: "Submit approval."
          },
          {
            code: "manual-je.private-capital-report-approval-pending",
            severity: "Warning",
            message: "Approval is pending.",
            targetId: "fund-event:fund-alpha:distribution:20260630",
            suggestedAction: "Submit approval."
          }
        ]
      }
    ],
    paymentIntents: [
      {
        paymentIntentId: "payment:fund-alpha:distribution:manual-je-1",
        settlementReference: "settlement:fund-alpha:distribution:20260630",
        fundProfileId: "fund-alpha",
        ledgerBookId: "book-alpha",
        fundEventId: "fund-event:fund-alpha:distribution:20260630",
        journalEntryId: "manual-je-1",
        requester: "ops-user",
        requestedAtUtc: "2026-06-30T00:00:00Z",
        status: "ApprovalPending",
        statusLabel: "Approval pending",
        readinessReason: "Requester and expected movement are captured, but controller approval is not complete.",
        executionDeferredReason: "Full payment execution is explicitly deferred in v0.18; this layer only retains intent, control, cash-evidence, reconciliation, and audit history before any bank-side instruction.",
        expectedCashMovement: {
          paymentIntentId: "payment:fund-alpha:distribution:manual-je-1",
          direction: "Outflow",
          amount: 100,
          currency: "USD",
          effectiveDate: "2026-06-30",
          settlementReference: "settlement:fund-alpha:distribution:20260630",
          fundEventId: "fund-event:fund-alpha:distribution:20260630",
          fundEventType: "Distribution",
          capitalAccountId: "capital-account:fund-alpha:lp-1",
          investorId: "investor:lp-1",
          purpose: "Distribution for Fund Alpha LP",
          payee: "investor:lp-1",
          accountScope: "fund:fund-alpha / book:book-alpha / capital-account:fund-alpha:lp-1 / investor:lp-1",
          businessPurpose: "Distribution for Fund Alpha LP",
          approvalPolicy: "Controller approval pending before execution-deferred reliance",
          sourceEvidenceLinks: [
            "/api/workstation/evidence/subjects/accounting-record/manual-je",
            "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"
          ]
        },
        evidenceRoute: "/api/workstation/evidence/subjects/payment-intent/payment%3Afund-alpha%3Adistribution%3Amanual-je-1/packet",
        workbenchRoute: "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&paymentIntentId=payment%3Afund-alpha%3Adistribution%3Amanual-je-1",
        approvalChain: [
          { sequence: 1, role: "Requester", actor: "ops-user", status: "Requested", decidedAtUtc: "2026-06-30T00:00:00Z", evidenceRoute: "/api/ledger/private-capital/activity?fundProfileId=fund-alpha" },
          { sequence: 2, role: "Controller approval", actor: "controller", status: "Pending", decidedAtUtc: null, evidenceRoute: null }
        ],
        bankEvidence: [
          {
            evidenceId: "retained-cash-evidence:distribution",
            evidenceKind: "RetainedCashEvidence",
            status: "Retained",
            summary: "Retained wire evidence supports the expected distribution cash movement.",
            amount: 100,
            currency: "USD",
            effectiveDate: "2026-06-30",
            recordedAtUtc: "2026-06-30T00:00:00Z",
            externalRef: "settlement:fund-alpha:distribution:20260630",
            recordedBy: "cash-ops@example.com",
            evidenceRoute: "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"
          }
        ],
        reconciliationLinks: [
          {
            linkId: "reconciliation:distribution",
            status: "Ready",
            summary: "Cash evidence is linked to reconciliation review.",
            evidenceRoute: "/api/reconciliation/runs/distribution"
          }
        ],
        auditHistory: [
          {
            auditEventId: "payment-intent-requested:manual-je-1",
            recordedAtUtc: "2026-06-30T00:00:00Z",
            actor: "ops-user",
            action: "payment-intent.requested",
            summary: "Payment intent was requested.",
            evidenceLinks: ["/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"]
          },
          {
            auditEventId: "payment-intent-execution-deferred:manual-je-1",
            recordedAtUtc: "2026-06-30T00:00:00Z",
            actor: "system",
            action: "payment-intent.execution-deferred",
            summary: "Payment execution remains deferred.",
            evidenceLinks: []
          }
        ]
      }
    ],
    validationIssues: []
  }
};

async function renderAccountingScreen(
  screenData: AccountingWorkspaceResponse = data,
  initialEntry = "/accounting"
) {
  const result = renderWithRouter(<AccountingScreen data={screenData} />, { initialEntries: [initialEntry] });
  await waitForAsyncEffects();
  return result;
}

function successfulReconciliationCaseworkOperation(
  item: ReconciliationBreakQueueItem
): ReconciliationCaseworkOperationResult {
  return {
    transitionStatus: "Succeeded",
    item,
    outcome: buildSuccessfulVerifiedOperationOutcome({
      operationId: `reconciliation-casework:${item.breakId}`,
      operationKind: "reconciliation.casework.assign",
      startedAtUtc: "2026-01-01T00:05:00Z",
      completedAtUtc: "2026-01-01T00:05:00Z",
      correlationId: `assign:${item.breakId}`
    }),
    error: null,
    errorCode: null,
    validationIssues: []
  };
}

function AccountingLocationProbe({ onChange }: { onChange: (search: string) => void }) {
  const location = useLocation();

  useEffect(() => {
    onChange(location.search);
  }, [location.search, onChange]);

  return null;
}

function AccountingRouteProbe() {
  const location = useLocation();
  return <output aria-label="Accounting route">{location.pathname}{location.search}{location.hash}</output>;
}

function AccountingHistoryProbe() {
  const navigate = useNavigate();
  return <>
    <AccountingRouteProbe />
    <button type="button" onClick={() => navigate(-1)}>History back</button>
    <button type="button" onClick={() => navigate(1)}>History forward</button>
  </>;
}

async function renderAccountingScreenWithLocation(
  screenData: AccountingWorkspaceResponse = data,
  initialEntry = "/accounting"
) {
  const onLocationChange = vi.fn();
  const result = renderWithRouter(
    <>
      <AccountingScreen data={screenData} />
      <AccountingLocationProbe onChange={onLocationChange} />
    </>,
    { initialEntries: [initialEntry] }
  );
  await waitForAsyncEffects();
  return { ...result, onLocationChange };
}

const SECURITY_MASTER_SEARCH_TIMEOUT_MS = 4_000;
const defaultSearchSecuritiesImplementation = vi.mocked(api.searchSecurities).getMockImplementation();

function enterAppleSecuritySearch() {
  fireEvent.change(screen.getByPlaceholderText("Search securities…"), {
    target: { value: "AAPL" }
  });
}

function findAppleSecuritySearchRow() {
  return screen.findByRole(
    "row",
    { name: "Open identity drill-in for Apple Inc." },
    { timeout: SECURITY_MASTER_SEARCH_TIMEOUT_MS }
  );
}

function linkedSecurityIdentity(securityId: string, displayName = securityId): SecurityIdentityDrillIn {
  return { securityId, displayName, assetClass: "Equity", status: "Active", version: 1, effectiveFrom: "2026-01-01", effectiveTo: null, identifiers: [], aliases: [] };
}

function inspectorCase(item: ReconciliationBreakQueueItem): ReconciliationBreakQueueItem {
  const active = item.status !== "Resolved" && item.status !== "Dismissed";
  return { ...item, version: item.version ?? 1, rootCauseCode: item.rootCauseCode ?? "BrokerCashTiming",
    resolutionCode: item.resolutionCode ?? "EvidenceAccepted", permittedCommands: item.permittedCommands ?? [
    { action: "Resolve", enabled: active, disabledReason: active ? null : "This case is already resolved or dismissed." },
    { action: "Assign", enabled: active, disabledReason: active ? null : "This case is read only until reopened." },
    { action: "Dismiss", enabled: active, disabledReason: active ? null : "This case is already resolved or dismissed." }
  ] };
}

describe("AccountingScreen", () => {
  beforeEach(() => {
    window.localStorage.clear();
    vi.mocked(api.getReconciliationBreakDetail).mockReset().mockImplementation(async (id) => {
      const queueRead = vi.mocked(api.getReconciliationBreakQueue).mock.results.at(-1)?.value;
      const queue: ReconciliationBreakQueueItem[] = queueRead ? await queueRead : data.breakQueue;
      const item = queue.find((entry) => entry.breakId === id) ?? data.breakQueue.find((entry) => entry.breakId === id);
      if (!item) throw new Error("Case not available in this scope.");
      return inspectorCase(item);
    });
    vi.mocked(api.getReconciliationBreakAudit).mockResolvedValue([]);
    vi.mocked(recurringJournalsApi.getRecurringJournalQueue).mockReset()
      .mockImplementation(async (scope) => ({ ...scope, occurrences: [] }));
    const searchSecurities = vi.mocked(api.searchSecurities);
    searchSecurities.mockReset();
    if (defaultSearchSecuritiesImplementation) {
      searchSecurities.mockImplementation(defaultSearchSecuritiesImplementation);
    }
  });

  it("states on the open-breaks card how many breaks are new since the operator's last visit (C3)", async () => {
    const baseline = "2025-12-31T00:00:00Z";
    resetSinceLastVisitCache();
    window.sessionStorage.clear();
    vi.mocked(getOperatorSurfaceVisit).mockResolvedValueOnce({ surface: "reconciliation-breaks", previousVisitAt: baseline, visitedAt: null });
    vi.mocked(recordOperatorSurfaceVisit).mockClear();
    try {
      await renderAccountingScreen({
        ...data,
        metrics: [{ id: "breaks", label: "Open breaks", value: "2", delta: "+1", tone: "warning" }, ...data.metrics.slice(1)]
      });
      const expected = data.breakQueue.filter((item) => Date.parse(item.detectedAt) > Date.parse(baseline)).length;
      const strip = screen.getByLabelText("Accounting headline metrics");
      expect(await within(strip).findByText(`${expected} new since your last visit`)).toBeInTheDocument();
      expect(within(strip).queryByText("+1")).not.toBeInTheDocument();
      // The Accounting landing reads the break-queue baseline; only opening the queue records a visit.
      expect(recordOperatorSurfaceVisit).not.toHaveBeenCalled();
    } finally {
      window.sessionStorage.clear();
      resetSinceLastVisitCache();
    }
  });

  it("loads only the External GL request lane on its dedicated route", async () => {
    vi.clearAllMocks();

    await renderAccountingScreen(data, "/accounting/reconciliation/external-gl");

    await waitFor(() => expect(api.getAccountingSystemProviders).toHaveBeenCalledTimes(1));
    expect(api.getLatestAccountingSystemImport).toHaveBeenCalledTimes(1);
    expect(api.getLatestAccountingSystemReconciliation).toHaveBeenCalledTimes(1);
    expect(api.getAccountingSystemMappingProfiles).toHaveBeenCalledTimes(1);
    expect(api.listAccountingSystemExportPackages).not.toHaveBeenCalled();
    expect(api.getAccountingConfiguration).not.toHaveBeenCalled();
    expect(api.getFinancialRecordExplorer).not.toHaveBeenCalled();
    expect(api.getManualJournalEntryWorkbench).not.toHaveBeenCalled();
    expect(api.getCapitalAccountWorkbench).not.toHaveBeenCalled();
    expect(api.getOperationsContinuityWorkflows).not.toHaveBeenCalled();
    expect(api.getFinancialOperationsCommandCenter).not.toHaveBeenCalled();
    expect(api.getRunTrialBalance).not.toHaveBeenCalled();
  });

  it("renders actionable Accounting loading work while workspace data loads", async () => {
    renderWithRouter(<AccountingScreen data={null} />, { initialEntries: ["/accounting/reconciliation"] });
    await waitForAsyncEffects();

    expect(screen.getByRole("status", { name: "Loading Accounting" })).toHaveTextContent(
      "Waiting for ledger, reconciliation, cash-flow, and Security Master summaries"
    );
    expect(screen.getByRole("group", { name: "Route /accounting/reconciliation" })).toBeInTheDocument();
    expect(screen.getByRole("group", { name: "Task mode Reconciliation Casework" })).toBeInTheDocument();
    expect(screen.getByText("Ledger and reconciliation")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open Accounting operations continuity while Accounting loads" })).toHaveAttribute(
      "href",
      "/accounting/operations-continuity"
    );
    expect(screen.getByRole("link", { name: "Open Data provider health while Accounting loads" })).toHaveAttribute(
      "href",
      "/data/providers"
    );
  });

  it("transitions from Accounting bootstrap loading to loaded content without changing hook order", async () => {
    const { rerender } = renderWithRouter(<AccountingScreen data={null} />, { initialEntries: ["/accounting"] });
    await waitForAsyncEffects();

    expect(screen.getByRole("status", { name: "Loading Accounting" })).toBeInTheDocument();

    rerender(
      <TestMemoryRouter initialEntries={["/accounting"]}>
        <AccountingScreen data={data} />
      </TestMemoryRouter>
    );
    await waitForAsyncEffects();

    expect(screen.getByRole("region", { name: "Accounting workbench context" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Accounting today", level: 2 })).toBeInTheDocument();
    expect(screen.queryByRole("navigation", { name: "Accounting task modes" })).not.toBeInTheDocument();
  });

  it("presents control-center scope as aggregate metadata instead of inert filters", async () => {
    // The control center lives in the Posture section, which `showPosture` gates off unless the
    // route names it — see `accountingSectionHashVisibility` in the task-mode view model. Without
    // the hash the section never renders, so the assertions below cannot find it.
    await renderAccountingScreen({
      ...data,
      controlCenter: {
        closeReadiness: "ReviewRequired",
        portfolioFilterOptions: ["all-portfolios", "equity"],
        accountFilterOptions: ["fund-alpha"],
        blockerSeverityDistribution: [],
        agingCurves: [],
        ownerWorkload: [],
        slaBreachCount: 1,
        trendSnapshots: [],
        drillLinks: [],
        alerts: []
      }
    }, "/accounting#accounting-posture");

    const controlCenter = screen.getByRole("region", { name: "Operations control center" });
    expect(within(controlCenter).getByText("Portfolio coverage")).toBeInTheDocument();
    expect(controlCenter).toHaveTextContent("all-portfolios, equity");
    expect(within(controlCenter).getByText("Account coverage")).toBeInTheDocument();
    expect(controlCenter).toHaveTextContent("fund-alpha");
    expect(screen.queryByRole("combobox", { name: /portfolio filter/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("combobox", { name: /account filter/i })).not.toBeInTheDocument();
    expect(screen.getByText(/does not present a selector until the service supplies per-scope measures/i)).toBeInTheDocument();
  });

  it("renders Accounting Rules Studio details and shared dry-run previews", async () => {
    const generatedPostings: GeneratedPostingLine[] = [
      {
        lineId: "generated-investment",
        accountPath: "1200.Investments",
        side: "Debit",
        amountFormulaId: "formula-source",
        amount: 250000,
        currency: "USD",
        dimensions: {
          fundId: "fund-alpha",
          instrumentId: "AAPL"
        },
        description: "Debit investment cost."
      },
      {
        lineId: "generated-cash",
        accountPath: "1000.Cash",
        side: "Credit",
        amountFormulaId: "formula-source",
        amount: 250000,
        currency: "USD",
        dimensions: {
          fundId: "fund-alpha",
          counterpartyId: "cp-001"
        },
        description: "Credit cash settlement."
      }
    ];
    const workspace: AccountingConfigurationWorkspace = {
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      status: "Draft",
      configurationVersion: "v4",
      updatedAtUtc: "2026-06-30T12:00:00Z",
      ledgerBooks: [{
        ledgerBookId: "book-primary",
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "entity-master",
        fundStructureNodeKind: "Entity",
        displayName: "Primary book",
        baseCurrency: "USD",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-06-30T12:00:00Z",
        description: "Primary accounting book.",
        accountingBasis: "Gaap",
        accountingPolicyId: "policy-gaap",
        accountingPolicyVersion: "2026.06"
      }],
      chartOfAccounts: [
        {
          nodeId: "coa-cash",
          path: "1000.Cash",
          accountName: "Cash",
          accountType: "Asset",
          parentPath: null,
          isArchived: false
        },
        {
          nodeId: "coa-investment",
          path: "1200.Investments",
          accountName: "Investments",
          accountType: "Asset",
          parentPath: null,
          isArchived: false
        }
      ],
      journalTemplates: [{
        templateId: "template-trade-buy",
        displayName: "Trade buy settlement",
        description: "Balanced trade settlement posting.",
        isArchived: false,
        version: "v2",
        lines: [
          {
            lineId: "line-investment",
            accountPath: "1200.Investments",
            side: "Debit",
            amount: 250000,
            currency: "USD",
            description: "Investment cost"
          },
          {
            lineId: "line-cash",
            accountPath: "1000.Cash",
            side: "Credit",
            amount: 250000,
            currency: "USD",
            description: "Cash settlement"
          }
        ]
      }],
      postingRules: [{
        ruleId: "rule-trade-buy",
        displayName: "Trade buy posting",
        sourceEventType: "TradeExecuted",
        templateId: "template-trade-buy",
        ruleVersion: "v3",
        isArchived: false,
        description: "Generate trade buy settlement postings.",
        effectiveFrom: "2026-01-01",
        effectiveTo: "2026-12-31",
        priority: 10,
        scope: {
          fundId: "fund-alpha",
          entityId: "entity-master",
          strategyId: "strategy-long-only",
          counterpartyId: "cp-001",
          externalGlDimensions: {
            class: "FundAlpha"
          }
        },
        conditions: [{
          conditionId: "cond-event",
          field: "event.kind",
          operator: "Equals",
          value: "TradeExecuted",
          isRequired: true,
          description: "Only trade events use this rule."
        }],
        conditionGroups: [{
          groupId: "group-trade-source",
          operator: "Any",
          isRequired: true,
          description: "Allow broker or operations source evidence.",
          conditions: [
            {
              conditionId: "cond-broker-source",
              field: "event.source",
              operator: "Equals",
              value: "Broker",
              isRequired: false,
              description: "Broker feed."
            },
            {
              conditionId: "cond-ops-source",
              field: "event.source",
              operator: "Equals",
              value: "Operations",
              isRequired: false,
              description: "Operations upload."
            }
          ]
        }],
        formulas: [{
          formulaId: "formula-source",
          kind: "SourceAmount",
          value: 250000,
          currency: "USD",
          description: "Use source trade amount."
        }],
        allocations: [{
          allocationRuleId: "alloc-strategy",
          basis: "StrategyWeight",
          weight: 1,
          formulaId: "formula-source",
          targetDimensions: {
            sleeveId: "sleeve-core",
            strategyId: "strategy-long-only"
          },
          description: "Allocate to the core strategy sleeve."
        }],
        generatedPostings,
        versions: [{
          version: "v3",
          createdAtUtc: "2026-06-15T10:00:00Z",
          createdBy: "controller",
          changeSummary: "Added counterparty scope and generated postings.",
          promotionApproval: null,
          evidenceLinks: ["evidence://rule/v3"]
        }],
        promotionApproval: null,
        requiresPromotionApproval: true
      }],
      validationIssues: [],
      auditTrail: [],
      ruleTestCases: [{
        testCaseId: "rule-test-trade-buy-saved",
        displayName: "Saved trade buy regression",
        request: {
          fundProfileId: "fund-alpha",
          ledgerBookId: "book-primary",
          sourceEventType: "TradeExecuted",
          eventAmount: 250000,
          currency: "USD",
          effectiveDate: "2026-06-30",
          actor: "controller",
          dimensions: {
            fundId: "fund-alpha",
            entityId: "entity-master",
            counterpartyId: "cp-001"
          },
          counterpartyId: "cp-001"
        },
        expectedRuleId: "rule-trade-buy",
        expectedRuleVersion: "v3",
        expectBalancedPosting: true,
        expectedIssueCodes: [],
        expectedGeneratedPostingLines: generatedPostings
      }]
    };
    const dryRunResult: RuleDryRunResult = {
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      sourceEventType: "TradeExecuted",
      effectiveDate: "2026-01-01",
      eventAmount: 250000,
      currency: "USD",
      isPostingBalanced: true,
      selectedRuleId: "rule-trade-buy",
      ruleMatches: [{
        ruleId: "rule-trade-buy",
        displayName: "Trade buy posting",
        ruleVersion: "v3",
        priority: 10,
        isMatched: true,
        explanations: ["Effective date and source event predicates matched."],
        validationIssues: []
      }],
      generatedLines: [
        {
          accountPath: "1200.Investments",
          accountName: "Investments",
          side: "Debit",
          amount: 250000,
          currency: "USD",
          description: "Debit investment cost."
        },
        {
          accountPath: "1000.Cash",
          accountName: "Cash",
          side: "Credit",
          amount: 250000,
          currency: "USD",
          description: "Credit cash settlement."
        }
      ],
      generatedPostingLines: requirePresent(requireFirst(workspace.postingRules, "workspace.postingRules").generatedPostings, "postingRules[0].generatedPostings"),
      validationIssues: []
    };
    const journalCandidateResult: PostingRuleJournalCandidateResult = {
      resolvedAccounts: [
        { lineId: "generated-investment", accountPath: "1200.Investments", chartAccountNodeId: "coa-investment",
          accountName: "Investments", accountType: "Asset", financialAccountId: "custody-alpha",
          symbol: "AAPL", configuredSymbol: "aapl", debit: "250000.0000", credit: "0", currency: "USD" },
        { lineId: "generated-cash", accountPath: "1000.Cash", chartAccountNodeId: "coa-cash",
          accountName: "Cash", accountType: "Asset", financialAccountId: "cash-alpha",
          debit: 0, credit: 250000, currency: "USD" }
      ],
      dryRunResult,
      selectedRuleId: "rule-trade-buy",
      selectedRuleVersion: "v3",
      generatedPostingLines: requirePresent(requireFirst(workspace.postingRules, "workspace.postingRules").generatedPostings, "postingRules[0].generatedPostings"),
      postingCommand: {
        commandId: "00000000-0000-4000-8000-000000000101",
        aggregateId: "00000000-0000-4000-8000-000000000102",
        periodId: "00000000-0000-4000-8000-000000000103",
        effectiveDate: "2026-01-01",
        postingDate: "2026-06-30T12:10:00Z",
        idempotencyKey: "posting-candidate-rule-trade-buy",
        intent: "Originating",
        sourceEventId: "00000000-0000-4000-8000-000000000104",
        correlationId: "00000000-0000-4000-8000-000000000105",
        sourceEventType: "TradeExecuted",
        treasuryContext: null,
        approvalState: "Pending",
        approvalId: "approval-rule-trade-buy",
        evidence: [{
          evidenceId: "evidence-rule-trade-buy",
          uri: "browser://accounting/rules-studio/dry-run/rule-trade-buy",
          kind: "Source",
          sourceSystem: "Meridian",
          retainedAtUtc: "2026-06-30T12:10:00Z",
          retainedBy: "browser-accounting-operator",
          subjectId: "rule-trade-buy",
          contentHash: null,
          description: "Rules Studio dry-run evidence."
        }],
        actionOrigin: "HumanOperator"
      },
      journalEntryId: "00000000-0000-4000-8000-000000000106",
      totalDebits: 250000,
      totalCredits: 250000,
      imbalance: 0,
      isBalanced: true,
      hasBlockingIssues: false,
      canSubmitForApproval: true,
      canPostWithoutAdditionalApproval: false,
      evidenceLinks: [
        "browser://accounting/rules-studio/dry-run/rule-trade-buy",
        "browser://accounting/rules-studio/journal-candidate/rule-trade-buy/00000000-0000-4000-8000-000000000105"
      ],
      issues: [{
        code: "ApprovalRequired",
        severity: "Info",
        message: "Posting command remains pending until journal lifecycle approval.",
        blocksCandidate: false,
        targetId: "rule-trade-buy",
        suggestedAction: "Submit the generated journal draft through lifecycle approval."
      }]
    };
    const ruleTestSuite = {
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      executedAtUtc: "2026-06-30T12:05:00Z",
      actor: "browser-accounting-operator",
      totalCount: 1,
      passedCount: 1,
      failedCount: 0,
      results: [
        {
          testCaseId: "rule-test-rule-trade-buy",
          displayName: "Saved trade buy regression",
          passed: true,
          dryRunResult,
          assertionIssues: []
        }
      ]
    };
    const savedWorkspace: AccountingConfigurationWorkspace = {
      ...workspace,
      ruleTestCases: [
        ...(workspace.ruleTestCases ?? []),
        {
          testCaseId: "rule-test-rule-trade-buy",
          displayName: "Trade buy posting retained dry-run regression",
          request: {
            fundProfileId: "fund-alpha",
            ledgerBookId: "book-primary",
            sourceEventType: "TradeExecuted",
            eventAmount: 250000,
            currency: "USD",
            effectiveDate: "2026-01-01",
            actor: "browser-accounting-operator",
            dimensions: {
              fundId: "fund-alpha",
              entityId: "entity-master",
              strategyId: "strategy-long-only",
              counterpartyId: "cp-001"
            },
            counterpartyId: "cp-001",
            correlationId: "browser-accounting-rule-test-rule-trade-buy"
          },
          expectedRuleId: "rule-trade-buy",
          expectedRuleVersion: "v3",
          expectBalancedPosting: true,
          expectedIssueCodes: [],
          expectedGeneratedPostingLines: workspace.postingRules[0].generatedPostings,
          evidenceLinks: [
            "browser://accounting/rules-studio/dry-run/rule-trade-buy",
            "browser://accounting/rules-studio/test-case/rule-trade-buy"
          ]
        }
      ]
    };
    const approvedWorkspace: AccountingConfigurationWorkspace = {
      ...workspace,
      postingRules: [{
        ...workspace.postingRules[0],
        promotionApproval: {
          approvalId: "browser-approval-rule-trade-buy-v3",
          requestedBy: "controller",
          requestedAtUtc: "2026-06-15T10:00:00Z",
          approvalState: "Approved",
          approvedBy: "browser-accounting-operator",
          approvedAtUtc: "2026-06-30T12:03:00Z",
          notes: "Approved Trade buy posting v3 from Accounting Rules Studio.",
          evidenceLinks: ["browser://accounting/rules-studio/promotion-review/rule-trade-buy/v3"]
        },
        versions: [{
          ...workspace.postingRules[0].versions![0],
          promotionApproval: {
            approvalId: "browser-approval-rule-trade-buy-v3",
            requestedBy: "controller",
            requestedAtUtc: "2026-06-15T10:00:00Z",
            approvalState: "Approved",
            approvedBy: "browser-accounting-operator",
            approvedAtUtc: "2026-06-30T12:03:00Z",
            notes: "Approved Trade buy posting v3 from Accounting Rules Studio.",
            evidenceLinks: ["browser://accounting/rules-studio/promotion-review/rule-trade-buy/v3"]
          },
          evidenceLinks: [
            "evidence://rule/v3",
            "browser://accounting/rules-studio/promotion-review/rule-trade-buy/v3"
          ]
        }]
      }]
    };
    const productionReadiness: AccountingProductionReadiness = {
      generatedAtUtc: "2026-06-30T12:15:00Z",
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      status: "ReviewRequired",
      score: 78,
      externalGlProviderCount: 3,
      certifiedExternalGlMappingProfileCount: 1,
      externalGlLivePostingEnabled: false,
      criticalIssueCount: 0,
      warningIssueCount: 1,
      ledgerBookRollout: {
        generatedAtUtc: "2026-06-30T12:15:00Z",
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "entity-master",
        fundStructureNodeKind: "Entity",
        accountingBasis: "Gaap",
        books: [],
        issues: [],
        isReady: true,
        criticalIssueCount: 0,
        warningIssueCount: 0,
        bookCount: 1,
        openPeriodCount: 1
      },
      rulesStudioSummary: workspace.rulesStudio?.summary ?? null,
      ledgerBookWorkflows: {
        ledgerBookId: "book-primary",
        postingRulesLedgerBookNativeCertified: true,
        journalLifecycleLedgerBookNativeCertified: true,
        closeReportingLedgerBookNativeCertified: false,
        externalGlLedgerBookNativeCertified: false,
        reconciliationLedgerBookNativeCertified: false,
        directLendingLedgerBookNativeCertified: false,
        strategyLedgerReadLedgerBookNativeCertified: false,
        evidenceReferences: ["evidence://ledger-book/book-primary/workflow-certification"],
        completedControlCount: 4,
        requiredControlCount: 9,
        hasLedgerBookScope: true,
        hasRetainedEvidence: true,
        hasLedgerBookScopedEvidence: true
      },
      dimensionalReporting: {
        ledgerBookId: "book-primary",
        periodReportDimensionQueriesCertified: true,
        crossPeriodReportDimensionQueriesCertified: false,
        journalQueryDimensionFiltersCertified: true,
        externalExportDimensionMappingCertified: false,
        ledgerLineDimensionsPersistedCertified: false,
        trialBalanceDimensionFiltersCertified: false,
        reportPackageDimensionProvenanceCertified: false,
        evidenceReferences: ["evidence://ledger-book/book-primary/dimensions/reporting"],
        completedControlCount: 4,
        requiredControlCount: 9,
        hasLedgerBookScope: true,
        hasRetainedEvidence: true,
        hasLedgerBookScopedEvidence: true
      },
      tenantAdministration: {
        tenantId: "tenant-alpha",
        companyId: "company-alpha",
        tenantScopeConfigured: true,
        adminRoleProfileConfigured: true,
        scopedAccessPoliciesConfigured: true,
        reportingGroupsConfigured: false,
        accountingAdminSurfaceConfigured: false,
        browserAccountingAdminSurfaceConfigured: false,
        wpfAccountingAdminSurfaceConfigured: false,
        chartAdministrationStudioConfigured: false,
        ruleTestPromotionStudioConfigured: false,
        closeSetupStudioConfigured: false,
        providerMappingStudioConfigured: false,
        tenantCompanyReportGroupSetupStudioConfigured: false,
        auditReviewToolingConfigured: false,
        bulkImportExportSafeguardsConfigured: false,
        performanceValidationConfigured: false,
        disasterRecoveryRunbookConfigured: false,
        ledgerBookAdministrationStudioConfigured: false,
        postingRuleAuthoringStudioConfigured: false,
        approvalQueueStudioConfigured: false,
        dimensionMappingStudioConfigured: false,
        implementationSandboxConfigured: false,
        evidenceReferences: ["evidence://tenant-admin/gap"],
        completedControlCount: 5,
        requiredControlCount: 23,
        hasTenantScope: true,
        hasCompanyScope: true,
        hasRetainedEvidence: true
      },
      productionGaps: [
        {
          code: "multi-ledger-native-workflows",
          label: "Configurable multi-ledger accounting",
          status: "ReviewRequired",
          highestSeverity: "Warning",
          summary: "Ledger-book-native certification still needs end-to-end workflow evidence.",
          requiredAction: "Retain ledger-book-native workflow evidence for posting, JE lifecycle, reconciliation, close, and reporting.",
          areas: ["LedgerBooks", "PostingRules", "JournalLifecycle", "CloseReporting"],
          blockingIssueCodes: ["workflow.evidence.missing", "journal.lifecycle.missing"],
          issues: [
            {
              code: "workflow.evidence.missing",
              area: "LedgerBooks",
              severity: "Warning",
              message: "Ledger-book workflow evidence is missing for the selected book.",
              suggestedAction: "Retain selected-book workflow evidence before production rollout.",
              evidenceReferences: []
            }
          ],
          routes: ["/accounting/configure", "/accounting/journal-entries"]
        },
        {
          code: "enterprise-accounting-configuration-studio",
          label: "Enterprise accounting configuration studio",
          status: "ReviewRequired",
          highestSeverity: "Warning",
          summary: "Operator setup controls still need enterprise admin-studio coverage.",
          requiredAction: "Complete retained chart, rules, approval, tenant, and dimension setup controls.",
          areas: ["RulesStudio", "TenantAdministration"],
          blockingIssueCodes: ["tenant-admin.operator-surface-required"],
          routes: ["/accounting/configure", "/settings"]
        },
        {
          code: "external-gl-guarded-integration",
          label: "External GL guarded integration",
          status: "ReviewRequired",
          highestSeverity: "Info",
          summary: "External GL remains import-first with guarded export artifacts.",
          requiredAction: "Retain mapping, reconciliation, and export-package evidence while live posting remains disabled.",
          areas: ["ExternalGl"],
          blockingIssueCodes: ["external-gl.live-posting-disabled"],
          routes: ["/accounting/external-gl"]
        },
        {
          code: "dimensional-ledger-reporting",
          label: "Dimensional ledger and reporting",
          status: "ReviewRequired",
          highestSeverity: "Warning",
          summary: "Dimensional ledger/query/report/export controls need full certification.",
          requiredAction: "Certify ledger-line dimensions, trial-balance filters, report provenance, and export mappings.",
          areas: ["DimensionalAccounting", "ExternalGl", "CloseReporting"],
          blockingIssueCodes: ["dimensions.external-gl-missing"],
          routes: ["/accounting/ledger", "/reporting"]
        },
        {
          code: "production-controls-hardening",
          label: "Production controls and rollout hardening",
          status: "ReviewRequired",
          highestSeverity: "Warning",
          summary: "Migration, performance, disaster recovery, and bulk safeguard controls need completion.",
          requiredAction: "Retain certified migration runs, performance proof, disaster-recovery runbooks, and bulk import/export safeguards.",
          areas: ["MigrationRollout", "TenantAdministration", "CloseReporting"],
          blockingIssueCodes: ["migration.close-reporting-evidence-not-certified"],
          routes: ["/accounting/configure", "/settings", "/accounting/close"]
        }
      ],
      migrationRolloutPlan: [
        {
          kind: "LedgerBookScope",
          code: "ledger-book-scope",
          label: "Ledger-book migration scope",
          certified: true,
          status: "Ready",
          scopeLabel: "tenant tenant-alpha | company company-alpha | fund fund-alpha | book book-primary",
          requiredAction: "Ledger-book scope migration is retained.",
          latestRunId: "migration-run-ledger-book-scope-book-primary",
          latestRunStatus: "Certified",
          migratedRecordCount: 24,
          issueCount: 0,
          evidenceReferences: ["evidence://migration/ledger-book-scope/book-primary"],
          blockingIssueCodes: []
        },
        {
          kind: "HistoricalJournalBackfill",
          code: "historical-journal-backfill",
          label: "Historical journal backfill",
          certified: false,
          status: "Blocked",
          scopeLabel: "tenant tenant-alpha | company company-alpha | fund fund-alpha | book book-primary",
          requiredAction: "Run and retain historical journal backfill evidence before certifying ledger-book-native accounting.",
          latestRunId: null,
          latestRunStatus: null,
          migratedRecordCount: 0,
          issueCount: 0,
          evidenceReferences: [],
          blockingIssueCodes: ["migration.historical-journal-backfill-not-certified"]
        }
      ],
      components: [
        {
          area: "RulesStudio",
          label: "Rules Studio",
          status: "Ready",
          score: 92,
          summary: "Rule versions, dry-run regression cases, and promotion approvals are retained.",
          issues: [],
          evidenceReferences: ["evidence://rule/v3"],
          route: "/accounting/configure"
        },
        {
          area: "TenantAdministration",
          label: "Tenant administration",
          status: "ReviewRequired",
          score: 50,
          summary: "Tenant setup operator workflow still needs completion.",
          issues: [
            {
              code: "tenant-admin.operator-surface-required",
              area: "TenantAdministration",
              severity: "Warning",
              message: "Production rollout still needs tenant setup controls.",
              suggestedAction: "Bind admin setup screens to this shared readiness contract.",
              evidenceReferences: ["evidence://tenant-admin/gap"]
            }
          ],
          evidenceReferences: ["evidence://tenant-admin/gap"],
          route: "/settings"
        }
      ],
      issues: [
        {
          code: "tenant-admin.operator-surface-required",
          area: "TenantAdministration",
          severity: "Warning",
          message: "Production rollout still needs tenant setup controls.",
          suggestedAction: "Bind admin setup screens to this shared readiness contract.",
          evidenceReferences: ["evidence://tenant-admin/gap"]
        }
      ]
    };
    vi.mocked(api.getAccountingConfiguration).mockResolvedValueOnce(workspace);
    vi.mocked(api.assessAccountingProductionReadiness).mockResolvedValueOnce(productionReadiness);
    vi.mocked(api.getAccountingProductionCertificationProfile).mockResolvedValueOnce({
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      postingRulesLedgerBookNativeCertified: true,
      journalLifecycleLedgerBookNativeCertified: true,
      closeReportingLedgerBookNativeCertified: false,
      externalGlLedgerBookNativeCertified: false,
      reconciliationLedgerBookNativeCertified: false,
      directLendingLedgerBookNativeCertified: false,
      strategyLedgerReadLedgerBookNativeCertified: false,
      periodReportDimensionQueriesCertified: true,
      crossPeriodReportDimensionQueriesCertified: false,
      journalQueryDimensionFiltersCertified: true,
      externalExportDimensionMappingCertified: false,
      ledgerLineDimensionsPersistedCertified: false,
      trialBalanceDimensionFiltersCertified: false,
      reportPackageDimensionProvenanceCertified: false,
      updatedAtUtc: "2026-06-30T11:50:00Z",
      updatedBy: "controller",
      evidenceReferences: ["evidence://ledger-book/book-primary/workflow-certification"],
      correlationId: "production-certification-existing"
    });
    vi.mocked(api.getAccountingTenantAdministrationProfile).mockResolvedValueOnce({
      tenantId: "tenant-alpha",
      companyId: "company-alpha",
      tenantScopeConfigured: true,
      adminRoleProfileConfigured: true,
      scopedAccessPoliciesConfigured: true,
      reportingGroupsConfigured: false,
      accountingAdminSurfaceConfigured: false,
      browserAccountingAdminSurfaceConfigured: false,
      wpfAccountingAdminSurfaceConfigured: false,
      chartAdministrationStudioConfigured: false,
      ruleTestPromotionStudioConfigured: false,
      closeSetupStudioConfigured: false,
      providerMappingStudioConfigured: false,
      tenantCompanyReportGroupSetupStudioConfigured: false,
      auditReviewToolingConfigured: false,
      bulkImportExportSafeguardsConfigured: false,
      performanceValidationConfigured: false,
      disasterRecoveryRunbookConfigured: false,
      ledgerBookAdministrationStudioConfigured: false,
      postingRuleAuthoringStudioConfigured: false,
      approvalQueueStudioConfigured: false,
      dimensionMappingStudioConfigured: false,
      implementationSandboxConfigured: false,
      updatedAtUtc: "2026-06-30T11:55:00Z",
      updatedBy: "controller",
      evidenceReferences: ["evidence://tenant-admin/setup"],
      correlationId: "tenant-admin-existing"
    });
    vi.mocked(api.getAccountingMigrationRunArtifacts).mockResolvedValueOnce({
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      artifacts: [
        {
          runId: "migration-run-dimensional-backfill-book-primary",
          kind: "DimensionalBackfill",
          status: "Certified",
          startedAtUtc: "2026-01-15T00:00:00Z",
          completedAtUtc: "2026-01-15T00:12:00Z",
          actor: "controller",
          migratedRecordCount: 128,
          issueCount: 0,
          evidenceReferences: ["evidence://migration/dimensions/book-primary"],
          fundProfileId: "fund-alpha",
          ledgerBookId: "book-primary",
          summary: "Dimensional backfill retained for primary book.",
          dimensions: {
            fundId: "fund-alpha",
            bookId: "book-primary",
            entityId: "entity-master",
            costCenterId: "fund-accounting",
            counterpartyId: "administrator",
            externalGlDimensions: {
              department: "fund-accounting"
            }
          }
        }
      ]
    });
    vi.mocked(api.getAccountingMigrationWorkerPlans).mockResolvedValueOnce({
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      kind: null,
      tenantId: "tenant-alpha",
      companyId: "company-alpha",
      plans: [
        {
          planId: "worker-plan-historical-book-primary",
          kind: "HistoricalJournalBackfill",
          fundProfileId: "fund-alpha",
          ledgerBookId: "book-primary",
          sourceRecordCount: 275,
          migratedRecordCount: 275,
          evidenceReferences: ["evidence://migration-worker-plan/historical/book-primary"],
          tenantId: "tenant-alpha",
          companyId: "company-alpha",
          summary: "Historical journal worker plan retained for primary book."
        }
      ]
    });
    vi.mocked(api.approveAccountingConfigurationPostingRulePromotion).mockResolvedValueOnce(approvedWorkspace);
    vi.mocked(api.dryRunAccountingConfigurationPostingRule).mockResolvedValueOnce(dryRunResult);
    vi.mocked(api.buildAccountingPostingRuleJournalCandidate).mockResolvedValueOnce(journalCandidateResult);
    vi.mocked(api.upsertAccountingConfigurationPostingRuleTestCase).mockResolvedValueOnce(savedWorkspace);
    vi.mocked(api.executeAccountingConfigurationPostingRuleTests).mockResolvedValueOnce(ruleTestSuite);

    await renderAccountingScreen(data, "/accounting/configure");

    expect(await screen.findByText("Accounting Rules Studio")).toBeInTheDocument();
    fireEvent.click(screen.getByText("Production rollout setup and evidence"));
    expect(screen.getByText("Ledger book administration")).toBeInTheDocument();
    expect(screen.getByText("1 ledger book registered | selected Primary book.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Accounting ledger book catalog" })).toBeInTheDocument();
    expect(screen.getByText("Gaap policy | version 2026.06")).toBeInTheDocument();
    expect(screen.getByText("Entity scope")).toBeInTheDocument();
    expect(screen.getByText("Accounting production readiness")).toBeInTheDocument();
    expect(screen.getByText("78/100")).toBeInTheDocument();
    expect(screen.getByText("Tenant administration")).toBeInTheDocument();
    expect(screen.getByText("Dimensions")).toBeInTheDocument();
    expect(screen.getByText("4/9 ledger/query/report/export dimension controls | ledger book book-primary")).toBeInTheDocument();
    expect(screen.getByText("1 retained dimensional evidence reference")).toBeInTheDocument();
    expect(screen.getByText("5/23 admin controls | tenant tenant-alpha | company company-alpha")).toBeInTheDocument();
    expect(screen.getByText("1 retained setup evidence reference")).toBeInTheDocument();
    const productionGapChecklist = screen.getByRole("region", { name: "Accounting production gap checklist" });
    expect(within(productionGapChecklist).getByText("Configurable multi-ledger accounting")).toBeInTheDocument();
    expect(within(productionGapChecklist).getByText("Enterprise accounting configuration studio")).toBeInTheDocument();
    expect(within(productionGapChecklist).getByText("External GL guarded integration")).toBeInTheDocument();
    expect(within(productionGapChecklist).getByText("Dimensional ledger and reporting")).toBeInTheDocument();
    expect(within(productionGapChecklist).getByText("Production controls and rollout hardening")).toBeInTheDocument();
    expect(within(productionGapChecklist).getByText("multi-ledger-native-workflows")).toBeInTheDocument();
    expect(within(productionGapChecklist).getByText("workflow.evidence.missing, journal.lifecycle.missing")).toBeInTheDocument();
    expect(within(productionGapChecklist).getByText("workflow.evidence.missing: Ledger-book workflow evidence is missing for the selected book. → Retain selected-book workflow evidence before production rollout.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Accounting tenant administration readiness controls" })).toBeInTheDocument();
    expect(screen.getAllByText("Reporting groups").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Operator surface").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Chart setup").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Rule tests").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Provider mapping").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Book admin").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Rule authoring").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Approvals").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Dimension maps").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Sandbox proof").length).toBeGreaterThan(0);
    const migrationRolloutPlan = screen.getByRole("region", { name: "Accounting migration rollout plan" });
    expect(migrationRolloutPlan).toBeInTheDocument();
    expect(within(migrationRolloutPlan).getByText("Ledger-book migration scope")).toBeInTheDocument();
    expect(within(migrationRolloutPlan).getByText("Historical journal backfill")).toBeInTheDocument();
    expect(screen.getByText(/migration-run-ledger-book-scope-book-primary/)).toBeInTheDocument();
    expect(screen.getByText("migration.historical-journal-backfill-not-certified")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Accounting production certification profile editor" })).toBeInTheDocument();
    expect(screen.getByText("Tenant context | company context | fund fund-alpha | ledger book book-primary")).toBeInTheDocument();
    expect(screen.getByText("Rules by book")).toBeInTheDocument();
    expect(screen.getByText("Cross-period dimensions")).toBeInTheDocument();
    expect(screen.getByDisplayValue("evidence://ledger-book/book-primary/workflow-certification")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Accounting tenant administration setup editor" })).toBeInTheDocument();
    expect(screen.getByText("Tenant tenant-alpha | company company-alpha")).toBeInTheDocument();
    expect(screen.getByDisplayValue("evidence://tenant-admin/setup")).toBeInTheDocument();
    expect(screen.getByText("1/1 retained artifact certified")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Retained accounting migration run artifacts" })).toBeInTheDocument();
    expect(screen.getByText("Dimensional backfill")).toBeInTheDocument();
    expect(screen.getByText("Dimensional backfill retained for primary book.")).toBeInTheDocument();
    expect(screen.getByText(/Dimensions Fund: fund-alpha, Entity: entity-master/)).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Retained accounting migration worker plans" })).toBeInTheDocument();
    expect(screen.getByText("1/1 retained worker plan reconciled")).toBeInTheDocument();
    expect(screen.getByText("Historical journal worker plan retained for primary book.")).toBeInTheDocument();
    expect(screen.getByText("275 source records → 275 migrated records | 1 evidence reference")).toBeInTheDocument();
    expect(api.assessAccountingProductionReadiness).toHaveBeenCalledWith(expect.objectContaining({
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      requiredLedgerBookScopes: null
    }));
    expect(api.getAccountingMigrationRunArtifacts).toHaveBeenCalledWith({
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary"
    });
    expect(api.getAccountingMigrationWorkerPlans).toHaveBeenCalledWith({
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary"
    });
    expect(screen.getAllByText("Trade buy posting").length).toBeGreaterThan(0);
    expect(screen.getByText("2026-01-01 → 2026-12-31")).toBeInTheDocument();
    const ruleInternals = screen.getByText("Rule scope and posting internals").closest("details");
    expect(ruleInternals).not.toHaveAttribute("open");
    expect(within(ruleInternals!).getByText("Scope")).toBeInTheDocument();
    expect(within(ruleInternals!).getByText("Generated postings")).toBeInTheDocument();
    fireEvent.click(screen.getByText("Rule scope and posting internals"));
    expect(ruleInternals).toHaveAttribute("open");
    expect(screen.getByText("Fund: fund-alpha")).toBeInTheDocument();
    expect(screen.getByText(/event\.kind Equals TradeExecuted/)).toBeInTheDocument();
    expect(screen.getByText(/group-trade-source: Any \(required\)/)).toBeInTheDocument();
    expect(screen.getByText(/event\.source Equals Broker/)).toBeInTheDocument();
    expect(screen.getByText(/formula-source: SourceAmount/)).toBeInTheDocument();
    expect(screen.getByText(/alloc-strategy: StrategyWeight weight 1 via formula-source/)).toBeInTheDocument();
    expect(screen.getByText(/Debit 1200\.Investments/)).toBeInTheDocument();
    expect(screen.getByText("Promotion approval required")).toBeInTheDocument();
    const savedCases = screen.getByRole("region", { name: "Saved accounting rule test cases" });
    expect(within(savedCases).getByText("1 saved")).toBeInTheDocument();
    expect(within(savedCases).getByText("Saved trade buy regression")).toBeInTheDocument();
    expect(within(savedCases).getByText("Expect rule-trade-buy version v3, balanced, no expected issue codes, 2 expected generated posting lines.")).toBeInTheDocument();

    expect(screen.getByRole("button", { name: "Approve rule promotion" })).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Promotion approval notes"), { target: { value: "Regression suite reviewed for v3." } });
    fireEvent.click(screen.getByRole("button", { name: "Approve rule promotion" }));
    await screen.findByText("Approved promotion for Trade buy posting.");
    expect(screen.getByText("Approved by Accounting operator")).toBeInTheDocument();
    expect(api.approveAccountingConfigurationPostingRulePromotion).toHaveBeenCalledWith(expect.objectContaining({
      fundProfileId: "fund-alpha",
      ruleId: "rule-trade-buy",
      ruleVersion: "v3",
      actor: "browser-accounting-operator",
      approvalId: "browser-approval-rule-trade-buy-v3",
      notes: "Regression suite reviewed for v3.",
      evidenceLinks: expect.arrayContaining([
        "browser://accounting/rules-studio/promotion-review/rule-trade-buy/v3"
      ])
    }));

    fireEvent.click(screen.getByRole("button", { name: "Dry-run selected rule" }));

    const preview = await screen.findByRole("region", { name: "Accounting rule dry-run preview" });
    expect(within(preview).getByText("TradeExecuted dry run")).toBeInTheDocument();
    expect(within(preview).getByText("Balanced 250,000.00 USD")).toBeInTheDocument();
    expect(within(preview).getByText(/Trade buy posting matched at priority 10/)).toBeInTheDocument();
    expect(within(preview).getAllByText(/Credit 1000\.Cash/).length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: "Apply event predicate" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Raise priority" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Apply dry-run scope" })).toBeInTheDocument();
    expect(api.dryRunAccountingConfigurationPostingRule).toHaveBeenCalledWith(expect.objectContaining({
      sourceEventType: "TradeExecuted",
      counterpartyId: "cp-001",
      dimensions: expect.objectContaining({
        fundId: "fund-alpha"
      })
    }));

    fireEvent.click(screen.getByRole("button", { name: "Build journal candidate" }));
    const candidate = await screen.findByRole("region", { name: "Accounting rule journal draft candidate" });
    expect(within(candidate).getByText("Journal draft candidate")).toBeInTheDocument();
    expect(within(candidate).getByText("generated-investment | Debit 250,000.0000 USD | Credit 0.00 USD | 1200.Investments → Investments (Asset) | Chart node coa-investment | Account custody-alpha | AAPL | Chart symbol constraint aapl")).toBeInTheDocument();
    expect(within(candidate).getByText("generated-cash | Debit 0.00 USD | Credit 250,000.00 USD | 1000.Cash → Cash (Asset) | Chart node coa-cash | Account cash-alpha")).toBeInTheDocument();
    expect(within(candidate).getByText("Selected rule rule-trade-buy version v3")).toBeInTheDocument();
    expect(within(candidate).getByText("Balanced 250,000.00 USD / 250,000.00 USD")).toBeInTheDocument();
    expect(within(candidate).getByText(/Draft command 00000000-0000-4000-8000-000000000101 is pending and remains lifecycle-gated/)).toBeInTheDocument();
    expect(within(candidate).getByText(/Approval Pending; post-without-approval blocked/)).toBeInTheDocument();
    expect(within(candidate).getByText(/ApprovalRequired: Posting command remains pending until journal lifecycle approval/)).toBeInTheDocument();
    expect(api.buildAccountingPostingRuleJournalCandidate).toHaveBeenCalledWith(expect.objectContaining({
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-primary",
      sourceEventType: "TradeExecuted",
      eventAmount: 250000,
      currency: "USD",
      effectiveDate: "2026-01-01",
      actor: "browser-accounting-operator",
      accountingBasis: "Gaap",
      policyId: "policy-gaap",
      treatmentKind: "General",
      postingKind: "Originating",
      dimensions: expect.objectContaining({
        fundId: "fund-alpha",
        entityId: "entity-master",
        strategyId: "strategy-long-only",
        counterpartyId: "cp-001"
      }),
      counterpartyId: "cp-001",
      evidenceLinks: expect.arrayContaining([
        "browser://accounting/rules-studio/dry-run/rule-trade-buy"
      ])
    }));

    fireEvent.click(screen.getByRole("button", { name: "Save dry-run as test case" }));
    await screen.findByText("Trade buy posting retained dry-run regression");
    expect(api.upsertAccountingConfigurationPostingRuleTestCase).toHaveBeenCalledWith(expect.objectContaining({
      fundProfileId: "fund-alpha",
      actor: "browser-accounting-operator",
      testCase: expect.objectContaining({
        testCaseId: "rule-test-rule-trade-buy",
        expectedRuleId: "rule-trade-buy",
        expectedRuleVersion: "v3",
        expectBalancedPosting: true,
        expectedGeneratedPostingLines: expect.arrayContaining([
          expect.objectContaining({
            lineId: "generated-investment",
            accountPath: "1200.Investments",
            amount: 250000,
            dimensions: expect.objectContaining({
              fundId: "fund-alpha",
              instrumentId: "AAPL"
            })
          }),
          expect.objectContaining({
            lineId: "generated-cash",
            accountPath: "1000.Cash",
            amount: 250000
          })
        ]),
        evidenceLinks: expect.arrayContaining([
          "browser://accounting/rules-studio/dry-run/rule-trade-buy",
          "browser://accounting/rules-studio/test-case/rule-trade-buy"
        ])
      }),
      evidenceLinks: expect.arrayContaining([
        "browser://accounting/rules-studio/dry-run/rule-trade-buy"
      ])
    }));

    fireEvent.click(screen.getByRole("button", { name: "Run rule tests" }));
    const ruleTests = await screen.findByRole("region", { name: "Accounting rule test cases" });
    expect(within(ruleTests).getByText("Accounting rule regression tests")).toBeInTheDocument();
    expect(within(ruleTests).getByText("1/1 passed")).toBeInTheDocument();
    expect(within(ruleTests).getByText(/Pass: Saved trade buy regression selected rule-trade-buy, balanced/)).toBeInTheDocument();
    expect(api.executeAccountingConfigurationPostingRuleTests).toHaveBeenCalledWith(expect.objectContaining({
      fundProfileId: "fund-alpha",
      actor: "browser-accounting-operator",
      testCases: null
    }));
  }, 45_000);

  it("renders human external GL posture while keeping technical identifiers behind disclosures", async () => {
    const provider: AccountingSystemProvider = {
      providerId: "quickbooks-fixture",
      displayName: "QuickBooks Fixture",
      state: "Available",
      requiresCredentials: false,
      supportsChartOfAccounts: true,
      supportsJournalEntries: true,
      supportsTrialBalance: true,
      supportsPosting: false,
      statusLabel: "Fixture import loaded",
      statusDetail: "Fixture provider ready.",
      evidenceKinds: ["QuickBooksTrialBalance"],
      mappingRequirements: [
        {
          requirementId: "quickbooks-fixture:trial-balance-tie-out",
          label: "Trial-balance tie-out",
          requiredEvidenceKind: "QuickBooksTrialBalance",
          requiredAction: "Reconcile provider trial-balance rows against Meridian-owned ledger totals before certification.",
          requiredForGuardedExport: true
        }
      ]
    };
    const quickBooksLiveProvider: AccountingSystemProvider = {
      ...provider,
      providerId: "quickbooks",
      displayName: "QuickBooks Online",
      state: "Planned",
      requiresCredentials: true,
      statusLabel: "OAuth adapter planned",
      statusDetail: "A governed live connection has not been configured."
    };
    const xeroProvider: AccountingSystemProvider = {
      providerId: "xero",
      displayName: "Xero",
      state: "Planned",
      requiresCredentials: true,
      supportsChartOfAccounts: true,
      supportsJournalEntries: true,
      supportsTrialBalance: true,
      supportsPosting: false,
      statusLabel: "Import mapping planned",
      statusDetail: "Xero remains import-first until mapping certification is complete.",
      evidenceKinds: ["XeroChartOfAccounts", "XeroTrialBalance"],
      mappingRequirements: [
        {
          requirementId: "xero:dimension-mapping",
          label: "Dimension mapping",
          requiredEvidenceKind: "XeroAccount:Dimensions",
          requiredAction: "Certify canonical Meridian dimensions against Xero tracking categories before generated export lines can be review-ready.",
          requiredForGuardedExport: true
        }
      ]
    };
    const netSuiteProvider: AccountingSystemProvider = {
      providerId: "netsuite",
      displayName: "NetSuite",
      state: "Planned",
      requiresCredentials: true,
      supportsChartOfAccounts: true,
      supportsJournalEntries: true,
      supportsTrialBalance: true,
      supportsPosting: false,
      statusLabel: "Import mapping planned",
      statusDetail: "NetSuite remains import-first until mapping certification is complete.",
      evidenceKinds: ["NetSuiteChartOfAccounts", "NetSuiteTrialBalance"],
      mappingRequirements: [
        {
          requirementId: "netsuite:dimension-mapping",
          label: "Dimension mapping",
          requiredEvidenceKind: "NetSuiteAccount:Dimensions",
          requiredAction: "Certify canonical Meridian dimensions against NetSuite segments, departments, classes, and subsidiaries before generated export lines can be review-ready.",
          requiredForGuardedExport: true
        }
      ]
    };
    const importDetail: AccountingSystemImportDetail = {
      summary: {
        importId: "qbo-fixture-20260131",
        providerId: "quickbooks-fixture",
        providerDisplayName: "QuickBooks Fixture",
        fundProfileId: "default-fund",
        ledgerBookId: null,
        state: "Imported",
        periodStart: "2026-01-01",
        periodEnd: "2026-01-31",
        importedAtUtc: "2026-02-01T00:00:00Z",
        chartAccountCount: 1,
        journalEntryCount: 1,
        trialBalanceLineCount: 1,
        evidenceReferences: ["quickbooks-fixture:trial-balance"],
        warnings: []
      },
      chartAccounts: [],
      journalEntries: [],
      trialBalance: []
    };
    const reconciliation: AccountingSystemReconciliationSummary = {
      reconciliationId: "gl-recon-qbo-fixture-20260131",
      importId: "qbo-fixture-20260131",
      providerId: "quickbooks-fixture",
      fundProfileId: "default-fund",
      periodStart: "2026-01-01",
      periodEnd: "2026-01-31",
      generatedAtUtc: "2026-02-01T00:05:00Z",
      matchedCount: 0,
      breakCount: 1,
      totalExternalDebits: 100,
      totalExternalCredits: 0,
      totalMeridianDebits: 0,
      totalMeridianCredits: 0,
      postingEnabled: false,
      postingDisabledReason: "Posting/export remains disabled.",
      evidenceReferences: ["quickbooks-fixture:trial-balance"],
      evidencePackages: [
        {
          packageId: "gl-external-evidence:qbo-fixture-20260131",
          label: "External GL import evidence",
          status: "Ready",
          evidenceReferenceCount: 1,
          evidenceReferences: ["quickbooks-fixture:trial-balance"],
          requiredActions: []
        },
        {
          packageId: "gl-meridian-ledger-evidence:qbo-fixture-20260131",
          label: "Meridian ledger evidence",
          status: "Missing",
          evidenceReferenceCount: 0,
          evidenceReferences: [],
          requiredActions: ["Load Meridian ledger journal evidence for the fund, book, and period before close approval."]
        },
        {
          packageId: "gl-reconciliation-tie-out:qbo-fixture-20260131",
          label: "GL reconciliation tie-out",
          status: "ReviewRequired",
          evidenceReferenceCount: 1,
          evidenceReferences: ["quickbooks-fixture:trial-balance"],
          requiredActions: ["Resolve GL reconciliation breaks before approving close evidence."]
        }
      ],
      rows: [
        {
          rowId: "gl-recon-cash",
          accountCode: "Assets:Cash",
          accountName: "Cash",
          currency: "USD",
          status: "MissingMeridian",
          externalDebit: 100,
          externalCredit: 0,
          meridianDebit: 0,
          meridianCredit: 0,
          variance: 100,
          detail: "External GL evidence is absent from Meridian-owned ledger truth.",
          evidenceRef: "quickbooks-fixture:trial-balance:cash",
          externalEvidenceReferences: ["quickbooks-fixture:trial-balance:cash"],
          meridianEvidenceReferences: [],
          evidenceReferences: ["quickbooks-fixture:trial-balance:cash"]
        }
      ]
    };
    const mappingProfiles: ExternalGlMappingProfile[] = [
      {
        profileId: "qbo-default-fund-certified",
        providerId: "quickbooks-fixture",
        displayName: "Default fund QBO mapping",
        updatedAtUtc: "2026-02-01T00:08:00Z",
        certificationState: "Certified",
        accountMappings: {
          "Assets:Cash": "qbo-1000"
        },
        dimensionMappings: [
          {
            profileId: "qbo-default-fund-dimensions",
            displayName: "Default fund dimensions",
            providerId: "quickbooks-fixture",
            meridianDimensions: {
              fundId: "default-fund",
              externalGlDimensions: {}
            },
            externalDimensions: {
              fundId: "Class:DefaultFund",
              externalGlDimensions: {
                Class: "DefaultFund"
              }
            },
            certificationState: "Certified",
            validationIssues: []
          }
        ]
      }
    ];
    const exportPackage: ExternalGlExportPackage = {
      exportPackageId: "external-gl-export-quickbooks-fixture-default-fund-20260131",
      providerId: "quickbooks-fixture",
      fundProfileId: "default-fund",
      ledgerBookId: null,
      periodStart: "2026-01-01",
      periodEnd: "2026-01-31",
      createdAtUtc: "2026-02-01T00:10:00Z",
      createdBy: "browser-accounting-operator",
      postingEnabled: false,
      postingDisabledReason: "Guarded export package only; live external GL posting remains disabled.",
      journalEntryIds: [],
      evidenceLinks: [
        "external-gl-mapping-profile:qbo-default-fund-certified",
        "external-gl-reconciliation:gl-recon-qbo-fixture-20260131",
        "quickbooks-fixture:trial-balance"
      ],
      certification: {
        certificationId: "external-gl-export-cert-qbo-fixture",
        state: "ReadyForReview",
        actor: "browser-accounting-operator",
        recordedAtUtc: "2026-02-01T00:10:00Z",
        summary: "Export package is retained as a guarded review artifact and ready for certification.",
        evidenceLinks: ["external-gl-reconciliation:gl-recon-qbo-fixture-20260131"]
      },
      validationIssues: [
        {
          code: "LiveExternalPostingDisabled",
          severity: "Info",
          message: "Live external GL posting is disabled; this operation only creates a guarded export artifact.",
          targetId: "quickbooks-fixture",
          suggestedAction: "Review and reconcile the package before external GL handling."
        }
      ]
    };
    const certifiedExportPackage: ExternalGlExportPackage = {
      ...exportPackage,
      certification: {
        certificationId: "external-gl-export-cert-qbo-fixture",
        state: "Certified",
        actor: "browser-accounting-controller",
        recordedAtUtc: "2026-02-01T00:15:00Z",
        summary: "Controller certified the guarded external GL export package.",
        evidenceLinks: [
          ...exportPackage.evidenceLinks,
          "external-gl-reconciliation:gl-recon-qbo-fixture-20260131",
          `external-gl-export-certification:${exportPackage.exportPackageId}`
        ]
      }
    };
    const retainedHistoryPackage: ExternalGlExportPackage = {
      ...exportPackage,
      exportPackageId: "external-gl-export-quickbooks-fixture-default-fund-20251231",
      periodStart: "2025-12-01",
      periodEnd: "2025-12-31",
      createdAtUtc: "2026-01-02T00:10:00Z",
      certification: {
        certificationId: "external-gl-export-cert-qbo-fixture-20251231",
        state: "Certified",
        actor: "browser-accounting-controller",
        recordedAtUtc: "2026-01-02T00:15:00Z",
        summary: "Prior retained guarded external GL export package was certified.",
        evidenceLinks: [
          "external-gl-reconciliation:gl-recon-qbo-fixture-20251231",
          "external-gl-export-certification:external-gl-export-quickbooks-fixture-default-fund-20251231"
        ]
      },
      validationIssues: []
    };
    const exportManifest: ExternalGlExportPackageManifest = {
      exportPackageId: exportPackage.exportPackageId,
      providerId: exportPackage.providerId,
      fundProfileId: exportPackage.fundProfileId,
      ledgerBookId: exportPackage.ledgerBookId,
      periodStart: exportPackage.periodStart,
      periodEnd: exportPackage.periodEnd,
      certificationState: "ReadyForReview",
      generatedAtUtc: "2026-02-01T00:10:00Z",
      contentHash: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      contentType: "application/json",
      fileName: "external-gl-export-quickbooks-fixture-default-fund-20260131.external-gl-export.json",
      externalPostingAllowed: false,
      postingDisabledReason: exportPackage.postingDisabledReason,
      payload: "{\"exportPackageId\":\"external-gl-export-quickbooks-fixture-default-fund-20260131\"}",
      generatedLines: [],
      evidenceLinks: exportPackage.evidenceLinks,
      validationIssues: exportPackage.validationIssues
    };
    const certifiedExportManifest: ExternalGlExportPackageManifest = {
      ...exportManifest,
      certificationState: "Certified",
      generatedAtUtc: "2026-02-01T00:15:00Z",
      contentHash: "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789"
    };

    vi.mocked(api.getAccountingSystemProviders).mockResolvedValueOnce([provider, quickBooksLiveProvider, xeroProvider, netSuiteProvider]);
    vi.mocked(api.getLatestAccountingSystemImport).mockResolvedValueOnce(importDetail);
    vi.mocked(api.getLatestAccountingSystemReconciliation).mockResolvedValueOnce(reconciliation);
    vi.mocked(api.getAccountingSystemMappingProfiles).mockResolvedValueOnce(mappingProfiles);
    vi.mocked(api.listAccountingSystemExportPackages).mockResolvedValueOnce([retainedHistoryPackage]);
    vi.mocked(api.createAccountingSystemExportPackage).mockResolvedValueOnce(exportPackage);
    vi.mocked(api.getAccountingSystemExportPackageManifest)
      .mockResolvedValueOnce(exportManifest)
      .mockResolvedValueOnce(certifiedExportManifest);
    vi.mocked(api.certifyAccountingSystemExportPackage).mockResolvedValueOnce(certifiedExportPackage);

    const { container } = await renderAccountingScreen(data, "/accounting/reconciliation/external-gl");

    const providerPosture = await screen.findByRole("table", { name: "External GL provider import status" });
    expect(providerPosture).toHaveTextContent("QuickBooks sample data");
    expect(providerPosture).not.toHaveTextContent("QuickBooks Fixture");
    // Without a connection the page falls back to a built-in sample ledger; it must never read as an import.
    const glPanel = screen.getByRole("region", { name: "External GL reconciliation" });
    expect(within(glPanel).getByRole("heading", { name: "QuickBooks sample data" })).toBeInTheDocument();
    expect(within(glPanel).getByText("These are sample figures, not your accounting records")).toBeInTheDocument();
    expect(within(glPanel).getByRole("link", { name: "Use a trial balance file" })).toHaveAttribute("href", "/accounting/reconciliation/trial-balance-file");
    expect(glPanel).not.toHaveTextContent(/Imported QuickBooks|broker statement/);
    expect(screen.getAllByText("Direct connection unavailable").length).toBeGreaterThan(0);
    expect(screen.queryByText("Fixture import loaded")).not.toBeInTheDocument();
    expect(screen.queryByText("OAuth adapter planned")).not.toBeInTheDocument();
    expect(providerPosture).toHaveTextContent("Mapping profile retained");
    expect(providerPosture).toHaveTextContent("Xero");
    expect(providerPosture).toHaveTextContent("NetSuite");
    expect(providerPosture).toHaveTextContent("Mapping profile needed");
    expect(providerPosture).toHaveTextContent("Live posting disabled");
    expect(providerPosture).not.toHaveTextContent("quickbooks-fixture");
    const providerIdentifiers = screen.getByText("Provider identifiers").closest("details");
    expect(providerIdentifiers).not.toHaveAttribute("open");
    expect(within(providerIdentifiers!).getByText("Provider: quickbooks-fixture")).toBeInTheDocument();

    const profiles = await screen.findByRole("table", { name: "External GL mapping profiles" });
    expect(profiles).toHaveTextContent("Default fund QBO mapping");
    expect(profiles).toHaveTextContent("Certified");
    expect(profiles).toHaveTextContent("QuickBooks sample data");
    expect(profiles).not.toHaveTextContent("qbo-default-fund-certified");
    const mappingIdentifiers = screen.getByText("Mapping profile identifiers").closest("details");
    expect(mappingIdentifiers).not.toHaveAttribute("open");
    expect(within(mappingIdentifiers!).getByText("Profile: qbo-default-fund-certified")).toBeInTheDocument();

    const reconciliationRows = await screen.findByRole("table", { name: "External GL reconciliation rows" });
    expect(reconciliationRows).toHaveTextContent("Cash");
    expect(reconciliationRows).toHaveTextContent("Missing from Meridian");
    expect(reconciliationRows).not.toHaveTextContent("MissingMeridian");
    expect(reconciliationRows).not.toHaveTextContent("quickbooks-fixture:trial-balance:cash");
    expect(screen.getByText("1 open break", { exact: true })).toBeInTheDocument();
    expect(screen.queryByText("Balanced", { exact: true })).not.toBeInTheDocument();
    const reconciliationTechnicalDetails = screen.getByText("Reconciliation technical details").closest("details");
    expect(reconciliationTechnicalDetails).not.toHaveAttribute("open");
    expect(within(reconciliationTechnicalDetails!).getByText("gl-recon-qbo-fixture-20260131")).toBeInTheDocument();
    expect(within(reconciliationTechnicalDetails!).getByText("quickbooks-fixture:trial-balance:cash")).toBeInTheDocument();

    const packages = await screen.findByLabelText("External GL evidence packages");
    expect(packages).toHaveTextContent("External GL import evidence");
    expect(packages).toHaveTextContent("Ready");
    expect(packages).toHaveTextContent("Meridian ledger evidence");
    expect(packages).toHaveTextContent("Missing");
    expect(packages).toHaveTextContent("Load Meridian ledger journal evidence");
    expect(packages).toHaveTextContent("GL reconciliation tie-out");
    expect(packages).toHaveTextContent("Review required");
    expect(packages).not.toHaveTextContent("ReviewRequired");
    expect(packages).toHaveTextContent("Resolve GL reconciliation breaks before approving close evidence.");
    for (const disclosureLabel of screen.getAllByText("Evidence package technical details")) {
      expect(disclosureLabel.closest("details")).not.toHaveAttribute("open");
    }

    const safeguards = await screen.findByLabelText("External GL export safeguards");
    expect(safeguards).toHaveTextContent("Balanced reconciliation required");
    expect(safeguards).toHaveTextContent("1 reconciliation break(s) must clear before certification.");
    expect(safeguards).toHaveTextContent("Certified mapping profile");
    expect(safeguards).toHaveTextContent("Default fund QBO mapping maps 1 account(s) and 1 dimension set(s).");
    expect(safeguards).toHaveTextContent("Controlled export manifest");
    expect(safeguards).toHaveTextContent("Not loaded");
    expect(safeguards).toHaveTextContent("Live external posting gate");
    expect(safeguards).toHaveTextContent("Disabled");
    const accessibilityResults = await axe(container);
    expect(accessibilityResults.violations.map((violation) => ({
      id: violation.id,
      targets: violation.nodes.map((node) => node.target),
      summaries: violation.nodes.map((node) => node.failureSummary)
    }))).toEqual([]);
    expect(api.listAccountingSystemExportPackages).toHaveBeenCalledWith(expect.objectContaining({
      providerId: "quickbooks-fixture",
      fundProfileId: "default-fund",
      ledgerBookId: null
    }));

    const packageHistory = await screen.findByLabelText("External GL export package history");
    expect(packageHistory).toHaveTextContent("1 retained package");
    expect(packageHistory).toHaveTextContent("Guarded export package");
    expect(packageHistory).toHaveTextContent("Dec 1, 2025 – Dec 31, 2025");
    expect(packageHistory).toHaveTextContent("Created Jan 2, 2026");
    expect(packageHistory).not.toHaveTextContent("2025-12-01 to 2025-12-31");
    expect(packageHistory).toHaveTextContent("Certified");
    expect(packageHistory).toHaveTextContent("Posting");
    expect(packageHistory).toHaveTextContent("Disabled");
    const retainedHistoryTechnicalDetails = within(packageHistory).getByText("Export package technical details").closest("details");
    expect(retainedHistoryTechnicalDetails).not.toHaveAttribute("open");
    expect(within(retainedHistoryTechnicalDetails!).getByText("external-gl-export-quickbooks-fixture-default-fund-20251231")).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Create export package" }));

    const retainedPackage = await screen.findByLabelText("External GL export package");
    expect(retainedPackage).toHaveTextContent("Guarded export package");
    expect(retainedPackage).toHaveTextContent("Jan 1, 2026 – Jan 31, 2026");
    expect(retainedPackage).not.toHaveTextContent("2026-01-01 to 2026-01-31");
    expect(retainedPackage).toHaveTextContent("Posting disabled");
    expect(retainedPackage).toHaveTextContent("Ready for review");
    expect(retainedPackage).not.toHaveTextContent("ReadyForReview");
    expect(retainedPackage).toHaveTextContent("Validation issues");
    expect(retainedPackage).toHaveTextContent("External posting");
    expect(retainedPackage).toHaveTextContent("Disabled");
    const currentPackageTechnicalDetails = within(retainedPackage).getByText("Export package technical details").closest("details");
    expect(currentPackageTechnicalDetails).not.toHaveAttribute("open");
    expect(within(currentPackageTechnicalDetails!).getByText(exportPackage.exportPackageId)).toBeInTheDocument();
    expect(within(currentPackageTechnicalDetails!).getByText(exportManifest.contentHash)).toBeInTheDocument();
    expect(safeguards).toHaveTextContent("Retained");
    expect(safeguards).toHaveTextContent("0 generated mapped export line(s) retained for review.");
    expect(safeguards).toHaveTextContent("1 package validation issue(s) retained; none are critical.");
    expect(packageHistory).toHaveTextContent("2 retained packages");
    expect(within(packageHistory).getByText(exportPackage.exportPackageId).closest("details")).not.toHaveAttribute("open");
    expect(api.createAccountingSystemExportPackage).toHaveBeenCalledWith(expect.objectContaining({
      actor: "browser-accounting-operator",
      providerId: "quickbooks-fixture",
      fundProfileId: "default-fund",
      periodStart: "2026-01-01",
      periodEnd: "2026-01-31",
      mappingProfileId: "qbo-default-fund-certified",
      requireBalancedReconciliation: true,
      evidenceLinks: expect.arrayContaining([
        "external-gl-mapping-profile:qbo-default-fund-certified",
        "external-gl-reconciliation:gl-recon-qbo-fixture-20260131",
        "quickbooks-fixture:trial-balance"
      ])
    }));
    expect(api.getAccountingSystemExportPackageManifest).toHaveBeenCalledWith(exportPackage.exportPackageId);

    await userEvent.click(screen.getByRole("button", { name: "Certify export" }));

    await screen.findByText("External GL export package certified.");
    expect(retainedPackage).toHaveTextContent("Certified");
    expect(retainedPackage).toHaveTextContent("Posting disabled");
    expect(retainedPackage).toHaveTextContent("External posting");
    expect(retainedPackage).toHaveTextContent("Disabled");
    expect(within(currentPackageTechnicalDetails!).getByText(certifiedExportManifest.contentHash)).toBeInTheDocument();
    expect(api.certifyAccountingSystemExportPackage).toHaveBeenCalledWith(expect.objectContaining({
      exportPackageId: exportPackage.exportPackageId,
      actor: "browser-accounting-controller",
      notes: "Certified external GL export package external-gl-export-quickbooks-fixture-default-fund-20260131.",
      evidenceLinks: expect.arrayContaining([
        "external-gl-mapping-profile:qbo-default-fund-certified",
        "external-gl-reconciliation:gl-recon-qbo-fixture-20260131",
        `external-gl-export-certification:${exportPackage.exportPackageId}`
      ]),
      correlationId: `browser-external-gl-certify:${exportPackage.exportPackageId}`
    }));
    expect(api.getAccountingSystemExportPackageManifest).toHaveBeenCalledTimes(2);
    expect(api.getAccountingSystemExportPackageManifest).toHaveBeenNthCalledWith(2, certifiedExportPackage.exportPackageId);
  });

  it("requests close late adjustments through the shared close-management endpoint", async () => {
    const user = userEvent.setup();
    const closePlan: ClosePeriodPlan = {
      closePlanId: "close-plan-workflow-approval-1",
      workflowVersion: 12,
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-alpha",
      periodId: "2026-05",
      periodStart: "2026-05-01",
      periodEnd: "2026-05-31",
      closeDueDate: "2026-06-05",
      isPeriodLocked: false,
      tasks: [],
      lateAdjustments: [],
      materialityPolicy: {
        policyId: "materiality-policy-fund-alpha",
        amountThreshold: 1000,
        percentThreshold: 1,
        currency: "USD",
        reviewRole: "Controller",
        requiresLateAdjustmentApproval: true
      },
      validationIssues: [],
      closeCalendar: [],
      closingEntriesGate: {
        gateId: "closing-entries:book-alpha:2026-05",
        label: "Post closing entries",
        state: "Required",
        isReadyForLock: true,
        netIncomeRoll: 1500,
        temporaryAccountBalanceCount: 1,
        detail: "Non-zero temporary-account balances require a closing-entry draft before period lock.",
        idempotencyKey: "closing-entries:book-alpha:2026-05:v1",
        balances: [{
          accountName: "Advisory fee revenue",
          accountType: "Revenue",
          balance: 1500,
          symbol: "ADV-FEE",
          financialAccountId: "financial-account-revenue",
          dimensions: {
            fundId: "fund-alpha",
            entityId: "entity-alpha",
            sleeveId: "sleeve-credit"
          }
        }],
        evidenceLinks: ["evidence/closing-entry-preview"],
        closingBatchJournalEntryIds: [],
        reversalDraftJournalEntryIds: []
      }
    };
    const queuedClosePlan: ClosePeriodPlan = {
      ...closePlan,
      workflowVersion: 13,
      closingEntriesGate: {
        ...closePlan.closingEntriesGate!,
        state: "DraftQueued",
        isReadyForLock: false,
        detail: "A closing-entry draft is queued for controller approval and posting.",
        draftJournalEntryId: "closing-entry-draft-2026-05",
        draftStatus: "Draft"
      }
    };
    const lateAdjustmentPlan: ClosePeriodPlan = {
      ...closePlan,
      lateAdjustments: [{
        requestId: "late-adjustment-manual-je-1",
        journalEntryId: "manual-je-1",
        requestedBy: "browser-accounting-controller",
        requestedAtUtc: "2026-06-02T12:00:00Z",
        amount: 1250,
        currency: "USD",
        reason: "Accrual invoice received after controller review.",
        approvalState: "Submitted",
        materialityPolicy: closePlan.materialityPolicy,
        evidenceLinks: [
          "browser://accounting/close/late-adjustment/workflow-approval-1/manual-je-1"
        ]
      }]
    };
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValueOnce([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValueOnce(approvalWorkflowDetail);
    vi.mocked(api.getLedgerCloseManagementPeriodPlan)
      .mockResolvedValueOnce(closePlan)
      .mockResolvedValue(queuedClosePlan);
    vi.mocked(api.listLedgerAccountingReportPackages).mockResolvedValue([]);
    vi.mocked(api.configureLedgerCloseManagementPeriodPlan).mockResolvedValueOnce(closePlan);
    vi.mocked(api.lockLedgerCloseManagementPeriod).mockResolvedValueOnce({
      isLocked: false,
      plan: queuedClosePlan,
      transition: null,
      issues: [],
      outcome: buildSuccessfulVerifiedOperationOutcome({
        operationId: "close-period:workflow-approval-1:prepare-closing-entries",
        operationKind: "accounting.close-period.prepare-closing-entries"
      })
    });
    vi.mocked(api.createLedgerCloseManagementLateAdjustment).mockResolvedValueOnce(lateAdjustmentPlan);

    await renderAccountingScreen(data, "/accounting/workflow");

    const cockpit = await screen.findByRole("region", { name: "Accounting close and report package certification cockpit" });
    expect(await within(cockpit).findByText("$1,000 USD or 1% review by Controller")).toBeInTheDocument();
    const closingEntriesGate = within(cockpit).getByRole("region", { name: "Post closing entries gate" });
    expect(within(closingEntriesGate).getByText("Required")).toBeInTheDocument();
    const netIncomeRoll = within(closingEntriesGate).getByText("Net-income roll").parentElement;
    expect(netIncomeRoll).not.toBeNull();
    expect(within(netIncomeRoll!).getByText("+$1,500.00 USD")).toBeInTheDocument();
    expect(within(closingEntriesGate).getByText("Posting required before lock")).toBeInTheDocument();
    const scopedBalances = within(closingEntriesGate).getByRole("table", { name: "Scoped temporary-account balances" });
    expect(within(scopedBalances).getByText("Advisory fee revenue (ADV-FEE)")).toBeInTheDocument();
    expect(within(scopedBalances).getByText("Fund: fund-alpha | Entity: entity-alpha | Sleeve: sleeve-credit")).toBeInTheDocument();
    const queueClosingEntriesButton = within(closingEntriesGate).getByRole("button", { name: "Queue closing entries" });
    expect(queueClosingEntriesButton).toBeEnabled();
    expect(within(cockpit).getByRole("button", { name: "Lock period" })).toBeDisabled();

    await user.click(queueClosingEntriesButton);

    expect(await within(cockpit).findByText("Queued closing entries for 2026-05; state is Draft queued.")).toBeInTheDocument();
    expect(api.lockLedgerCloseManagementPeriod).toHaveBeenCalledWith(expect.objectContaining({
      workflowId: "workflow-approval-1",
      expectedWorkflowVersion: 12,
      actor: "browser-accounting-controller",
      rationale: "Prepare closing entries for close period 2026-05 before period lock.",
      correlationId: "browser-close-period-closing-entries-workflow-approval-1",
      prepareClosingEntriesOnly: true,
      evidenceLinks: expect.arrayContaining([
        "browser://accounting/close/closing-entry-preparation/workflow-approval-1",
        "evidence://close-package/workflow/workflow-approval-1/period/2026-05/book/book-alpha/closing-entry-preparation"
      ])
    }));
    await waitFor(
      () => expect(within(
        within(cockpit).getByRole("region", { name: "Post closing entries gate" })
      ).getByRole("button", { name: "Queue closing entries" })).toBeDisabled(),
      { timeout: 5_000 }
    );
    expect(within(cockpit).getByRole("button", { name: "Lock period" })).toBeDisabled();
    await waitFor(() => expect(screen.getByRole("button", { name: "Retain close setup" })).toBeEnabled());
    await user.click(screen.getByRole("button", { name: "Retain close setup" }));
    expect(await within(cockpit).findByText("Retained close-plan setup for 2026-05.")).toBeInTheDocument();
    expect(api.configureLedgerCloseManagementPeriodPlan).toHaveBeenCalledWith(expect.objectContaining({
      workflowId: "workflow-approval-1",
      actor: "browser-accounting-controller",
      correlationId: "browser-close-plan-configuration-workflow-approval-1",
      actionOrigin: "HumanOperator",
      materialityPolicy: closePlan.materialityPolicy,
      taskConfigurations: [],
      evidenceLinks: expect.arrayContaining([
        "browser://accounting/close/setup/workflow-approval-1",
        "evidence://close-plan-configuration/fund/fund-alpha/period/2026-05",
        "evidence://close-plan-configuration/ledger-book/book-alpha"
      ])
    }));
    fireEvent.change(within(cockpit).getByLabelText("Journal entry"), { target: { value: "manual-je-1" } });
    fireEvent.change(within(cockpit).getByLabelText("Amount"), { target: { value: "1250" } });
    fireEvent.change(within(cockpit).getByLabelText("Reason"), { target: { value: "Accrual invoice received after controller review." } });
    await waitFor(() => expect(within(cockpit).getByRole("button", { name: "Request late adjustment" })).toBeEnabled());
    await user.click(within(cockpit).getByRole("button", { name: "Request late adjustment" }));

    expect(await screen.findByText("Late adjustment requested for manual-je-1.")).toBeInTheDocument();
    const lateAdjustmentRequests = within(cockpit).getByRole("list", { name: "Late adjustment requests" });
    expect(within(lateAdjustmentRequests).getByText("Accrual invoice received after controller review.")).toBeInTheDocument();
    expect(api.createLedgerCloseManagementLateAdjustment).toHaveBeenCalledWith(expect.objectContaining({
      workflowId: "workflow-approval-1",
      journalEntryId: "manual-je-1",
      amount: 1250,
      currency: "USD",
      reason: "Accrual invoice received after controller review.",
      requestedBy: "browser-accounting-controller",
      evidenceLinks: expect.arrayContaining([
        "browser://accounting/close/late-adjustment/workflow-approval-1/manual-je-1",
        "browser://accounting/close/materiality-review/workflow-approval-1"
      ])
    }));
  });

  it("runs retained daily valuation schedule, posting, and blocked-retry commands through typed endpoints", async () => {
    vi.clearAllMocks();
    const user = userEvent.setup();
    const ledgerBookId = "11111111-1111-1111-1111-111111111111";
    const periodId = "22222222-2222-2222-2222-222222222222";
    const journalEntryIds = [
      "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1",
      "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa2"
    ];
    const evidenceLink = {
      evidenceId: "daily-valuation-schedule-evidence",
      label: "Daily valuation schedule evidence",
      route: `/api/workstation/evidence/subjects/accounting-record/daily-valuation/ledger-book/${ledgerBookId}/${periodId}`,
      source: "daily-valuation-scheduler",
      capturedAtUtc: "2026-06-01T01:00:00Z"
    };
    let currentSchedule: DailyValuationScheduleWorkItem = {
      scheduleId: "daily-fund-alpha",
      fundProfileId: "fund-alpha",
      currency: "USD",
      actor: "valuation-scheduler",
      ledgerBookId,
      periodId,
      nextRunAtUtc: "2026-06-02T01:00:00Z",
      positions: [],
      policyId: "daily-close-policy",
      policyName: "Approved daily close marks",
      valuationMethod: "ClosingPrice",
      policyApprovedBy: "controller",
      policyApprovedAtUtc: "2026-05-01T00:00:00Z",
      reason: "Retained daily close valuation schedule.",
      isEnabled: true,
      entityId: "entity-alpha",
      tenantId: "tenant-alpha",
      companyId: "company-alpha",
      state: "Scheduled",
      evidenceLinks: [evidenceLink],
      blockers: [],
      journalEntryIds: []
    };
    const buildCockpit = (
      state: NonNullable<PrivateCapitalCloseCockpit["dailyValuationStatus"]>
    ): PrivateCapitalCloseCockpit => ({
      fundProfileId: "fund-alpha",
      ledgerBookId,
      fundAccountId: "fund-account-alpha",
      periodId,
      entityId: "entity-alpha",
      projectedAtUtc: "2026-06-01T05:00:00Z",
      cockpitRoute: "/accounting",
      overallStatus: state.state === "Posted" ? "Ready" : state.state === "Blocked" ? "Blocked" : "ReviewRequired",
      isReadyToClose: state.state === "Posted",
      readinessScore: state.state === "Posted" ? 100 : 75,
      workflowCount: 1,
      fundEventCount: 0,
      capitalAccountCount: 0,
      reportOutputCount: 0,
      deliveredReportOutputCount: 0,
      readyLaneCount: state.state === "Posted" ? 1 : 0,
      blockedLaneCount: state.state === "Blocked" ? 1 : 0,
      lanes: [],
      workflows: [],
      blockers: [],
      nextActions: [],
      liveCapabilities: [],
      plannedCapabilities: [],
      dailyValuationStatus: state
    });
    const scheduledStatus: NonNullable<PrivateCapitalCloseCockpit["dailyValuationStatus"]> = {
      scheduleId: currentSchedule.scheduleId,
      fundProfileId: currentSchedule.fundProfileId,
      ledgerBookId,
      periodId,
      isConfigured: true,
      isEnabled: true,
      nextRunAtUtc: currentSchedule.nextRunAtUtc,
      lastRunAtUtc: null,
      state: "Scheduled",
      summary: "Daily valuation is scheduled.",
      journalEntryId: null,
      evidenceLinks: [evidenceLink],
      blockers: [],
      journalEntryIds: [],
      batchCorrelationId: null,
      entityId: "entity-alpha",
      tenantId: "tenant-alpha",
      companyId: "company-alpha"
    };
    const draftReadyStatus = {
      ...scheduledStatus,
      state: "DraftReady" as const,
      summary: "Two retained valuation drafts are ready.",
      journalEntryId: journalEntryIds[0],
      journalEntryIds,
      batchCorrelationId: "daily-valuation:fund-alpha:2026-06-02"
    };
    const blockedStatus = {
      ...draftReadyStatus,
      state: "Blocked" as const,
      summary: "One of two retained valuation drafts posted before correction was required.",
      blockers: ["Draft correction is required before retry."]
    };
    const postedStatus = {
      ...blockedStatus,
      state: "Posted" as const,
      summary: "Both retained valuation drafts posted.",
      blockers: []
    };
    let currentCockpit = buildCockpit(scheduledStatus);

    vi.mocked(api.getPrivateCapitalCloseCockpit).mockImplementation(async () => currentCockpit);
    vi.mocked(api.listDailyValuationSchedules).mockImplementation(async () => [currentSchedule]);
    vi.mocked(api.configureDailyValuationSchedule).mockImplementation(async (request) => {
      currentSchedule = { ...request, state: "Scheduled" };
      return currentSchedule;
    });
    vi.mocked(api.runDueDailyValuationSchedules).mockImplementation(async () => {
      currentSchedule = {
        ...currentSchedule,
        state: "DraftReady",
        journalEntryId: journalEntryIds[0],
        journalEntryIds,
        batchCorrelationId: draftReadyStatus.batchCorrelationId
      };
      currentCockpit = buildCockpit(draftReadyStatus);
      return {
        evaluatedAtUtc: "2026-06-02T01:00:00Z",
        runs: [{
          scheduleId: currentSchedule.scheduleId,
          scheduledForUtc: "2026-06-02T01:00:00Z",
          state: "DraftReady",
          summary: "Two retained valuation drafts are ready.",
          journalEntryId: journalEntryIds[0],
          blockers: [],
          journalEntryIds,
          batchCorrelationId: draftReadyStatus.batchCorrelationId
        }]
      };
    });
    vi.mocked(api.approveAndPostDailyValuationBatch)
      .mockImplementationOnce(async () => {
        currentSchedule = { ...currentSchedule, state: "Blocked", blockers: blockedStatus.blockers };
        currentCockpit = buildCockpit(blockedStatus);
        return {
          scheduleId: currentSchedule.scheduleId,
          batchCorrelationId: draftReadyStatus.batchCorrelationId!,
          isComplete: false,
          journalEntryIds,
          postedJournalEntryIds: [journalEntryIds[0]],
          blockers: blockedStatus.blockers
        };
      })
      .mockImplementationOnce(async () => {
        currentSchedule = { ...currentSchedule, state: "Posted", blockers: [] };
        currentCockpit = buildCockpit(postedStatus);
        return {
          scheduleId: currentSchedule.scheduleId,
          batchCorrelationId: draftReadyStatus.batchCorrelationId!,
          isComplete: true,
          journalEntryIds,
          postedJournalEntryIds: journalEntryIds,
          blockers: []
        };
      });

    await renderAccountingScreen(
      data,
      `/accounting/workflow?fundProfileId=fund-alpha&ledgerBookId=${ledgerBookId}&periodId=${periodId}`
    );

    const commandCenter = await screen.findByRole("region", { name: "CFO and controller close command center" });
    const configureButton = await within(commandCenter).findByRole("button", {
      name: "Configure the server-retained daily valuation schedule for the current close scope"
    });
    const runDueButton = within(commandCenter).getByRole("button", {
      name: "Run due daily valuation schedules for the current tenant scope"
    });
    expect(configureButton).toBeEnabled();
    expect(runDueButton).toBeEnabled();

    vi.spyOn(markFreshnessApi, "previewValuationMarks").mockResolvedValue({ policyVersion: "daily-close-policy", assessedPositionCount: 1, blockedPositionCount: 0, affectedValuationCount: 0, positions: [], evaluatedAtUtc: currentSchedule.nextRunAtUtc });
    await user.click(screen.getByRole("button", { name: "Preview mark impact" }));
    await screen.findByText(/0 of 1 positions require review/);

    await user.click(configureButton);

    expect(await within(commandCenter).findByText(`Configured daily valuation schedule daily-fund-alpha for ${currentSchedule.nextRunAtUtc}.`)).toBeInTheDocument();
    expect(api.configureDailyValuationSchedule).toHaveBeenCalledWith(expect.objectContaining({
      scheduleId: "daily-fund-alpha",
      fundProfileId: "fund-alpha",
      ledgerBookId,
      periodId,
      entityId: "entity-alpha",
      tenantId: "tenant-alpha",
      companyId: "company-alpha",
      policyId: "daily-close-policy",
      actor: "close-cockpit-operator"
    }));

    await user.click(screen.getByRole("button", { name: "Preview mark impact" }));
    await screen.findByText(/0 of 1 positions require review/);
    await user.click(within(commandCenter).getByRole("button", {
      name: "Run due daily valuation schedules for the current tenant scope"
    }));

    expect(api.runDueDailyValuationSchedules).toHaveBeenCalledWith();
    expect(await within(commandCenter).findByText(/finished in DraftReady/)).toBeInTheDocument();
    const approveButton = await within(commandCenter).findByRole("button", {
      name: "Approve and post the complete retained daily valuation batch"
    });
    await user.click(approveButton);

    expect(await within(commandCenter).findByText(/batch remains blocked: Draft correction is required before retry/)).toBeInTheDocument();
    expect(api.approveAndPostDailyValuationBatch).toHaveBeenNthCalledWith(1, expect.objectContaining({
      scheduleId: "daily-fund-alpha",
      fundProfileId: "fund-alpha",
      tenantId: "tenant-alpha",
      companyId: "company-alpha",
      notes: "Approved the complete retained daily valuation batch from the controller close cockpit.",
      evidenceLinks: [evidenceLink.route]
    }));
    const retryButton = await within(commandCenter).findByRole("button", {
      name: "Correct and retry the incomplete retained daily valuation batch"
    });
    await user.click(retryButton);

    expect(await within(commandCenter).findByText(/Retried and posted all 2 daily valuation drafts/)).toBeInTheDocument();
    expect(api.approveAndPostDailyValuationBatch).toHaveBeenNthCalledWith(2, expect.objectContaining({
      scheduleId: "daily-fund-alpha",
      fundProfileId: "fund-alpha",
      tenantId: "tenant-alpha",
      companyId: "company-alpha",
      notes: "Retried the incomplete retained daily valuation batch from the controller close cockpit."
    }));
    expect(api.getPrivateCapitalCloseCockpit).toHaveBeenCalledTimes(5);
    expect(api.listDailyValuationSchedules).toHaveBeenCalledTimes(5);
  });

  it("scopes the close command center workflow lookup to route fund and period", async () => {
    const unrelatedWorkflowSummary: OperationsContinuityWorkflowSummary = {
      ...approvalWorkflowSummary,
      workflowId: "workflow-unrelated-newer",
      fundAccountId: "fund-beta",
      periodId: "2026-06",
      updatedAtUtc: "2026-06-15T12:00:00Z"
    };
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValueOnce([
      unrelatedWorkflowSummary,
      approvalWorkflowSummary
    ]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValueOnce(approvalWorkflowDetail);

    await renderAccountingScreen(data, "/accounting?fundAccountId=fund-alpha&periodId=2026-05");

    expect(api.getOperationsContinuityWorkflows).toHaveBeenCalledWith({
      fundAccountId: "fund-alpha",
      ledgerBookId: undefined,
      periodId: "2026-05",
      status: undefined
    }, expect.objectContaining({ signal: expect.any(AbortSignal), allowDevelopmentFallback: false }));
    expect(api.getOperationsContinuityWorkflow).toHaveBeenCalledWith("workflow-approval-1", expect.objectContaining({ signal: expect.any(AbortSignal), allowDevelopmentFallback: false }));
  });

  it("scopes the close command center workflow lookup to route ledger book", async () => {
    const otherBookWorkflowSummary: OperationsContinuityWorkflowSummary = {
      ...approvalWorkflowSummary,
      workflowId: "workflow-other-book-newer",
      ledgerBookId: "book-tax",
      updatedAtUtc: "2026-06-15T12:00:00Z"
    };
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValueOnce([
      otherBookWorkflowSummary,
      approvalWorkflowSummary
    ]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValueOnce(approvalWorkflowDetail);

    await renderAccountingScreen(data, "/accounting?fundAccountId=fund-alpha&ledgerBookId=book-alpha&periodId=2026-05");

    expect(api.getOperationsContinuityWorkflows).toHaveBeenCalledWith({
      fundAccountId: "fund-alpha",
      ledgerBookId: "book-alpha",
      periodId: "2026-05",
      status: undefined
    }, expect.objectContaining({ signal: expect.any(AbortSignal), allowDevelopmentFallback: false }));
    expect(api.getOperationsContinuityWorkflow).toHaveBeenCalledWith("workflow-approval-1", expect.objectContaining({ signal: expect.any(AbortSignal), allowDevelopmentFallback: false }));
  });

  it("renders the close cockpit landing with focused accounting task modes", async () => {
    await renderAccountingScreen();

    expect(screen.getByLabelText("Accounting headline metrics")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Accounting workbench context" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Accounting today", level: 2 })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Accounting case workbench" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Accounting case queue" })).toBeInTheDocument();
    const selectedCase = screen.getByRole("region", { name: "Selected accounting case" });
    expect(selectedCase).toBeInTheDocument();
    expect(within(selectedCase).getByRole("region", { name: "Case inspector" })).toHaveTextContent("run-42:cash");
    const caseQueue = screen.getByRole("region", { name: "Accounting case queue" });
    expect(caseQueue).not.toHaveTextContent("LEDGER_VALIDATION_REQUIRED");
    expect(within(selectedCase).getByRole("region", { name: "Case decisions" })).toBeInTheDocument();
    expect(screen.queryByRole("tablist", { name: "Accounting routes" })).not.toBeInTheDocument();
    expect(screen.queryByText("System details")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open Close hub" })).toHaveAttribute("href", "/accounting/close");
    expect(screen.getByRole("link", { name: "Valuation and period operations" })).toHaveAttribute("href", "/accounting/workflow#close-command-center");
    expect(screen.queryByRole("region", { name: "Accounting workflow launch paths" })).not.toBeInTheDocument();
    expect(screen.queryByRole("navigation", { name: "Accounting task modes" })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Ledger Explorer" })).not.toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Reconciliation runs" })).not.toBeInTheDocument();
    expect(screen.queryByText("Reporting profiles")).not.toBeInTheDocument();
  });

  it("renders hash-targeted Accounting sections from the close cockpit route", async () => {
    await renderAccountingScreen(data, "/accounting#accounting-exceptions");

    expect(screen.getByRole("heading", { name: "Accounting today", level: 2 })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Reconciliation exceptions and evidence" })).toBeInTheDocument();
    expect(screen.getByRole("treegrid", { name: "Reconciliation runs" })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Accounting case workbench" })).not.toBeInTheDocument();
  });

  it("shows blocked recurring occurrences with no manual drafts after selecting entity scope", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({ ...manualJournalWorkbench, drafts: [] });
    const scope = { fundProfileId: "fund-alpha", ledgerBookId: "book-alpha", entityId: "entity-master" };
    vi.mocked(recurringJournalsApi.getRecurringJournalQueue).mockResolvedValue({ ...scope, occurrences: [{
      ...scope, occurrenceId: "blocked-rent", scheduleId: "rent", scheduleVersion: 2,
      templateId: "rent-template", templateVersion: 4, effectiveDate: "2026-10-01", periodId: "2026-10",
      state: "Blocked", journalEntryId: null, approvalStatus: null, blockers: ["Period is locked."],
      sourceEvidenceReferences: ["evidence://rent"], periodLockOwner: "controller-a",
      governedReopenPath: "Accounting > Close > Request governed reopen"
    }] });
    await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");
    fireEvent.change(screen.getByLabelText("Recurring journal entity scope"), { target: { value: "entity-master" } });
    const queue = screen.getByRole("region", { name: "Recurring journal occurrences" });
    expect(await within(queue).findByText("rent · v2")).toBeInTheDocument();
    expect(within(queue).getByText("Period is locked.")).toBeInTheDocument();
    expect(within(queue).getByText("Period lock owner: controller-a")).toBeInTheDocument();
    expect(recurringJournalsApi.getRecurringJournalQueue).toHaveBeenCalledWith(scope, expect.any(AbortSignal));
    expect(within(queue).queryByRole("button", { name: "Review retained draft" })).not.toBeInTheDocument();
  });

  it("puts the journal editor before journal automation and shows one notice with one Retry when automation is down", async () => {
    const scope = { fundProfileId: "fund-alpha", ledgerBookId: "book-alpha", entityId: "entity-master" };
    vi.mocked(recurringJournalsApi.getRecurringJournalQueue).mockRejectedValue(new ApiError({ path: "/api/ledger/journal-automation/recurring/occurrences", status: 503, title: "Service unavailable" }));
    vi.mocked(accrualSchedulesApi.getAccrualSchedules).mockRejectedValue(new ApiError({ path: "/api/ledger/journal-automation/accrual-schedules", status: 503, title: "Service unavailable" }));
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(manualJournalWorkbench);
    await renderAccountingScreen(data, `/accounting/journal-entries?fundProfileId=${scope.fundProfileId}&ledgerBookId=${scope.ledgerBookId}&entityId=${scope.entityId}`);
    const automation = await screen.findByTestId("journal-automation");
    const editor = screen.getByRole("region", { name: "Journal source lines" });
    expect(Boolean(editor.compareDocumentPosition(automation) & Node.DOCUMENT_POSITION_FOLLOWING)).toBe(true);
    const notice = await within(automation).findByText("Journal automation unavailable");
    expect(within(automation).getAllByRole("alert")).toHaveLength(1);
    expect(within(automation).getAllByRole("button", { name: /retry/i })).toHaveLength(1);
    expect(within(automation).getByText(/Journal automation · unavailable/)).toBeInTheDocument();
    vi.mocked(recurringJournalsApi.getRecurringJournalQueue).mockClear();
    vi.mocked(accrualSchedulesApi.getAccrualSchedules).mockClear();
    fireEvent.click(within(notice.closest("[role=alert]") as HTMLElement).getByRole("button", { name: /retry/i }));
    await waitFor(() => {
      expect(recurringJournalsApi.getRecurringJournalQueue).toHaveBeenCalled();
      expect(accrualSchedulesApi.getAccrualSchedules).toHaveBeenCalled();
    });
    vi.mocked(recurringJournalsApi.getRecurringJournalQueue).mockReset();
    vi.mocked(recurringJournalsApi.getRecurringJournalQueue).mockImplementation(async (requested) => ({ ...requested, occurrences: [] }));
    vi.mocked(accrualSchedulesApi.getAccrualSchedules).mockReset();
  });

  it("chooses the journal automation entity by name when the organization structure is available", async () => {
    scopeStructureState.current = {
      structure: { status: "ready", entities: [{ id: "entity-master", label: "Master Fund LP" }], funds: [], accounts: [] },
      loading: false
    };
    try {
      await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");
      expect(screen.queryByLabelText("Recurring journal entity scope")).not.toBeInTheDocument();
      const picker = screen.getByRole("combobox", { name: "Recurring journal entity" });
      fireEvent.focus(picker);
      fireEvent.change(picker, { target: { value: "Master" } });
      fireEvent.click(await screen.findByRole("option", { name: "Master Fund LP" }));
      await waitFor(() => expect(recurringJournalsApi.getRecurringJournalQueue).toHaveBeenCalledWith(
        { fundProfileId: "fund-alpha", ledgerBookId: "book-alpha", entityId: "entity-master" }, expect.any(AbortSignal)));
    } finally {
      scopeStructureState.current = null;
    }
  });

  it("shows retained asset drafts as immutable review records with approval and posting unavailable", async () => {
    const assetDraft = { ...manualJournalDraft, validationIssues: [], assetAccountingDraft: { spine: { eventId: "asset-event" }, candidate: {} } };
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({ ...manualJournalWorkbench, drafts: [assetDraft] });
    const { container } = await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");
    expect(screen.getByText(/This is an immutable asset accounting review draft/)).toBeVisible();
    expect(screen.getByRole("button", { name: "Save draft" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Validate" })).toBeEnabled();
    expect(screen.getByRole("button", { name: "Submit for review" })).toBeInTheDocument();
    expect(screen.getByLabelText("GL account for line line-debit")).toBeDisabled();
    expect(screen.getByDisplayValue("Manual close adjustment")).toBeDisabled();
    expect(screen.getByLabelText("Line entity")).toBeDisabled();
    for (const action of ["Approve", "Post", "Reverse", "Rebook"]) {
      expect(screen.getByRole("button", { name: action })).toBeDisabled();
    }
    expect(screen.getByRole("region", { name: "Journal source lines" })).toHaveAttribute("tabindex", "0");
    expect(screen.getByRole("region", { name: "Journal balance impact" })).toHaveAttribute("tabindex", "0");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("keys retained asset-accounting commands to the signed-in username, not the session desk label", async () => {
    signedInUsername.value = "a.chen";
    try {
      window.sessionStorage.clear();
      const session: SessionInfo = { displayName: "Meridian Operator", role: "Fund operations", environment: "paper", activeWorkspace: "accounting", commandCount: 3 };
      const assetDraft = { ...manualJournalDraft, validationIssues: [], assetAccountingDraft: { spine: { eventId: "asset-event" }, candidate: {} } };
      vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({ ...manualJournalWorkbench, drafts: [assetDraft] });
      // The server reports an unresolved post; the workflow retains it under its operator-scoped key.
      vi.mocked(assetAccountingWorkflowApi.getAssetAccountingDraftCapabilities).mockResolvedValue({
        protocolVersion: 1, authenticatedActor: "a.chen", journalEntryId: assetDraft.journalEntryId, fundProfileId: assetDraft.fundProfileId,
        ledgerBookId: assetDraft.ledgerBookId!, periodId: assetDraft.periodId!, draftVersion: assetDraft.version, candidateFingerprint: "a".repeat(64),
        canApprove: false, canPost: true, approveBlockedReason: null, postBlockedReason: null, approval: null, approvalDecision: null, hasPendingPost: true,
        pendingPostCommand: { journalEntryId: assetDraft.journalEntryId, ledgerBookId: assetDraft.ledgerBookId, fundProfileId: assetDraft.fundProfileId,
          version: assetDraft.version, action: "Post", actor: "a.chen", notes: "Retained post", correlationId: "11111111-1111-1111-1111-111111111111", evidenceLinks: [] },
        postedJournal: null
      });
      renderWithRouter(<AccountingScreen data={data} session={session} />, { initialEntries: ["/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha"] });
      await waitForAsyncEffects();
      const identity = JSON.stringify(["a.chen", "Fund operations", "paper"]);
      await waitFor(() => expect(Object.keys(window.sessionStorage)).toContain(
        `meridian.asset-accounting.command.v1:${JSON.stringify([identity, assetDraft.fundProfileId, assetDraft.ledgerBookId, assetDraft.periodId, assetDraft.journalEntryId])}`));
      expect(Object.keys(window.sessionStorage).join()).not.toContain("Meridian Operator");
    } finally {
      signedInUsername.value = null;
      vi.mocked(assetAccountingWorkflowApi.getAssetAccountingDraftCapabilities).mockReset();
      window.sessionStorage.clear();
    }
  });

  it("renders the manual journal entry workbench with GL and Security Master line fields", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(manualJournalWorkbench);

    await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");

    expect(screen.queryByLabelText("Accounting headline metrics")).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Accounting workbench context" })).toHaveTextContent("Journal entries");
    expect(screen.getByRole("heading", { name: "Manual journal entry workbench" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Journal health and actions" })).toHaveTextContent("Balanced");
    expect(screen.getByRole("region", { name: "Journal health and actions" })).toHaveTextContent("Validation required");
    expect(screen.getByText(/Keyboard: Arrow Up or Down/)).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Selected-line dimensions" })).toBeInTheDocument();
    expect(screen.getByLabelText("Line entity")).toHaveAttribute("placeholder", "entity-master");
    expect(screen.getByLabelText("Strategy")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Manual journal entry - balanced double-entry" })).toHaveTextContent("Totals");
    expect(screen.getByRole("heading", { name: "Balance impact preview" })).toBeInTheDocument();
    expect(screen.getByText("This draft increases the debit-normal account balance by $100.00.")).toBeInTheDocument();
    expect(screen.getByText("This draft increases the credit-normal account balance by $100.00.")).toBeInTheDocument();
    expect(screen.getByDisplayValue("2026-06-30")).toBeInTheDocument();
    expect(screen.getByDisplayValue("Manual close adjustment")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Microsoft Corp./ })).toBeInTheDocument();
    expect(screen.getByText("Controller support package")).toBeInTheDocument();
    expect(screen.getByText("Private-capital activity")).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Distribution");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Manual close adjustment");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("payment:fund-alpha:distribution:manual-je-1");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("$100 USD gross");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("$0 USD opening → -$100.00 USD ending");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("2 record issue");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Approval pending");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Submit the fund-event journal for approval");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("1 report output");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("DistributionNotice / Draft / 1 provenance");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("fund-event%3Afund-alpha%3Adistribution%3A20260630");
    expect(screen.getByRole("table", { name: "Payment intent and cash evidence workflows" })).toHaveTextContent("payment:fund-alpha:distribution:manual-je-1");
    expect(screen.getByRole("table", { name: "Payment intent and cash evidence workflows" })).toHaveTextContent("Approval pending");
    expect(screen.getByRole("table", { name: "Payment intent and cash evidence workflows" })).toHaveTextContent("Outflow / $100 USD / 2026-06-30 / settlement:fund-alpha:distribution:20260630");
    expect(screen.getByRole("table", { name: "Payment intent and cash evidence workflows" })).toHaveTextContent("payee investor:lp-1");
    expect(screen.getByRole("table", { name: "Payment intent and cash evidence workflows" })).toHaveTextContent("2 source evidence link(s)");
    expect(screen.getByRole("table", { name: "Payment intent and cash evidence workflows" })).toHaveTextContent("0/2 approved");
    expect(screen.getByRole("table", { name: "Payment intent and cash evidence workflows" })).toHaveTextContent("0 confirmed / 1 retained / 0 returned");
    expect(screen.getByRole("table", { name: "Payment intent and cash evidence workflows" })).toHaveTextContent("Full payment execution is explicitly deferred");
    expect(screen.getByRole("link", { name: "Open payment intent evidence packet for payment:fund-alpha:distribution:manual-je-1" })).toHaveAttribute(
      "href",
      "/api/workstation/evidence/subjects/payment-intent/payment%3Afund-alpha%3Adistribution%3Amanual-je-1/packet"
    );
    const paymentIntentDrilldown = screen.getByRole("region", {
      name: "Cash evidence drilldown for payment:fund-alpha:distribution:manual-je-1"
    });
    expect(paymentIntentDrilldown).toHaveTextContent("Approval chain");
    expect(paymentIntentDrilldown).toHaveTextContent("Controller approval / controller");
    expect(paymentIntentDrilldown).toHaveTextContent("Decision pending");
    expect(paymentIntentDrilldown).toHaveTextContent("Bank evidence");
    expect(paymentIntentDrilldown).toHaveTextContent("Retained wire evidence supports the expected distribution cash movement.");
    expect(paymentIntentDrilldown).toHaveTextContent("$100 USD / 2026-06-30");
    expect(paymentIntentDrilldown).toHaveTextContent("Recorded by cash-ops@example.com");
    expect(paymentIntentDrilldown).toHaveTextContent("Reconciliation");
    expect(paymentIntentDrilldown).toHaveTextContent("Cash evidence is linked to reconciliation review.");
    expect(paymentIntentDrilldown).toHaveTextContent("Audit trail");
    expect(paymentIntentDrilldown).toHaveTextContent("payment-intent.execution-deferred");
    expect(screen.getByRole("link", {
      name: "Open bank evidence for payment:fund-alpha:distribution:manual-je-1 RetainedCashEvidence"
    })).toHaveAttribute(
      "href",
      "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-distribution-manual-je-1/packet"
    );
    expect(screen.getByRole("link", {
      name: "Open reconciliation evidence for payment:fund-alpha:distribution:manual-je-1 reconciliation:distribution"
    })).toHaveAttribute("href", "/api/reconciliation/runs/distribution");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Settlement matched / Outflow / $100 USD / 1 cash evidence / settlement linked");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("live execution remains deferred");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("4/7 evidence categories ready");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Source support");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Approval state");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Approval reference is missing for the fund event.");
    expect(screen.getByRole("table", { name: "Private-capital fund event ledger records" })).toHaveTextContent("Governed report output");
    expect(screen.getByRole("link", { name: "Open private-capital activity record for Distribution" })).toHaveAttribute(
      "href",
      "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1"
    );
    expect(screen.getByRole("link", { name: "Open fund event command center for Distribution" })).toHaveAttribute(
      "href",
      "/api/ledger/private-capital/fund-event-command-center?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630"
    );
    expect(screen.getByRole("link", { name: "Open next action for Distribution" })).toHaveAttribute(
      "href",
      "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1"
    );
    expect(screen.getByRole("link", { name: "Open evidence packet for Distribution" })).toHaveAttribute(
      "href",
      "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Adistribution%3A20260630/packet"
    );
    expect(screen.queryByRole("link", { name: "Open approval route for Distribution" })).not.toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Private-capital capital account activity" })).toHaveTextContent("capital-account:fund-alpha:lp-1");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledgers" })).toHaveTextContent("capital-account:fund-alpha:lp-1");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledgers" })).toHaveTextContent("Review");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledgers" })).toHaveTextContent("$0 USD opening");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledgers" })).toHaveTextContent("-$100.00 USD net");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledgers" })).toHaveTextContent("1 fund event");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledgers" })).toHaveTextContent("0 published report output");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledgers" })).toHaveTextContent("Settlement matched / Outflow / $100 USD / 1 cash evidence / settlement linked");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledgers" })).toHaveTextContent("4/7 evidence categories ready");
    expect(screen.getByRole("link", { name: "Open capital-account subledger for capital-account:fund-alpha:lp-1" })).toHaveAttribute(
      "href",
      "/api/ledger/private-capital/capital-account-subledger?fundProfileId=fund-alpha&ledgerBookId=book-alpha&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1&currency=USD"
    );
    expect(screen.getByRole("table", { name: "Private-capital capital account subledger" })).toHaveTextContent("Distribution");
    expect(screen.getByRole("table", { name: "Private-capital capital account subledger" })).toHaveTextContent("-$100.00 USD");
    expect(screen.getByRole("table", { name: "Private-capital ledger impacts" })).toHaveTextContent("Distribution");
    expect(screen.getByRole("table", { name: "Private-capital report outputs" })).toHaveTextContent("DistributionNotice for Distribution");
    expect(screen.getByRole("table", { name: "Private-capital report outputs" })).toHaveTextContent("Draft");
    expect(screen.getByRole("table", { name: "Private-capital report outputs" })).toHaveTextContent("1 provenance line");
    expect(screen.getAllByText("-$100.00 USD").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Distribution").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Security").length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: "Save draft" })).toBeEnabled();
    expect(screen.getByRole("button", { name: "Submit approval" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Submit approval" })).toHaveAttribute(
      "title",
      "Run Validate on the current draft before approval submission."
    );
    expect(screen.getByText("Validation has not completed for the current draft. Use Validate before approval submission.")).toBeInTheDocument();
    expect(api.getManualJournalEntryWorkbench).toHaveBeenCalledWith({
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-alpha"
    });
  });

  it("keeps valid journal amount edits flowing into the draft", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(manualJournalWorkbench);

    await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");

    const debitInput = screen.getByLabelText("Debit amount for line line-debit");
    fireEvent.change(debitInput, { target: { value: "250.75" } });

    expect(debitInput).toHaveValue(250.75);
    expect(debitInput).not.toHaveAttribute("aria-invalid");
    expect(screen.queryByText("Enter a valid amount.")).not.toBeInTheDocument();
  });

  it("leaves the side a journal line is not on blank instead of 0", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(manualJournalWorkbench);

    await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");

    expect(screen.getByLabelText("Credit amount for line line-debit")).toHaveValue(null);
    expect(screen.getByLabelText("Debit amount for line line-credit")).toHaveValue(null);
  });

  it("supports keyboard line navigation, insertion, and duplication", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(manualJournalWorkbench);

    await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");

    const firstDebit = screen.getByLabelText("Debit amount for line line-debit");
    const secondDebit = screen.getByLabelText("Debit amount for line line-credit");
    firstDebit.focus();
    fireEvent.keyDown(firstDebit, { key: "ArrowDown" });
    expect(secondDebit).toHaveFocus();

    const accountCount = screen.getAllByLabelText(/^GL account for line/).length;
    fireEvent.keyDown(secondDebit, { key: "Enter", ctrlKey: true });
    expect(screen.getAllByLabelText(/^GL account for line/)).toHaveLength(accountCount + 1);

    fireEvent.click(screen.getByRole("button", { name: "Duplicate journal line line-debit" }));
    expect(screen.getAllByLabelText(/^GL account for line/)).toHaveLength(accountCount + 2);
    expect(screen.getByRole("region", { name: "Journal health and actions" })).toHaveTextContent("Unsaved changes");
  });

  it("navigates validation issues to their affected journal line", async () => {
    const blockedDraft: ManualJournalEntryDraft = {
      ...manualJournalDraft,
      validationIssues: [{
        code: "manual-je.account-missing",
        severity: "Critical",
        message: "GL account was not found.",
        targetId: "line-debit",
        suggestedAction: "Choose an active GL account."
      }]
    };
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({
      ...manualJournalWorkbench,
      drafts: [blockedDraft]
    });

    await renderAccountingScreen(data, "/accounting/journal-entries");

    const health = screen.getByRole("region", { name: "Journal health and actions" });
    expect(health).toHaveTextContent("1 blocker");
    fireEvent.click(screen.getByRole("button", { name: "Go to affected field" }));
    await waitFor(() => expect(document.getElementById("manual-je-line-line-debit")).toHaveFocus());
  });

  it("rejects unparseable journal amounts instead of silently posting them as zero", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(manualJournalWorkbench);

    await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");

    const debitInput = screen.getByLabelText("Debit amount for line line-debit");
    // A number input holding unparseable text (e.g. a pasted "1,234.00") reports an empty value
    // with validity.badInput set; jsdom never sets badInput, so stub it for this element.
    Object.defineProperty(debitInput, "validity", {
      value: { badInput: true },
      configurable: true
    });
    fireEvent.change(debitInput, { target: { value: "" } });

    expect(screen.getByText("Enter a valid amount.")).toBeInTheDocument();
    expect(debitInput).toHaveAttribute("aria-invalid", "true");
    // The controlled value mirrors what the DOM reported, so React must not rewrite the node and
    // wipe the user's in-progress text: no snap-back to the previous amount, and the unparsed
    // text is never coerced into the draft as zero. (An empty number input has value null.)
    expect(debitInput).toHaveValue(null);
    // While an amount on screen diverges from the committed draft, every persistence action is
    // blocked so a previously validated entry cannot be saved or submitted with a stale amount.
    expect(screen.getByRole("button", { name: "Save draft" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Validate" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Submit approval" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Submit approval" })).toHaveAttribute(
      "title",
      "Correct the flagged amount entries before continuing."
    );

    // A valid edit clears the error, updates the draft, and restores the normal action gating.
    Object.defineProperty(debitInput, "validity", {
      value: { badInput: false },
      configurable: true
    });
    fireEvent.change(debitInput, { target: { value: "175" } });

    expect(screen.queryByText("Enter a valid amount.")).not.toBeInTheDocument();
    expect(debitInput).not.toHaveAttribute("aria-invalid");
    expect(debitInput).toHaveValue(175);
    expect(screen.getByRole("button", { name: "Save draft" })).toBeEnabled();
    expect(screen.getByRole("button", { name: "Submit approval" })).toHaveAttribute(
      "title",
      "Run Validate on the current draft before approval submission."
    );
  });

  it("commits a cleared amount field on blur after invalid input", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(manualJournalWorkbench);

    await renderAccountingScreen(data, "/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=book-alpha");

    const debitInput = screen.getByLabelText("Debit amount for line line-debit");
    Object.defineProperty(debitInput, "validity", {
      value: { badInput: true },
      configurable: true
    });
    fireEvent.change(debitInput, { target: { value: "" } });
    expect(screen.getByText("Enter a valid amount.")).toBeInTheDocument();

    // The user then clears the bad text. The DOM reports "" in both states, so React fires no
    // change event for the transition - the blur re-evaluation must commit the cleared field as
    // zero and drop the error instead of leaving the field flagged with a stale amount.
    Object.defineProperty(debitInput, "validity", {
      value: { badInput: false },
      configurable: true
    });
    fireEvent.blur(debitInput);

    expect(screen.queryByText("Enter a valid amount.")).not.toBeInTheDocument();
    expect(debitInput).not.toHaveAttribute("aria-invalid");
    expect(debitInput).toHaveValue(0);
  });

  it("presents retained evidence links as approval support without claiming evidence is missing", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({
      ...manualJournalWorkbench,
      drafts: [{
        ...manualJournalDraft,
        evidenceAttachments: []
      }]
    });

    await renderAccountingScreen(data, "/accounting/journal-entries");

    expect(screen.getByText("Retained evidence link 1")).toBeInTheDocument();
    expect(screen.getByText("Available to validation and approval controls.")).toBeInTheDocument();
    expect(screen.queryByText(/No source evidence is attached yet/)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Submit approval" })).toBeDisabled();
  });

  it("applies manual journal lifecycle transitions through the shared endpoint and renders audit evidence", async () => {
    const user = userEvent.setup();
    const submittedDraft: ManualJournalEntryDraft = {
      ...manualJournalDraft,
      status: "Submitted",
      version: 2,
      submittedAtUtc: "2026-06-30T01:00:00Z",
      submittedBy: "browser-user",
      lifecycleTransitions: [{
        transitionId: "transition-submit",
        fromStatus: "Draft",
        toStatus: "Submitted",
        action: "Submit",
        actor: "browser-user",
        recordedAtUtc: "2026-06-30T01:00:00Z",
        notes: "Submitted for approval.",
        correlationId: "manual-je-submit",
        evidenceLinks: manualJournalDraft.evidenceLinks
      }]
    };
    const approvedDraft: ManualJournalEntryDraft = {
      ...submittedDraft,
      status: "Approved",
      version: 3,
      approvedAtUtc: "2026-06-30T01:05:00Z",
      approvedBy: "browser-user",
      lifecycleTransitions: [
        ...(submittedDraft.lifecycleTransitions ?? []),
        {
          transitionId: "transition-approve",
          fromStatus: "Submitted",
          toStatus: "Approved",
          action: "Approve",
          actor: "browser-user",
          recordedAtUtc: "2026-06-30T01:05:00Z",
          notes: "Controller approval for journal entry manual-je-1.",
          correlationId: "manual-je-approve",
          evidenceLinks: manualJournalDraft.evidenceLinks
        }
      ]
    };
    const postedDraft: ManualJournalEntryDraft = {
      ...approvedDraft,
      status: "Posted",
      version: 4,
      postedAtUtc: "2026-06-30T01:10:00Z",
      postedBy: "browser-user",
      lifecycleTransitions: [
        ...(approvedDraft.lifecycleTransitions ?? []),
        {
          transitionId: "transition-post",
          fromStatus: "Approved",
          toStatus: "Posted",
          action: "Post",
          actor: "browser-user",
          recordedAtUtc: "2026-06-30T01:10:00Z",
          notes: "Post approved journal entry manual-je-1.",
          correlationId: "manual-je-post",
          evidenceLinks: manualJournalDraft.evidenceLinks
        }
      ]
    };
    const reversalDraft: ManualJournalEntryDraft = {
      ...manualJournalDraft,
      journalEntryId: "manual-je-1-reversal",
      status: "Draft",
      version: 1,
      memo: "Reversal for manual-je-1",
      reversalOfJournalEntryId: "manual-je-1",
      lines: manualJournalDraft.lines.map((line) => ({
        ...line,
        lineId: `${line.lineId}-reversal`,
        side: line.side === "Debit" ? "Credit" : "Debit"
      }))
    };
    const reversedDraft: ManualJournalEntryDraft = {
      ...postedDraft,
      status: "Reversed",
      version: 5,
      reversal: {
        originalJournalEntryId: "manual-je-1",
        reversalJournalEntryId: "manual-je-1-reversal",
        createdAtUtc: "2026-06-30T01:15:00Z",
        createdBy: "browser-user",
        reason: "Create reversal draft for posted journal entry manual-je-1."
      },
      lifecycleTransitions: [
        ...(postedDraft.lifecycleTransitions ?? []),
        {
          transitionId: "transition-reverse",
          fromStatus: "Posted",
          toStatus: "Reversed",
          action: "Reverse",
          actor: "browser-user",
          recordedAtUtc: "2026-06-30T01:15:00Z",
          notes: "Create reversal draft for posted journal entry manual-je-1.",
          correlationId: "manual-je-reverse",
          evidenceLinks: manualJournalDraft.evidenceLinks
        }
      ]
    };
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({
      ...manualJournalWorkbench,
      drafts: [submittedDraft]
    });
    vi.mocked(api.applyManualJournalEntryLifecycleAction)
      .mockResolvedValueOnce({
        journalEntry: approvedDraft,
        transition: approvedDraft.lifecycleTransitions![1],
        generatedJournalEntries: []
      })
      .mockResolvedValueOnce({
        journalEntry: postedDraft,
        transition: postedDraft.lifecycleTransitions![2],
        generatedJournalEntries: []
      })
      .mockResolvedValueOnce({
        journalEntry: reversedDraft,
        transition: reversedDraft.lifecycleTransitions![3],
        generatedJournalEntries: [reversalDraft]
      });

    await renderAccountingScreen(data, "/accounting/journal-entries");

    await user.click(screen.getByRole("button", { name: "Approve" }));
    await user.click(screen.getByRole("button", { name: "Confirm approve" }));
    expect(await screen.findByText("Approve recorded: Submitted → Approved")).toBeInTheDocument();
    expect(screen.getByText("Approve: Submitted → Approved")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Post" }));
    await user.click(screen.getByRole("button", { name: "Confirm post" }));
    expect(await screen.findByText("Post recorded: Approved → Posted")).toBeInTheDocument();
    expect(screen.getByText("Post: Approved → Posted")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Reverse" }));
    await user.type(screen.getByRole("textbox", { name: "Reason (required)" }), "Create reversal draft for posted journal entry manual-je-1.");
    await user.click(screen.getByRole("button", { name: "Confirm reverse" }));
    expect(await screen.findByText("Reverse recorded: Posted → Reversed")).toBeInTheDocument();
    expect(screen.getByText("Reverse: Posted → Reversed")).toBeInTheDocument();
    expect(screen.getAllByText("Reversal for manual-je-1").length).toBeGreaterThan(0);
    expect(screen.getByText("Reversal of manual-je-1")).toBeInTheDocument();
    expect(screen.getByLabelText("Manual journal lifecycle checklist")).toHaveTextContent("Audit transitions");
    expect(api.applyManualJournalEntryLifecycleAction).toHaveBeenNthCalledWith(1, expect.objectContaining({
      journalEntryId: "manual-je-1",
      fundProfileId: "fund-alpha",
      action: "Approve",
      version: 2,
      evidenceLinks: manualJournalDraft.evidenceLinks,
      actionOrigin: "HumanOperator"
    }));
    expect(api.applyManualJournalEntryLifecycleAction).toHaveBeenNthCalledWith(2, expect.objectContaining({
      action: "Post",
      version: 3
    }));
    expect(api.applyManualJournalEntryLifecycleAction).toHaveBeenNthCalledWith(3, expect.objectContaining({
      action: "Reverse",
      version: 4,
      rebookLines: []
    }));
  });

  it("rebooks a posted manual journal entry through the shared lifecycle endpoint", async () => {
    const user = userEvent.setup();
    // Security Master review F2: a posted per-security line is keyed by SecurityId; the rebook must
    // carry that account identity back unchanged.
    const keyedSecurityId = "f2f2f2f2-0000-4000-8000-0000000000b1";
    const postedDraft: ManualJournalEntryDraft = {
      ...manualJournalDraft,
      status: "Posted",
      version: 4,
      submittedAtUtc: "2026-06-30T01:00:00Z",
      submittedBy: "browser-user",
      approvedAtUtc: "2026-06-30T01:05:00Z",
      approvedBy: "browser-user",
      postedAtUtc: "2026-06-30T01:10:00Z",
      postedBy: "browser-user",
      lines: manualJournalDraft.lines.map((line, index) => index === 0
        ? { ...line, securityId: keyedSecurityId, ledgerAccountSymbol: "META", ledgerAccountSecurityId: keyedSecurityId }
        : line)
    };
    const rebookDraft: ManualJournalEntryDraft = {
      ...manualJournalDraft,
      journalEntryId: "manual-je-1-rebook",
      status: "Draft",
      version: 1,
      memo: "Rebook for manual-je-1",
      rebookedFromJournalEntryId: "manual-je-1",
      lines: manualJournalDraft.lines.map((line) => ({
        ...line,
        lineId: `${line.lineId}-rebook`
      }))
    };
    const rebookedDraft: ManualJournalEntryDraft = {
      ...postedDraft,
      status: "Rebooked",
      version: 5,
      rebook: {
        originalJournalEntryId: "manual-je-1",
        rebookJournalEntryId: "manual-je-1-rebook",
        createdAtUtc: "2026-06-30T01:20:00Z",
        createdBy: "browser-user",
        reason: "Create rebook draft for posted journal entry manual-je-1."
      },
      lifecycleTransitions: [{
        transitionId: "transition-rebook",
        fromStatus: "Posted",
        toStatus: "Rebooked",
        action: "Rebook",
        actor: "browser-user",
        recordedAtUtc: "2026-06-30T01:20:00Z",
        notes: "Create rebook draft for posted journal entry manual-je-1.",
        correlationId: "manual-je-rebook",
        evidenceLinks: manualJournalDraft.evidenceLinks
      }]
    };
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({
      ...manualJournalWorkbench,
      drafts: [postedDraft]
    });
    vi.mocked(api.applyManualJournalEntryLifecycleAction).mockResolvedValueOnce({
      journalEntry: rebookedDraft,
      transition: rebookedDraft.lifecycleTransitions![0],
      generatedJournalEntries: [rebookDraft]
    });

    await renderAccountingScreen(data, "/accounting/journal-entries");

    await user.click(screen.getByRole("button", { name: "Rebook" }));
    await user.click(screen.getByRole("button", { name: "Confirm rebook" }));

    expect(await screen.findByText("Rebook recorded: Posted → Rebooked")).toBeInTheDocument();
    expect(screen.getByText("Rebook: Posted → Rebooked")).toBeInTheDocument();
    expect(screen.getAllByText("Rebook for manual-je-1").length).toBeGreaterThan(0);
    expect(screen.getByText("Rebook from manual-je-1")).toBeInTheDocument();
    expect(screen.getByLabelText("Manual journal lifecycle checklist")).toHaveTextContent("Rebook");
    expect(api.applyManualJournalEntryLifecycleAction).toHaveBeenCalledWith(expect.objectContaining({
      journalEntryId: "manual-je-1",
      fundProfileId: "fund-alpha",
      action: "Rebook",
      version: 4,
      notes: "Create rebook draft for posted journal entry manual-je-1.",
      correlationId: "manual-je-rebook",
      evidenceLinks: manualJournalDraft.evidenceLinks,
      actionOrigin: "HumanOperator",
      periodIsLocked: false,
      rebookLines: postedDraft.lines
    }));
    const rebookRequest = vi.mocked(api.applyManualJournalEntryLifecycleAction).mock.calls.at(-1)![0];
    expect(rebookRequest.rebookLines?.[0]).toMatchObject({
      ledgerAccountSymbol: "META",
      ledgerAccountSecurityId: keyedSecurityId
    });
  });

  it("close-locks a posted manual journal entry through the shared lifecycle endpoint", async () => {
    const user = userEvent.setup();
    const postedDraft: ManualJournalEntryDraft = {
      ...manualJournalDraft,
      status: "Posted",
      version: 4,
      submittedAtUtc: "2026-06-30T01:00:00Z",
      submittedBy: "browser-user",
      approvedAtUtc: "2026-06-30T01:05:00Z",
      approvedBy: "browser-user",
      postedAtUtc: "2026-06-30T01:10:00Z",
      postedBy: "browser-user"
    };
    const closeLockedDraft: ManualJournalEntryDraft = {
      ...postedDraft,
      status: "CloseLocked",
      version: 5,
      closedLockedAtUtc: "2026-06-30T01:30:00Z",
      closeLockedBy: "browser-user",
      lifecycleTransitions: [{
        transitionId: "transition-lock-after-close",
        fromStatus: "Posted",
        toStatus: "CloseLocked",
        action: "LockAfterClose",
        actor: "browser-user",
        recordedAtUtc: "2026-06-30T01:30:00Z",
        notes: "Lock posted journal entry manual-je-1 after close.",
        correlationId: "manual-je-lockafterclose",
        evidenceLinks: manualJournalDraft.evidenceLinks
      }]
    };
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({
      ...manualJournalWorkbench,
      drafts: [postedDraft]
    });
    vi.mocked(api.applyManualJournalEntryLifecycleAction).mockResolvedValueOnce({
      journalEntry: closeLockedDraft,
      transition: closeLockedDraft.lifecycleTransitions![0],
      generatedJournalEntries: []
    });

    await renderAccountingScreen(data, "/accounting/journal-entries");

    await user.click(screen.getByRole("button", { name: "Lock after close" }));
    await user.type(screen.getByRole("textbox", { name: "Reason (required)" }), "Lock posted journal entry manual-je-1 after close.");
    await user.click(screen.getByRole("button", { name: "Confirm lock after close" }));

    expect(await screen.findByText("LockAfterClose recorded: Posted → CloseLocked")).toBeInTheDocument();
    expect(screen.getByText("LockAfterClose: Posted → CloseLocked")).toBeInTheDocument();
    expect(screen.getByLabelText("Manual journal lifecycle checklist")).toHaveTextContent("Locked");
    expect(screen.getByLabelText("Manual journal lifecycle checklist")).toHaveTextContent("Audit transitions");
    expect(api.applyManualJournalEntryLifecycleAction).toHaveBeenCalledWith(expect.objectContaining({
      journalEntryId: "manual-je-1",
      fundProfileId: "fund-alpha",
      action: "LockAfterClose",
      version: 4,
      notes: "Lock posted journal entry manual-je-1 after close.",
      correlationId: "manual-je-lockafterclose",
      evidenceLinks: manualJournalDraft.evidenceLinks,
      actionOrigin: "HumanOperator",
      periodIsLocked: true,
      rebookLines: []
    }));
  });

  it("renders the Capital Account Workbench route from the shared endpoint", async () => {
    const workbench: CapitalAccountWorkbench = {
      fundProfileId: "fund-alpha",
      ledgerBookId: "book-alpha",
      projectedAtUtc: "2026-06-30T17:00:00Z",
      capitalAccountId: "capital-account:fund-alpha:lp-1",
      investorId: "investor:lp-1",
      currency: "USD",
      workbenchRoute: "/api/ledger/private-capital/capital-account-workbench?capitalAccountId=capital-account%3Afund-alpha%3Alp-1",
      statusLabel: "Restated lineage",
      statusReason: "Statement lineage includes retained restatement metadata and audit evidence.",
      investorAccountCount: 1,
      fundEventCount: 1,
      statementCount: 1,
      restatementLineageCount: 1,
      auditDrillThroughCount: 1,
      currencySummaries: [{
        currency: "USD", investorAccountCount: 1, openingNetActivity: 0, netCapitalActivity: 100,
        endingNetActivity: 100, rollForwardDifference: 0, unreconciledAccountCount: 0,
        workbenchRoute: "/api/ledger/private-capital/capital-account-workbench?fundProfileId=fund-alpha&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1&currency=USD"
      }],
      netCapitalActivity: 100,
      investorAccounts: [{
        accountKey: "capital-account:fund-alpha:lp-1|investor:lp-1|USD",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        currency: "USD",
        activityRoute: "/api/ledger/private-capital/capital-account-subledger?capitalAccountId=capital-account%3Afund-alpha%3Alp-1",
        readiness: "Ready",
        readinessLabel: "Ready",
        readinessReason: "Retained evidence is available.",
        nextAction: "Open statement",
        nextActionRoute: "/api/ledger/private-capital/report-output?reportOutputId=report-output-1",
        openingNetActivity: 0,
        endingNetActivity: 100,
        netCapitalActivity: 100,
        contributions: 100,
        distributions: 0,
        subscriptions: 0,
        redemptions: 0,
        managementFees: 0,
        fundEventCount: 1,
        postedFundEventCount: 1,
        approvalQueueCount: 0,
        publishedReportOutputCount: 1,
        evidenceLinkCount: 1,
        validationIssueCount: 0,
        evidenceCategorySummary: "1/1 allocation evidence categories ready.",
        evidenceLinks: ["/evidence/source"],
        evidenceCategories: [],
        fundEventRecords: [manualJournalWorkbench.privateCapitalActivity!.fundEventRecords[0]],
        subledgerEntries: [],
        ledgerImpacts: [],
        reportOutputs: [],
        validationIssues: [],
        paymentIntentEvidence: {
          paymentIntentId: "payment-1",
          settlementReference: "settlement-1",
          status: "SettlementMatched",
          isReady: true,
          direction: "Inflow",
          amount: 100,
          currency: "USD",
          effectiveDate: "2026-06-30",
          summary: "Cash evidence matched.",
          cashEvidenceLinkCount: 1,
          cashEvidenceLinks: ["/evidence/source"],
          requiredEvidence: [],
          evidenceRoute: "/evidence/payment-1"
        }
      }],
      allocationRules: [{
        ruleId: "rule-source",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        categoryId: "source-support",
        label: "Source support",
        basis: "Fund event source support must be retained.",
        isSatisfied: true,
        reason: "Source support is retained.",
        route: "/evidence/source",
        evidenceLinkCount: 1,
        evidenceLinks: ["/evidence/source"],
        requiredEvidence: ["Source document"],
        ruleVersion: "source-support:projection:1.1.1.1",
        effectiveFrom: "2026-06-30",
        effectiveTo: "2026-06-30",
        formula: "fund_event.source_evidence_count > 0",
        approvalState: "Approved",
        approvalReference: "approval-lp-1 / /accounting/approvals?approvalId=approval-lp-1",
        replayTrace: "Trace uses 1 fund event(s), 1 subledger entry(ies), 1 ledger impact(s), 1 report output(s), and 1 allocation input(s).",
        inputs: [{
          inputId: "allocation-input:fund-event:fund-event:fund-alpha:capital-call",
          kind: "fund-event",
          sourceId: "fund-event:fund-alpha:capital-call",
          label: "CapitalCall / Capital call",
          amount: 100,
          currency: "USD",
          effectiveDate: "2026-06-30",
          evidenceRoute: "/evidence/source"
        }],
        relatedFundEventIds: ["fund-event:fund-alpha:capital-call"]
      }],
      statementLineage: [{
        lineageId: "lineage-1",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        reportOutputId: "report-output-1",
        reportOutputType: "CapitalAccountStatement",
        displayName: "LP 1 Statement",
        reportRoute: "/reporting/report-packs/lp-1",
        reportPackId: "report-pack-1",
        reportWorkflowState: "Restated",
        isPublished: true,
        isReportReady: true,
        publicationManifestId: "manifest-1",
        retainedManifestPath: "/evidence/manifest.json",
        publicationEvidenceHash: "hash-1",
        publishedAtUtc: "2026-06-30T17:00:00Z",
        publishedBy: "publisher",
        reportLineProvenanceCount: 2,
        hasRestatementLineage: true,
        restatementStatus: "Restatement lineage retained.",
        restatementReasonCode: "capital-account-correction",
        restatementPriorVersionReportId: "prior-report",
        restatementApprover: "audit-partner",
        restatementChangedLineCount: 1,
        restatementEvidenceLinkCount: 1,
        reportOutputRoute: "/api/ledger/private-capital/report-output?reportOutputId=report-output-1",
        evidenceRoute: "/evidence/report",
        capitalAccountSubledgerRoute: "/api/ledger/private-capital/capital-account-subledger?capitalAccountId=capital-account%3Afund-alpha%3Alp-1",
        evidenceLinks: ["/evidence/report"],
        restatementEvidenceLinks: ["/evidence/restatement"],
        restatementChangedLines: [{
          lineKey: "capital-account-ending",
          previousValue: "100.00",
          currentValue: "125.00",
          evidenceLinkCount: 1,
          evidenceLinks: ["/evidence/restatement"]
        }]
      }],
      auditDrillThroughs: [{
        drillThroughId: "drill-subledger",
        kind: "subledger",
        label: "LP 1 subledger",
        summary: "Open capital-account subledger.",
        route: "/api/ledger/private-capital/capital-account-subledger?capitalAccountId=capital-account%3Afund-alpha%3Alp-1",
        isAvailable: true,
        evidenceLinkCount: 1,
        evidenceLinks: ["/evidence/source"],
        relatedIds: ["fund-event-1"]
      }],
      validationIssues: [],
      liveCapabilities: ["Investor-level capital account evidence"],
      plannedCapabilities: ["Full cap-table administration"]
    };
    vi.mocked(api.getCapitalAccountWorkbench).mockResolvedValue(workbench);

    await renderAccountingScreen(data, "/accounting/capital-accounts?capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1");

    await waitFor(() => expect(api.getCapitalAccountWorkbench).toHaveBeenCalledWith(expect.objectContaining({
      capitalAccountId: "capital-account:fund-alpha:lp-1",
      investorId: "investor:lp-1"
    })));
    const region = screen.getByRole("region", { name: "Capital Account Workbench" });
    const currencyTable = within(region).getByRole("table", { name: "Capital activity by subledger currency" });
    expect(currencyTable).toHaveTextContent("+$100.00 USD");
    expect(within(currencyTable).getByRole("link", { name: "USD" })).toHaveAttribute("href",
      "/accounting/capital-accounts?fundProfileId=fund-alpha&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1&currency=USD");
    expect(region).toHaveTextContent("Investor capital accounts");
    expect(region).toHaveTextContent("Fund-event command centers");
    expect(within(region).getByRole("table", { name: "Capital-account fund-event command centers" })).toHaveTextContent("Distribution");
    expect(within(region).getByRole("table", { name: "Capital-account fund-event command centers" })).toHaveTextContent("Approval pending");
    expect(within(region).getByRole("table", { name: "Capital-account fund-event command centers" })).toHaveTextContent("1 ledger impact");
    expect(within(region).getByRole("link", { name: "Open capital-account fund-event command center for Distribution" })).toHaveAttribute(
      "href",
      "/api/ledger/private-capital/fund-event-command-center?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Adistribution%3A20260630"
    );
    expect(region).toHaveTextContent("Source support");
    expect(region).toHaveTextContent("source-support:projection:1.1.1.1");
    expect(region).toHaveTextContent("fund_event.source_evidence_count > 0");
    expect(region).toHaveTextContent("Trace uses 1 fund event(s)");
    expect(region).toHaveTextContent("Statement lineage");
    expect(region).toHaveTextContent("capital-account-ending");
    expect(region).toHaveTextContent("100.00 → 125.00");
    expect(region).toHaveTextContent("1 changed-line evidence");
    expect(region).toHaveTextContent("Audit drill-through");
    expect(region).toHaveTextContent("Live in v0.18 slice");
    expect(region).toHaveTextContent("Still planned");
    expect(region).toHaveTextContent("Full cap-table administration");

    await userEvent.click(within(currencyTable).getByRole("link", { name: "USD" }));
    await waitFor(() => expect(api.getCapitalAccountWorkbench).toHaveBeenLastCalledWith(expect.objectContaining({
      fundProfileId: "fund-alpha", capitalAccountId: "capital-account:fund-alpha:lp-1",
      investorId: "investor:lp-1", currency: "USD"
    })));
  });

  it("selects Security Master results and adds source evidence on the manual journal entry workbench", async () => {
    const user = userEvent.setup();
    let retainedVersion = manualJournalDraft.version;
    let versionAtAttachment = retainedVersion;
    // Security selection starts the real autosave timer. Its mock must retain the draft even
    // when slower CI interactions allow that save to finish before evidence is attached.
    await vi.mocked(api.saveManualJournalEntryDraft).withImplementation(async ({ draft }) => {
      const saved = { ...draft, version: draft.version + 1 };
      retainedVersion = saved.version;
      return saved;
    }, async () => {
      vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce({
        ...manualJournalWorkbench,
        drafts: [{
          ...manualJournalDraft,
          lines: manualJournalDraft.lines.map((line) => line.lineId === "line-debit" ? { ...line, securityId: null, securityDisplayName: null } : line),
          evidenceLinks: [],
          evidenceAttachments: []
        }]
      });
      vi.mocked(api.attachManualJournalEntryEvidence).mockImplementationOnce((request) => {
        versionAtAttachment = retainedVersion;
        const attached = {
          ...manualJournalDraft,
          version: request.version + 1,
          lines: manualJournalDraft.lines.map((line) => line.lineId === "line-debit" ? {
            ...line,
            securityId: "22222222-2222-2222-2222-222222222222",
            securityDisplayName: "Apple Inc."
          } : line),
          evidenceLinks: request.evidenceLinks ?? [],
          evidenceAttachments: [request.attachment]
        };
        retainedVersion = attached.version;
        return Promise.resolve(attached);
      });
      vi.mocked(api.validateManualJournalEntryDraft).mockImplementationOnce((request) => Promise.resolve(request.draft));

      await renderAccountingScreen(data, "/accounting/journal-entries");

      await user.type(screen.getByPlaceholderText("Ticker, ISIN, CUSIP, FIGI, name"), "AAPL");
      await user.click(screen.getByRole("button", { name: "Search Security Master" }));
      await user.click(await screen.findByRole("button", { name: /Apple Inc./ }));
      expect(screen.getByRole("button", { name: /Apple Inc./ })).toBeInTheDocument();

      const evidence = within(requirePresent(screen.getByRole("heading", { name: "Source evidence" }).parentElement?.parentElement?.parentElement, "source evidence panel"));
      fireEvent.change(evidence.getByLabelText("Label"), { target: { value: "Trade blotter" } });
      fireEvent.change(evidence.getByLabelText("Route or path"), {
        target: { value: "/api/workstation/evidence/subjects/accounting-record/trade-blotter" }
      });
      await user.click(evidence.getByRole("button", { name: "Attach" }));

      expect(await evidence.findByText("Trade blotter")).toBeInTheDocument();
      expect(api.attachManualJournalEntryEvidence).toHaveBeenCalledWith(expect.objectContaining({
        journalEntryId: "manual-je-1",
        fundProfileId: "fund-alpha",
        version: versionAtAttachment,
        evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/trade-blotter"],
        attachment: expect.objectContaining({
          displayName: "Trade blotter",
          uri: "/api/workstation/evidence/subjects/accounting-record/trade-blotter",
          evidenceKind: "SourceDocument"
        })
      }));
      expect(screen.getByRole("button", { name: "Submit approval" })).toBeDisabled();
      await user.click(screen.getByRole("button", { name: "Validate" }));
      await waitFor(() => expect(screen.getByRole("button", { name: "Submit approval" })).toBeEnabled());
      expect(screen.getByText("Validation is current for this draft and no issues were returned.")).toBeInTheDocument();
      expect(api.validateManualJournalEntryDraft).toHaveBeenCalledWith(expect.objectContaining({
        draft: expect.objectContaining({
          evidenceLinks: ["/api/workstation/evidence/subjects/accounting-record/trade-blotter"],
          lines: expect.arrayContaining([expect.objectContaining({
            lineId: "line-debit", securityId: "22222222-2222-2222-2222-222222222222", securityDisplayName: "Apple Inc."
          })])
        })
      }));
    });
  });

  it("renders approvals as a dedicated workstream and posts approval decisions", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValue(approvalWorkflowDetail);
    vi.mocked(api.approveOperationsContinuityWorkflow).mockResolvedValue({
      success: true,
      workflow: approvalWorkflowDetail,
      blockers: [],
      message: null
    });

    await renderAccountingScreen(data, "/accounting/approvals?approvalId=approval-close-1");

    expect(await screen.findByRole("heading", { name: "Approval queue and audit gate" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Pending close approvals", level: 2 })).toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Primary trial balance lines for the selected ledger run" })).not.toBeInTheDocument();
    const approvalQueue = screen.getByRole("region", { name: "Accounting approval queue" });
    expect(approvalQueue).toHaveTextContent("2026-05");
    expect(approvalQueue).toHaveTextContent("Jun 1, 2026, 12:00 UTC");
    expect(approvalQueue).not.toHaveTextContent("workflow-close-1");
    const workflowIdentifiers = screen.getByText("Workflow identifiers").closest("details");
    expect(workflowIdentifiers).not.toHaveAttribute("open");
    expect(within(workflowIdentifiers!).getByText("approval-close-1")).toBeInTheDocument();
    for (const metadataLabel of screen.getAllByText("Audit metadata")) {
      expect(metadataLabel.closest("details")).not.toHaveAttribute("open");
    }
    expect(screen.getByRole("region", { name: "Approval audit trail" })).toHaveTextContent("Submitted for controller sign-off.");

    // No canned rationale: the decision waits for the operator's own.
    expect(screen.getByRole("button", { name: "Approve" })).toBeDisabled();
    await user.type(screen.getByLabelText("Decision rationale"), "Close pack ties to the trial balance.");
    await user.click(screen.getByRole("button", { name: "Approve" }));

    expect(api.approveOperationsContinuityWorkflow).toHaveBeenCalledWith("workflow-approval-1", expect.objectContaining({
      expectedVersion: 7,
      reportPackId: "report-pack-2026-05",
      rationale: "Close pack ties to the trial balance."
    }));
  });

  it("states the server's eligibility reason before the click and shows the recorded decision", async () => {
    const refusal = "The operator who submitted this approval cannot decide it; a different reviewer is required.";
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValue({
      ...approvalWorkflowDetail,
      approverSeparation: { canDecide: false, reason: refusal, reviewer: "ops-user" }
    });
    await renderAccountingScreen(data, "/accounting/approvals");

    const detail = await screen.findByRole("region", { name: "Selected approval detail" });
    expect(await within(detail).findByText(refusal)).toBeInTheDocument();
    fireEvent.change(within(detail).getByLabelText("Decision rationale"), { target: { value: "Looks right." } });
    expect(within(detail).getByRole("button", { name: "Approve" })).toBeDisabled();

    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValue({
      ...approvalWorkflowDetail,
      approvals: [...approvalWorkflowDetail.approvals, {
        ...approvalWorkflowDetail.approvals[0], approvalId: "approval-decided", status: "Approved",
        reviewer: "controller-b", rationale: "Close pack ties to the trial balance.", decidedAtUtc: "2026-06-02T10:00:00Z"
      }]
    });
    await renderAccountingScreen(data, "/accounting/approvals");
    const receipts = await screen.findAllByLabelText("Approval decision receipt");
    expect(receipts.at(-1)).toHaveTextContent("controller-b");
    expect(receipts.at(-1)).toHaveTextContent("Close pack ties to the trial balance.");
  });

  it("blocks all decisions when a requested approval is absent instead of using the newest approval", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValue(approvalWorkflowDetail);
    vi.mocked(api.approveOperationsContinuityWorkflow).mockClear();
    vi.mocked(api.rejectOperationsContinuityWorkflow).mockClear();

    await renderAccountingScreen(data, "/accounting/approvals?approvalId=missing-approval");

    expect(await screen.findByText(/The requested approval is not present in this workflow/)).toBeInTheDocument();
    const detail = screen.getByRole("region", { name: "Selected approval detail" });
    expect(detail).toHaveTextContent("Approval decisionRequested approval unavailable");
    for (const name of ["Approve", "Reject", "Request changes"]) {
      expect(screen.getByRole("button", { name })).toBeDisabled();
      await user.click(screen.getByRole("button", { name }));
    }
    expect(api.approveOperationsContinuityWorkflow).not.toHaveBeenCalled();
    expect(api.rejectOperationsContinuityWorkflow).not.toHaveBeenCalled();
    expect(within(detail).queryByLabelText("Independent reviewer operator ID")).not.toBeInTheDocument();
  });

  it("opens the workflow named by an approval link instead of the newest workflow", async () => {
    const user = userEvent.setup();
    const newer = { ...approvalWorkflowSummary, workflowId: "workflow-newer", periodId: "2026-06", updatedAtUtc: "2026-07-01T12:00:00Z" };
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([newer, approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockClear().mockImplementation(async (id) => id === approvalWorkflowDetail.workflowId
      ? approvalWorkflowDetail
      : { ...approvalWorkflowDetail, ...newer, approvals: [{ ...approvalWorkflowDetail.approvals[0], approvalId: "newer-approval" }] });
    vi.mocked(api.approveOperationsContinuityWorkflow).mockClear().mockResolvedValue({ success: true, workflow: approvalWorkflowDetail, blockers: [], message: null });

    await renderAccountingScreen(data, "/accounting/approvals?approvalId=approval-close-1&workflowId=workflow-approval-1");

    expect(api.getOperationsContinuityWorkflow).toHaveBeenCalledWith("workflow-approval-1");
    expect(api.getOperationsContinuityWorkflow).not.toHaveBeenCalledWith("workflow-newer");
    await waitFor(() => expect(screen.getByLabelText("Decision rationale")).toBeEnabled());
    await user.type(screen.getByLabelText("Decision rationale"), "Reviewed the linked workflow.");
    await waitFor(() => expect(screen.getByRole("button", { name: "Approve" })).toBeEnabled());
    await user.click(screen.getByRole("button", { name: "Approve" }));
    expect(api.approveOperationsContinuityWorkflow).toHaveBeenCalledWith("workflow-approval-1", expect.objectContaining({ expectedVersion: 7 }));
  });

  it("does not replace an unavailable requested workflow with an actionable workflow", async () => {
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockClear().mockResolvedValue(approvalWorkflowDetail);

    await renderAccountingScreen(data, "/accounting/approvals?approvalId=missing-approval&workflowId=missing-workflow");

    expect(await screen.findByText(/The requested workflow is unavailable in this approval queue/)).toBeInTheDocument();
    expect(api.getOperationsContinuityWorkflow).not.toHaveBeenCalled();
    expect(screen.queryByRole("button", { name: "Approve" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Reject" })).not.toBeInTheDocument();
  });

  it("blocks workflow-only decision links while detail is loading and after a detail failure", async () => {
    const user = userEvent.setup();
    let rejectDetail!: (error: Error) => void;
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockImplementationOnce(() => new Promise((_resolve, reject) => { rejectDetail = reject; }));
    vi.mocked(api.approveOperationsContinuityWorkflow).mockClear();
    vi.mocked(api.rejectOperationsContinuityWorkflow).mockClear();

    await renderAccountingScreen(data, "/accounting/approvals?workflowId=workflow-approval-1");

    expect(screen.getByText("Loading requested approval")).toBeInTheDocument();
    for (const name of ["Approve", "Reject", "Request changes"]) expect(screen.getByRole("button", { name })).toBeDisabled();
    await act(async () => rejectDetail(new Error("Workflow detail unavailable.")));
    expect(await screen.findByText("Decision actions are unavailable because the requested workflow detail could not be verified.")).toBeInTheDocument();
    for (const name of ["Approve", "Reject", "Request changes"]) {
      expect(screen.getByRole("button", { name })).toBeDisabled();
      await user.click(screen.getByRole("button", { name }));
    }
    expect(api.approveOperationsContinuityWorkflow).not.toHaveBeenCalled();
    expect(api.rejectOperationsContinuityWorkflow).not.toHaveBeenCalled();
    expect(screen.queryByLabelText("Independent reviewer operator ID")).not.toBeInTheDocument();
  });

  it("blocks a historical approval link from deciding a newer approval in the same workflow", async () => {
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValue({
      ...approvalWorkflowDetail,
      approvals: [...approvalWorkflowDetail.approvals, {
        ...approvalWorkflowDetail.approvals[0], approvalId: "reassigned-approval", status: "ReviewerAssigned"
      }]
    });
    await renderAccountingScreen(data, "/accounting/approvals?approvalId=approval-close-1");

    expect(await screen.findByText(/The requested approval is a historical record/)).toBeInTheDocument();
    for (const name of ["Approve", "Reject", "Request changes"]) expect(screen.getByRole("button", { name })).toBeDisabled();
  });

  it("moves through approval rows and opens review or assignment without making a decision", async () => {
    const other = { ...approvalWorkflowSummary, workflowId: "workflow-approval-2", periodId: "2026-04", updatedAtUtc: "2026-05-01T12:00:00Z" };
    const discussion = vi.spyOn(approvalCollaboration, "getApprovalCollaboration").mockImplementation(async (workflowId) => ({
      workflowId, version: 7, approvalState: "Submitted", currentApprovalId: "approval-close-1", submitter: "operator-a", reviewer: null,
      comments: [], approvalHistory: [], canComment: true, canReassign: true, disabledReason: null
    }));
    const write = vi.spyOn(approvalCollaboration, "applyApprovalCollaboration");
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary, other]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockImplementation(async (id) => id === other.workflowId ? { ...approvalWorkflowDetail, ...other } : approvalWorkflowDetail);
    vi.mocked(api.approveOperationsContinuityWorkflow).mockClear();
    vi.mocked(api.rejectOperationsContinuityWorkflow).mockClear();
    try {
      await renderAccountingScreen(data, "/accounting/approvals");
      const first = await screen.findByRole("row", { name: "2026-05, Pending" });
      first.focus();
      fireEvent.keyDown(first, { key: "j" });
      const second = screen.getByRole("row", { name: "2026-04, Pending" });
      await waitFor(() => expect(second).toHaveFocus());
      expect(second).toHaveAttribute("aria-selected", "true");
      fireEvent.keyDown(second, { key: "r" });
      const detail = screen.getByRole("region", { name: "Selected approval detail" });
      await waitFor(() => expect(detail).toHaveFocus());
      fireEvent.keyDown(detail, { key: "Escape" });
      await waitFor(() => expect(second).toHaveFocus());
      await waitFor(() => expect(within(detail).getByLabelText("Independent reviewer operator ID")).toBeEnabled());
      fireEvent.keyDown(second, { key: "a" });
      const reviewer = within(detail).getByLabelText("Independent reviewer operator ID");
      expect(reviewer.closest("details")).toHaveAttribute("open");
      expect(reviewer).toHaveFocus();
      fireEvent.keyDown(reviewer, { key: "j" });
      expect(second).toHaveAttribute("aria-selected", "true");
      fireEvent.keyDown(reviewer, { key: "r" });
      fireEvent.keyDown(reviewer, { key: "d" });
      expect(api.approveOperationsContinuityWorkflow).not.toHaveBeenCalled();
      expect(api.rejectOperationsContinuityWorkflow).not.toHaveBeenCalled();
      expect(write).not.toHaveBeenCalled();
    } finally {
      discussion.mockRestore();
      write.mockRestore();
    }
  });

  it("uses workflow status when an approval record has not been created yet", async () => {
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValue({
      ...approvalWorkflowDetail,
      approvals: []
    });

    await renderAccountingScreen(data, "/accounting/approvals");

    const selectedDetail = await screen.findByRole("region", { name: "Selected approval detail" });
    expect(selectedDetail).toHaveTextContent("Workflow statePending");
    expect(selectedDetail).toHaveTextContent("Approval decisionNot submitted");
    expect(selectedDetail).not.toHaveTextContent("No approval row");
    const identifiers = within(selectedDetail).getByText("Workflow identifiers").closest("details");
    expect(identifiers).not.toHaveAttribute("open");
    expect(within(identifiers!).getByText("Not yet created")).toBeInTheDocument();
  });

  it("surfaces blocked report readiness as the effective approval workflow state", async () => {
    vi.mocked(api.getOperationsContinuityWorkflows).mockResolvedValue([approvalWorkflowSummary]);
    vi.mocked(api.getOperationsContinuityWorkflow).mockResolvedValue({
      ...approvalWorkflowDetail,
      reportPackReadiness: {
        ...approvalWorkflowDetail.reportPackReadiness,
        isReady: false,
        blockingReason: "Reconciliation evidence is incomplete."
      }
    });

    await renderAccountingScreen(data, "/accounting/approvals");

    const queue = await screen.findByRole("region", { name: "Accounting approval queue" });
    expect(queue).toHaveTextContent("Blocked");
    const selectedDetail = screen.getByRole("region", { name: "Selected approval detail" });
    expect(selectedDetail).toHaveTextContent("Workflow stateBlocked");
    expect(selectedDetail).toHaveTextContent("Approval decisionSubmitted");
  });

  it("renders reconciliation strong panels with view-model presentation state", async () => {
    await renderAccountingScreen(data, "/accounting/reconciliation");

    expect(screen.queryByLabelText("Accounting headline metrics")).not.toBeInTheDocument();
    const comparison = screen.getByRole("region", { name: "Cash reconciliation broker statement versus ledger comparison" });
    expect(comparison).toHaveTextContent("Cash reconciliation - broker statement vs. ledger");
    expect(comparison).toHaveTextContent("Statement balance");
    expect(comparison).toHaveTextContent("Ledger balance");
    expect(comparison).toHaveTextContent("Can't assess");
    expect(comparison).toHaveTextContent("Cash totals are unavailable because the summary does not declare a currency.");
    expect(screen.getAllByRole("treegrid", { name: "Reconciliation runs" })).toHaveLength(1);
    expect(screen.queryByRole("link", { name: "Open Accounting reconciliation area" })).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Reconciliation detail for Paper Index Mean Reversion" })).toBeInTheDocument();
    const selectedRun = screen.getByRole("row", { name: "Inspect reconciliation run Paper Index Mean Reversion" });
    expect(selectedRun).toHaveAttribute("aria-selected", "true");
    expect(selectedRun).toHaveAttribute("aria-expanded", "true");
    expect(selectedRun).toHaveAttribute("aria-controls", "reconciliation-run-detail-panel");
    expect(screen.getByRole("treegrid", { name: "Reconciliation runs" })).toBeInTheDocument();
    expect(screen.getByLabelText("Open breaks: 1")).toHaveTextContent("1");
    expect(screen.getByLabelText("Reconciliation narrative for Paper Index Mean Reversion")).toHaveTextContent(
      "Open reconciliation breaks remain on this run."
    );
  });

  it("renders operational exception workbench with queue, comment, audit, and workflow handoffs", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);

    await renderAccountingScreen(data, "/accounting/exceptions");

    expect(screen.getAllByRole("heading", { name: "Operational exception workbench" }).length).toBeGreaterThan(0);
    // Phase 1: the break is listed once, in the break queue, not again in a separate case list.
    const exceptionSummary = screen.getByRole("region", { name: "Unified operational exception queue" });
    expect(exceptionSummary).toHaveTextContent("in the reconciliation break queue below");
    expect(exceptionSummary).not.toHaveTextContent("Cash variance needs review");
    expect(within(exceptionSummary).getByRole("link", { name: "Go to the break queue" })).toHaveAttribute("href", "#reconciliation-break-queue");
    expect(screen.queryByRole("list", { name: "Operational exception cases" })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Exception workflow next steps" })).not.toBeInTheDocument();
    expect(within(screen.getByRole("treegrid", { name: "Reconciliation break queue" })).getAllByRole("row").slice(1)).toHaveLength(1);
    expect(screen.getAllByRole("link", { name: "Approval gate" })[0]).toHaveAttribute("href", "/accounting/approvals");
    expect(screen.getByRole("link", { name: "Open exception evidence packet" })).toHaveAttribute(
      "href",
      "/reporting/evidence?subjectKind=accounting-exceptions&subjectId=active"
    );
    expect(screen.getByRole("treegrid", { name: "Reconciliation break queue" })).toBeInTheDocument();
    // The queue carries the exact case identifier in its own hideable Case ID column.
    const breakQueue = screen.getByRole("treegrid", { name: "Reconciliation break queue" });
    expect(within(breakQueue).getByRole("columnheader", { name: /Case ID/ })).toBeInTheDocument();
    expect(within(breakQueue).getByText("run-42:cash").closest("td")).not.toBeNull();
    // The test viewport is the constrained layout: the case inspector opens on request.
    const inspector = await inspectReconciliationBreak(user);
    expect(inspector).toHaveTextContent("run-42:cash");
    expect(within(inspector).getByRole("region", { name: "Comparison" })).toBeInTheDocument();
  });

  it("keeps the case ID in the inspector when the queue column is hidden", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);

    await renderAccountingScreen(data, "/accounting/exceptions?reconciliationColumns=caseId");

    const queue = screen.getByRole("treegrid", { name: "Reconciliation break queue" });
    expect(queue).toHaveTextContent("Cash variance needs review");
    expect(queue).not.toHaveTextContent("run-42:cash");
    expect(await inspectReconciliationBreak(user)).toHaveTextContent("run-42:cash");
  });

  it("renders calibration tolerance profiles as selectable row-detail evidence", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getReconciliationCalibrationSummary).mockResolvedValueOnce(calibrationSummary);

    await renderAccountingScreen(data, "/accounting/reconciliation");

    const table = await screen.findByRole("treegrid", { name: "Tolerance profile health by reconciliation route" });
    expect(table).toHaveTextContent("tp-cash-variance");
    const firstProfile = screen.getByRole("row", {
      name: "Inspect tolerance profile tp-cash-variance: Operator review required"
    });
    expect(firstProfile).toHaveAttribute("aria-selected", "true");
    expect(firstProfile).toHaveAttribute("aria-expanded", "true");
    expect(firstProfile).toHaveAttribute("aria-controls", "calibration-profile-detail-panel");
    expect(screen.getByRole("region", { name: "Tolerance profile detail for tp-cash-variance" })).toHaveTextContent(
      "Selected tolerance profile - tp-cash-variance"
    );

    const nextProfile = screen.getByRole("row", {
      name: "Inspect tolerance profile tp-settlement-lag: Within tolerance"
    });
    await user.click(nextProfile);

    expect(firstProfile).not.toHaveAttribute("aria-selected");
    expect(nextProfile).toHaveAttribute("aria-selected", "true");
    expect(nextProfile).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Tolerance profile detail for tp-settlement-lag" })).toHaveTextContent(
      "Policy default"
    );
  });

  it("supports keyboard selection for calibration tolerance profiles", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getReconciliationCalibrationSummary).mockResolvedValueOnce(calibrationSummary);

    await renderAccountingScreen(data, "/accounting/reconciliation");

    const nextProfile = await screen.findByRole("row", {
      name: "Inspect tolerance profile tp-settlement-lag: Within tolerance"
    });
    nextProfile.focus();
    await user.keyboard(" ");

    expect(nextProfile).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("region", { name: "Tolerance profile detail for tp-settlement-lag" })).toBeInTheDocument();
  });

  it("recovers calibration summary failures through the visible retry command", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getReconciliationCalibrationSummary)
      .mockRejectedValueOnce(new ApiError({
        path: "/api/reconciliation/calibration-summary",
        status: 503,
        title: "Provider unavailable",
        detail: "Calibration API offline"
      }))
      .mockResolvedValueOnce(calibrationSummary);

    await renderAccountingScreen(data, "/accounting/reconciliation");

    const alert = await findAlertContaining("Calibration API offline");
    expect(alert).toHaveTextContent("Meridian service returned 503. Open diagnostics for technical details.");
    expect(alert).toHaveTextContent("Provider unavailable");
    const retry = screen.getByRole("button", { name: "Retry calibration summary load" });

    await user.click(retry);

    expect(await screen.findByRole("treegrid", { name: "Tolerance profile health by reconciliation route" })).toHaveTextContent(
      "tp-cash-variance"
    );
    expect(screen.queryByRole("button", { name: /calibration summary/i })).not.toBeInTheDocument();
  });

  it("renders Accounting statement runs with endpoint counts and detail tabs", async () => {
    vi.mocked(api.getReconciliationStatementRuns).mockResolvedValueOnce([
      {
        runId: "run-42",
        importId: "import-42",
        startedAtUtc: "2026-05-01T00:00:00Z",
        completedAtUtc: "2026-05-01T00:03:00Z",
        positionMatches: 8,
        cashMatches: 3,
        transactionMatches: 13,
        openExceptionCount: 2,
        brokerCustodian: "Northern Trust",
        account: "Fund A - Prime",
        period: "2026-04",
        status: "ReviewRequired",
        validationIssueCount: 4,
        breakCount: 2,
        caseCount: 1,
        importedAtUtc: "2026-05-01T00:04:00Z"
      }
    ]);

    await renderAccountingScreen(data, "/accounting/reconciliation");

    const table = await screen.findByRole("treegrid", { name: "Accounting statement runs" });
    expect(table).toHaveTextContent("Northern Trust");
    expect(table).toHaveTextContent("Fund A - Prime");
    expect(table).toHaveTextContent("2026-04");
    expect(table).toHaveTextContent("Review required");
    expect(table).not.toHaveTextContent("ReviewRequired");
    expect(table).toHaveTextContent("24");
    expect(screen.getByRole("tab", { name: /Overview tab for statement run run-42/ })).toBeEnabled();
    expect(screen.getByRole("tab", { name: /Breaks & Cases tab for statement run run-42/ })).toHaveTextContent("2");
    expect(screen.getByText(/Matching, tolerance, validation, and case-state decisions remain in reconciliation services/)).toBeInTheDocument();
  });

  it("updates reconciliation detail queue selection with accessible expanded state", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);

    await renderAccountingScreen(data, "/accounting/reconciliation");

    // The test viewport is the constrained layout: inspect the case, then return to the queue.
    await screen.findByRole("treegrid", { name: "Reconciliation break queue" });
    expect(await inspectReconciliationBreak(user)).toHaveTextContent("Cash variance over tolerance.");
    expect(screen.getByText("Review cash ledger entries before resolving.")).toBeInTheDocument();
    await backToBreakQueue(user);

    const nextRun = screen.getByRole("row", { name: "Inspect reconciliation run Intraday Vol Carry" });
    expect(nextRun).not.toHaveAttribute("aria-selected");
    expect(nextRun).toHaveAttribute("aria-expanded", "false");

    await user.click(nextRun);

    expect(nextRun).toHaveAttribute("aria-selected", "true");
    expect(nextRun).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Reconciliation detail for Intraday Vol Carry" })).toBeInTheDocument();
  });

  it("supports keyboard selection from the reconciliation detail queue table", async () => {
    const user = userEvent.setup();
    await renderAccountingScreen(data, "/accounting/reconciliation");

    const nextRun = screen.getByRole("row", { name: "Inspect reconciliation run Intraday Vol Carry" });
    nextRun.focus();

    await user.keyboard("{Enter}");

    expect(nextRun).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("region", { name: "Reconciliation detail for Intraday Vol Carry" })).toBeInTheDocument();
  });

  it("renders reconciliation detail queue empty state when no runs are available", async () => {
    await renderAccountingScreen({ ...data, reconciliationQueue: [] }, "/accounting/reconciliation");

    expect(screen.getByText("No reconciliation runs are available for this accounting scope.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "No reconciliation run selected" })).toHaveTextContent(
      "Reconciliation evidence is unavailable until workspace data includes at least one run."
    );
  });

  // The run-scoped trial-balance tests moved with their surface to
  // strategy-run-ledger-screen.test.tsx; Accounting no longer renders a run's ledger.

  it("reads the posted journal for the Accounting ledger surface and no longer hosts the run explorer", async () => {
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValueOnce([
      {
        periodId: "11111111-1111-1111-1111-111111111111",
        ledgerBookId: DEFAULT_BOOK_ID,
        fiscalYear: 2026,
        periodNo: 7,
        label: "July 2026",
        startDate: "2026-07-01",
        endDate: "2026-07-31",
        status: "HardClosed",
        openedAt: "2026-07-01T00:00:00Z",
        closedAt: "2026-08-02T00:00:00Z",
        version: 1
      }
    ]);
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValueOnce([
      {
        accountName: "Cash - Operating",
        accountType: "Asset",
        symbol: null,
        financialAccountId: "1000",
        debitTotal: 125000,
        creditTotal: 4500,
        balance: 120500,
        entryCount: 12,
        accountingBasis: "Primary"
      }
    ]);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValueOnce({
      periodId: "11111111-1111-1111-1111-111111111111",
      ledgerBookId: DEFAULT_BOOK_ID,
      fiscalYear: 2026,
      periodNo: 7,
      label: "July 2026",
      totalRevenue: 5000,
      totalExpenses: 1800,
      netIncome: 3200,
      periodOnPeriodVariance: null,
      openBreakCount: 0,
      signoffStatus: "SignedOff",
      completedAt: "2026-08-02T00:00:00Z",
      revenueLines: [],
      expenseLines: []
    });

    await renderAccountingScreen(data, "/accounting/ledger");

    // The Accounting workstream's primary trial balance comes from the period-scoped
    // posted-journal endpoints, not the strategy run's simulation ledger.
    const postedTable = await screen.findByRole("region", {
      name: "Primary trial balance lines for the posted journal for period July 2026"
    });
    expect(postedTable).toBeInTheDocument();
    expect(ledgerReportsApi.getLedgerPeriods).toHaveBeenCalledWith({ ledgerBookId: DEFAULT_BOOK_ID });
    expect(ledgerReportsApi.getLedgerPeriodTrialBalance).toHaveBeenCalledWith("11111111-1111-1111-1111-111111111111");
    expect(ledgerReportsApi.getLedgerPeriodPnlSummary).toHaveBeenCalledWith("11111111-1111-1111-1111-111111111111");
    expect(screen.getByText("Source: posted journal")).toBeInTheDocument();
    expect(screen.getByText("Signed off")).toBeInTheDocument();

    // The run-scoped explorer now lives under Strategy (/strategy/run-ledger). Accounting must
    // not render a strategy run's simulated ledger beside the fund's book.
    expect(screen.queryByRole("heading", { name: "Strategy Run Ledger Explorer" })).not.toBeInTheDocument();
    expect(screen.queryByText("Strategy run (simulation) — not the posted journal")).not.toBeInTheDocument();
  });

  it("runs ledger reporting export through the POST mutation instead of a GET link", async () => {
    const user = userEvent.setup();
    vi.mocked(api.runAnalysisExport).mockResolvedValueOnce({
      jobId: "export-1",
      success: true,
      status: "completed",
      profileId: "excel",
      symbols: [],
      filesGenerated: 2,
      totalRecords: 12,
      totalBytes: 2048,
      outputDirectory: "artifacts/exports/export-1",
      durationSeconds: 1.5,
      error: null,
      warnings: [],
      files: [],
      timestamp: "2026-01-01T00:00:00Z"
    });

    await renderAccountingScreen(data, "/accounting/ledger");

    await user.click(screen.getByRole("button", { name: "Run reporting export for Excel" }));

    expect(api.runAnalysisExport).toHaveBeenCalledWith("excel");
    expect(await screen.findByText("Export export-1 completed with 2 file(s), 12 record(s), and 2 KB. Output artifacts/exports/export-1.")).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Run reporting export" })).not.toBeInTheDocument();
  });

  it("surfaces the reporting export busy reason on the command button", async () => {
    const user = userEvent.setup();
    let finishExport!: () => void;
    vi.mocked(api.runAnalysisExport).mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          finishExport = () => resolve({
            jobId: "export-busy",
            success: true,
            status: "completed",
            profileId: "excel",
            symbols: [],
            filesGenerated: 1,
            totalRecords: 4,
            totalBytes: 1024,
            outputDirectory: "artifacts/exports/export-busy",
            durationSeconds: 1,
            error: null,
            warnings: [],
            files: [],
            timestamp: "2026-01-01T00:00:00Z"
          });
        })
    );

    await renderAccountingScreen(data, "/accounting/ledger");

    await user.click(screen.getByRole("button", { name: "Run reporting export for Excel" }));

    const busyButton = await screen.findByRole("button", { name: "Excel reporting export is already running" });
    expect(busyButton).toBeDisabled();
    expect(busyButton).toHaveAttribute("aria-busy", "true");
    expect(busyButton).toHaveAttribute("title", "Excel reporting export is already running.");
    expect(busyButton).toHaveTextContent("Export running...");

    finishExport();

    await waitFor(() => {
      expect(screen.getByText("Export export-busy completed with 1 file(s), 4 record(s), and 1 KB. Output artifacts/exports/export-busy.")).toBeInTheDocument();
    });
  });

  it("renders reporting profile detail state and updates selected profile", async () => {
    const user = userEvent.setup();
    const reportingData: AccountingWorkspaceResponse = {
      ...data,
      reporting: {
        ...data.reporting,
        profileCount: 2,
        recommendedProfiles: ["board"],
        reportPackTargets: ["board", "audit"],
        profiles: [
          ...data.reporting.profiles,
          {
            id: "board",
            name: "Board packet",
            targetTool: "Board",
            format: "Markdown",
            description: "Owner sign-off packet.",
            loaderScript: true,
            dataDictionary: false
          }
        ]
      }
    };

    await renderAccountingScreen(reportingData, "/accounting/reporting");

    expect(screen.getByRole("heading", { name: "Delivery Evidence", level: 2 })).toBeInTheDocument();
    expect(screen.queryByRole("tablist", { name: "Accounting routes" })).not.toBeInTheDocument();

    expect(screen.getByText("Report packet status")).toBeInTheDocument();
    expect(screen.getAllByText(/Board, Audit/).length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: "Inspect reporting profile Excel for Excel Xlsx" })).toHaveAttribute("aria-pressed", "true");

    await user.click(screen.getByRole("button", { name: "Inspect reporting profile Board packet for Board Markdown" }));

    expect(screen.getAllByText("Selected reporting profile - Board packet").length).toBeGreaterThan(0);
    expect(screen.getAllByText("MARKDOWN - Board").length).toBeGreaterThan(0);
    expect(screen.getByText("Dictionary missing")).toBeInTheDocument();
    expect(screen.getAllByText("Loader script").length).toBeGreaterThan(0);

    const detailPanel = screen.getByTestId("reporting-profile-detail");
    expect(detailPanel).toHaveClass("min-w-0", "overflow-hidden");
    expect(detailPanel.querySelector("dl > div")).toHaveClass("grid", "min-w-0");
  });

  it("adapts the hero copy for security-master deep links", async () => {
    await renderAccountingScreen(data, "/accounting/security-master?view=securities");

    expect(screen.getByRole("heading", { name: "Security & Instrument Explorer" })).toBeInTheDocument();
    expect(screen.getByLabelText("Explorer scope")).toHaveTextContent("Accounting");
    expect(screen.getByLabelText("Explorer scope")).toHaveTextContent("Security Master");
    expect(screen.getByLabelText("Saved explorer views")).toHaveTextContent("Instrument proof");
    expect(screen.getByLabelText("Applied explorer filters")).toHaveTextContent("No selection");
    expect(screen.getByLabelText("Security & Instrument Explorer proof actions")).toHaveTextContent("Open search");
    expect(screen.getAllByText("Security coverage").length).toBeGreaterThan(0);
  });

  it("opens the exact securityId deep link and preserves a subsequent manual selection through tab changes", async () => {
    const user = userEvent.setup();
    const explorer = await api.getFinancialRecordExplorer("security-instrument");
    const sourceRow = explorer.rows[0];
    const selectedRow = { ...sourceRow, recordId: "security-instrument:sec-dev-001", detail: { ...sourceRow.detail, recordId: "security-instrument:sec-dev-001" } };
    vi.mocked(api.getFinancialRecordExplorer).mockResolvedValueOnce({ ...explorer, rows: [selectedRow], selectedRecord: selectedRow.detail });
    vi.mocked(api.getSecurityIdentity).mockClear()
      .mockResolvedValueOnce(linkedSecurityIdentity("sec-linked", "Linked asset"))
      .mockResolvedValueOnce(linkedSecurityIdentity("22222222-2222-2222-2222-222222222222", "Apple Inc."));

    await renderAccountingScreen(data, "/accounting/security-master?securityId=sec-linked&fundAccountId=fund-alpha");
    await waitFor(() => expect(api.getSecurityIdentity).toHaveBeenCalledWith("sec-linked"));
    await waitFor(() => expect(screen.getByRole("region", { name: "Security Master command deck" })).toHaveTextContent("Linked asset"));
    expect(api.getSecurityIdentity).not.toHaveBeenCalledWith("sec-dev-001");

    enterAppleSecuritySearch();
    const row = await findAppleSecuritySearchRow();
    await user.click(row);
    await waitFor(() => expect(row).toHaveAttribute("aria-selected", "true"));
    const linkedLoads = vi.mocked(api.getSecurityIdentity).mock.calls.filter(([id]) => id === "sec-linked").length;
    await user.click(screen.getByRole("tab", { name: /^Evidence/ }));
    await waitFor(() => expect(row).toHaveAttribute("aria-selected", "true"));
    expect(vi.mocked(api.getSecurityIdentity).mock.calls.filter(([id]) => id === "sec-linked")).toHaveLength(linkedLoads);
  });

  it("consumes a changed securityId deep link without requiring the Security Master screen to remount", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getSecurityIdentity).mockClear()
      .mockResolvedValueOnce(linkedSecurityIdentity("sec-linked"))
      .mockResolvedValueOnce(linkedSecurityIdentity("sec-linked-next"));
    renderWithRouter(<><AccountingScreen data={data} /><Link to="/accounting/security-master?securityId=sec-linked-next&tab=reference">Open another linked asset</Link></>, {
      initialEntries: ["/accounting/security-master?securityId=sec-linked"]
    });
    await waitFor(() => expect(api.getSecurityIdentity).toHaveBeenCalledWith("sec-linked"));
    await user.click(screen.getByRole("link", { name: "Open another linked asset" }));
    await waitFor(() => expect(api.getSecurityIdentity).toHaveBeenCalledWith("sec-linked-next"));
    await waitFor(() => expect(screen.getByRole("region", { name: "Security Master command deck" })).toHaveTextContent("sec-linked-next"));
  });

  it("synchronizes a resolved explorer instrument with the Security Master command deck", async () => {
    const explorer = await api.getFinancialRecordExplorer("security-instrument");
    const sourceRow = explorer.rows[0];
    const selectedRow = {
      ...sourceRow,
      recordId: "security-instrument:sec-dev-001",
      detail: { ...sourceRow.detail, recordId: "security-instrument:sec-dev-001" }
    };
    vi.mocked(api.getFinancialRecordExplorer).mockResolvedValueOnce({
      ...explorer,
      sourceState: "No-host fixture projection from Security Master instrument coverage.",
      rows: [selectedRow],
      selectedRecord: selectedRow.detail
    });

    await renderAccountingScreen(data, "/accounting/security-master?view=securities");

    await waitFor(() => expect(api.getSecurityIdentity).toHaveBeenCalledWith("sec-dev-001"));
    const commandDeck = screen.getByRole("region", { name: "Security Master command deck" });
    await waitFor(() => expect(api.getSecurityDetail).toHaveBeenCalledWith("sec-dev-001", { allowDevelopmentFallback: false }));
    expect(commandDeck).toHaveTextContent("Apple Inc.");
    expect(commandDeck).not.toHaveTextContent("sec-dev-001");
    const explorerSummary = screen.getByLabelText("Explorer summary");
    await waitFor(() => expect(explorerSummary).toHaveTextContent("Review required"));
    expect(explorerSummary).not.toHaveTextContent("CoverageReady");
    expect(screen.getByText("Demo data: Security Master instrument coverage is loaded for review.")).toBeInTheDocument();
    expect(screen.queryByText(/No-host fixture projection/i)).not.toBeInTheDocument();
  });

  it("preserves an in-progress security query while explorer metadata loads", async () => {
    const user = userEvent.setup();
    const explorer = await api.getFinancialRecordExplorer("security-instrument");
    let resolveExplorer!: (value: typeof explorer) => void;
    vi.mocked(api.getFinancialRecordExplorer).mockImplementationOnce(() => new Promise((resolve) => {
      resolveExplorer = resolve;
    }));

    await renderAccountingScreen(data, "/accounting/security-master");

    const searchInput = screen.getByPlaceholderText("Search securities…");
    await user.type(searchInput, "AAPL");
    expect(screen.getByPlaceholderText("Search securities…")).toBe(searchInput);
    expect(screen.getByPlaceholderText("Search securities…")).toHaveValue("AAPL");

    resolveExplorer(explorer);

    await waitFor(() => {
      expect(screen.getByPlaceholderText("Search securities…")).toHaveValue("AAPL");
    });
  });

  it.each(["Bond", "Fixed Income"])("preserves a manually selected %s bond through detail tabs after the explorer selected another security", async (assetClass) => {
    const user = userEvent.setup();
    const explorer = await api.getFinancialRecordExplorer("security-instrument");
    const sourceRow = explorer.rows[0];
    const selectedRow = { ...sourceRow, recordId: "security-instrument:sec-dev-001", detail: { ...sourceRow.detail, recordId: "security-instrument:sec-dev-001" } };
    vi.mocked(api.getFinancialRecordExplorer).mockResolvedValueOnce({ ...explorer, rows: [selectedRow], selectedRecord: selectedRow.detail });
    const bondId = "33333333-3333-3333-3333-333333333333";
    vi.mocked(api.searchSecurities).mockResolvedValueOnce([{ securityId: bondId, displayName: "Reviewed corporate bond", status: "Active", classification: { assetClass, subType: "Corporate", primaryIdentifierKind: "Cusip", primaryIdentifierValue: "123456AB1" }, economicDefinition: { currency: "USD", version: 7, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, subType: "Corporate", assetFamily: "FixedIncome", issuerType: "Corporate" } }]);
    vi.mocked(api.getSecurityDetail).mockImplementation(async (securityId) => ({ securityId, displayName: securityId === bondId ? "Reviewed corporate bond" : "Apple Inc.", status: "Active", classification: { assetClass: securityId === bondId ? assetClass : "Equity", subType: "Corporate", primaryIdentifierKind: "Cusip", primaryIdentifierValue: "123456AB1" }, economicDefinition: { currency: "USD", version: 7, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, subType: "Corporate", assetFamily: "FixedIncome", issuerType: "Corporate" } }));
    vi.mocked(api.getSecurityIdentity).mockImplementation(async (securityId) => ({ securityId, displayName: securityId === bondId ? "Reviewed corporate bond" : "Apple Inc.", assetClass: securityId === bondId ? assetClass : "Equity", status: "Active", version: 7, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, identifiers: [], aliases: [] }));
    await renderAccountingScreen(data, "/accounting/security-master?view=securities");
    await waitFor(() => expect(api.getSecurityIdentity).toHaveBeenCalledWith("sec-dev-001"));
    await user.type(screen.getByPlaceholderText("Search securities…"), "bond");
    const row = await screen.findByRole("row", { name: /Reviewed corporate bond/ }, { timeout: SECURITY_MASTER_SEARCH_TIMEOUT_MS });
    await user.click(row);
    await waitFor(() => expect(row).toHaveAttribute("aria-selected", "true"));
    await user.click(screen.getByRole("tab", { name: /^Evidence/ }));
    expect(await screen.findByRole("heading", { name: "Bond analytics" })).toBeInTheDocument();
    expect(row).toHaveAttribute("aria-selected", "true");
    expect(screen.getByLabelText("Clean price / 100")).toHaveValue("");
  });

  it("opens the exact deep-linked bond without search and ignores the explorer's delayed default", async () => {
    const bondId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    const bond: SecurityMasterEntry = { securityId: bondId, displayName: "Direct bond", status: "Active", classification: { assetClass: "Bond", subType: "Corporate", primaryIdentifierKind: "Cusip", primaryIdentifierValue: "123456AB1" }, economicDefinition: { currency: "USD", version: 7, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, subType: "Corporate", assetFamily: "FixedIncome", issuerType: "Corporate" } };
    const explorer = await api.getFinancialRecordExplorer("security-instrument");
    let finishExplorer!: (value: typeof explorer) => void;
    vi.mocked(api.getFinancialRecordExplorer).mockImplementationOnce(() => new Promise(resolve => { finishExplorer = resolve; }));
    vi.mocked(api.getSecurityDetail).mockResolvedValueOnce(bond);
    vi.mocked(api.getSecurityIdentity).mockResolvedValueOnce({ securityId: bondId, displayName: bond.displayName, assetClass: "Bond", status: "Active", version: 7, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, identifiers: [], aliases: [] });
    await renderAccountingScreen(data, `/accounting/security-master?securityId=${bondId.toUpperCase()}&tab=evidence&bondAction=analytics`);
    expect(await screen.findByRole("heading", { name: "Bond analytics" })).toBeInTheDocument();
    expect(api.getSecurityDetail).toHaveBeenCalledWith(bondId.toUpperCase(), expect.objectContaining({ allowDevelopmentFallback: false }));
    expect(document.getElementById("bond-analytics-action")).toHaveFocus();
    finishExplorer(explorer);
    await waitForAsyncEffects();
    expect(api.getSecurityIdentity).toHaveBeenLastCalledWith(bondId.toUpperCase());
    expect(screen.getByRole("heading", { name: "Bond analytics" })).toBeInTheDocument();
  });

  it("replaces the automatic explorer selection so Back leaves Security Master in one step", async () => {
    const user = userEvent.setup();
    const securityId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    const explorer = await api.getFinancialRecordExplorer("security-instrument");
    const row = { ...explorer.rows[0], recordId: `security-instrument:${securityId}`, detail: { ...explorer.rows[0].detail, recordId: `security-instrument:${securityId}` } };
    vi.mocked(api.getFinancialRecordExplorer).mockResolvedValueOnce({ ...explorer, rows: [row], selectedRecord: row.detail });
    renderWithRouter(<><AccountingScreen data={data} /><AccountingHistoryProbe /></>, {
      initialEntries: ["/portfolio", "/accounting/security-master?fundAccountId=fund-alpha&tab=reference&view=securities#bond-ladders"]
    });
    const route = () => new URL(screen.getByLabelText("Accounting route").textContent!, "https://meridian.test");
    await waitFor(() => expect(route().searchParams.get("securityId")).toBe(securityId));
    expect(route().searchParams.get("fundAccountId")).toBe("fund-alpha");
    expect(route().searchParams.get("tab")).toBe("reference");
    expect(route().hash).toBe("#bond-ladders");

    await user.click(screen.getByRole("button", { name: "History back" }));
    await waitFor(() => expect(route().pathname).toBe("/portfolio"));
    await user.click(screen.getByRole("button", { name: "History forward" }));
    await waitFor(() => expect(route().searchParams.get("securityId")).toBe(securityId));
    await user.click(screen.getByRole("button", { name: "History back" }));
    await waitFor(() => expect(route().pathname).toBe("/portfolio"));
  });

  it("pushes explicit explorer choices and restores exact instruments with Back and Forward", async () => {
    const user = userEvent.setup();
    const firstId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    const secondId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    const explorer = await api.getFinancialRecordExplorer("security-instrument");
    const first = { ...explorer.rows[0], recordId: `security-instrument:${firstId}`, detail: { ...explorer.rows[0].detail, recordId: `security-instrument:${firstId}` } };
    const second = { ...first, recordId: `security-instrument:${secondId}`, label: "Second instrument", cells: first.cells.map(cell => cell.columnId === "name" ? { ...cell, displayValue: "Second instrument" } : cell), detail: { ...first.detail, recordId: `security-instrument:${secondId}`, title: "Second instrument" } };
    vi.mocked(api.getFinancialRecordExplorer).mockResolvedValueOnce({ ...explorer, rows: [first, second], selectedRecord: first.detail });
    renderWithRouter(<><AccountingScreen data={data} /><AccountingHistoryProbe /></>, {
      initialEntries: [`/accounting/security-master?securityId=${firstId}&fundAccountId=fund-alpha&tab=reference&view=securities#bond-ladders`]
    });
    const route = () => new URL(screen.getByLabelText("Accounting route").textContent!, "https://meridian.test");
    const grid = await screen.findByRole("grid", { name: "Security & Instrument Explorer records" });
    await user.click(within(grid).getByRole("row", { name: /Second instrument/ }));
    await waitFor(() => expect(route().searchParams.get("securityId")).toBe(secondId));
    await user.click(screen.getByRole("button", { name: "History back" }));
    await waitFor(() => expect(route().searchParams.get("securityId")).toBe(firstId));
    await waitFor(() => expect(api.getSecurityDetail).toHaveBeenLastCalledWith(firstId, { allowDevelopmentFallback: false }));
    await user.click(screen.getByRole("button", { name: "History forward" }));
    await waitFor(() => expect(route().searchParams.get("securityId")).toBe(secondId));
    await waitFor(() => expect(api.getSecurityDetail).toHaveBeenLastCalledWith(secondId, { allowDevelopmentFallback: false }));
    expect(route().searchParams.get("fundAccountId")).toBe("fund-alpha");
    expect(route().searchParams.get("tab")).toBe("reference");
    expect(route().hash).toBe("#bond-ladders");
  });

  it("offers issuer and maturity ladders before a security is selected", async () => {
    vi.mocked(api.getFinancialRecordExplorer).mockRejectedValueOnce(new Error("Explorer unavailable"));
    await renderAccountingScreen(data, "/accounting/security-master#bond-ladders");
    expect(screen.getByRole("region", { name: "Bond reference ladders" })).toBeVisible();
    expect(screen.getByRole("button", { name: "Load ladder" })).toBeEnabled();
    expect(screen.queryByRole("tab", { name: /^Identity/ })).not.toBeInTheDocument();
  });

  it.each([
    ["the operator inbox's saved-study link", "/accounting/security-master#saved-bond-studies", "Saved bond studies"],
    ["the documented rate-repair link", "/accounting/security-master?rateRepair=queue", "Governed rate-unit repairs"]
  ])("opens the tool that %s points to", async (_link, route, region) => {
    vi.mocked(api.getFinancialRecordExplorer).mockRejectedValueOnce(new Error("Explorer unavailable"));
    await renderAccountingScreen(data, route);
    expect(await screen.findByRole("region", { name: region })).toBeVisible();
  });

  it("returns to the exact ladder row through the route hash while retaining the query and instrument", async () => {
    const user = userEvent.setup();
    const bondId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    const bond: SecurityMasterEntry = { securityId: bondId, displayName: "Ladder return bond", status: "Active", classification: { assetClass: "Bond", subType: "Corporate", primaryIdentifierKind: "Cusip", primaryIdentifierValue: "123456AB1" }, economicDefinition: { currency: "USD", version: 7, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, subType: "Corporate", assetFamily: "FixedIncome", issuerType: "Corporate" } };
    vi.mocked(api.getFinancialRecordExplorer).mockRejectedValueOnce(new Error("Explorer unavailable"));
    vi.mocked(api.getSecurityDetail).mockResolvedValueOnce(bond);
    vi.mocked(api.getSecurityIdentity).mockResolvedValueOnce({ securityId: bondId, displayName: bond.displayName, assetClass: "Bond", status: "Active", version: 7, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, identifiers: [], aliases: [] });
    const issuerPage = vi.spyOn(bondReferenceApi, "getBondIssuerLadderPage").mockResolvedValueOnce({ items: [{ securityId: bondId, displayName: bond.displayName, currency: "USD", issuerName: "Synthetic issuer", seniority: null, primaryIdentifier: "123456AB1", lifecycle: null, version: 7 }], nextCursor: null });
    try {
      renderWithRouter(<><AccountingScreen data={data} /><AccountingRouteProbe /></>, { initialEntries: ["/accounting/security-master?fundAccountId=fund-alpha&view=tools"] });
      await user.type(screen.getByLabelText("Issuer name", { exact: true }), "Synthetic issuer");
      await user.click(screen.getByRole("button", { name: "Load ladder" }));
      const row = await screen.findByRole("button", { name: bond.displayName });
      const rowTarget = bondLadderRowId(bondId);
      const rowHash = `#${encodeURIComponent(rowTarget)}`;
      expect(row).toHaveAttribute("id", rowTarget);
      await user.click(row);
      const returnButton = await screen.findByRole("button", { name: "Return to bond ladder" });
      expect(screen.getByLabelText("Accounting route")).toHaveTextContent("#security-detail-page-title");

      // Check emitted navigation independently of animation scheduling; browser acceptance
      // exercises the real shell and local scroll/focus effects together.
      const frame = vi.spyOn(window, "requestAnimationFrame").mockReturnValue(0);
      try {
        await user.click(returnButton);
        await waitFor(() => expect(screen.getByLabelText("Accounting route")).toHaveTextContent(rowHash));
        const route = new URL(screen.getByLabelText("Accounting route").textContent!, "http://localhost");
        expect(route.hash).toBe(rowHash);
        expect(route.searchParams.get("securityId")).toBe(bondId);
        expect(route.searchParams.get("fundAccountId")).toBe("fund-alpha");
        expect(route.searchParams.get("tab")).toBe("reference");
        expect(document.getElementById(decodeURIComponent(route.hash.slice(1)))).toBe(row);
        expect(screen.getByLabelText("Issuer name", { exact: true })).toHaveValue("Synthetic issuer");
      } finally {
        frame.mockRestore();
      }
    } finally {
      issuerPage.mockRestore();
    }
  });

  it("announces security search failures as alerts", async () => {
    vi.mocked(api.searchSecurities).mockRejectedValueOnce(new Error("Provider offline"));

    await renderAccountingScreen(data, "/accounting/security-master");

    enterAppleSecuritySearch();

    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent("Security search failed: Provider offline");
    }, { timeout: SECURITY_MASTER_SEARCH_TIMEOUT_MS });
  });

  it("accepts and renders alias rows inside identity drill-in for accounting workflows", async () => {
    const user = userEvent.setup();
    vi.mocked(api.searchSecurities).mockResolvedValueOnce([
      {
        securityId: "sec-1",
        displayName: "Apple Inc.",
        status: "Active",
        classification: {
          assetClass: "Equity",
          subType: "CommonStock",
          primaryIdentifierKind: "Ticker",
          primaryIdentifierValue: "AAPL"
        },
        economicDefinition: {
          currency: "USD",
          version: 3,
          effectiveFrom: "2024-01-01T00:00:00Z",
          effectiveTo: null,
          subType: "CommonStock",
          assetFamily: "Equity",
          issuerType: "Corporate"
        }
      }
    ]);
    vi.mocked(api.getSecurityIdentity).mockResolvedValueOnce({
      securityId: "sec-1",
      displayName: "Apple Inc.",
      assetClass: "Equity",
      status: "Active",
      version: 3,
      effectiveFrom: "2024-01-01T00:00:00Z",
      effectiveTo: null,
      identifiers: [
        {
          kind: "Ticker",
          value: "AAPL",
          isPrimary: true,
          validFrom: "2024-01-01T00:00:00Z",
          validTo: null,
          provider: "Bloomberg"
        }
      ],
      aliases: [
        {
          aliasId: "alias-1",
          securityId: "sec-1",
          aliasKind: "ProviderSymbol",
          aliasValue: "AAPL.OQ",
          provider: "Nasdaq",
          scope: "Collector",
          reason: "Market data source mapping",
          createdBy: "ops.gov",
          createdAt: "2025-01-01T00:00:00Z",
          validFrom: "2025-01-01T00:00:00Z",
          validTo: null,
          isEnabled: true
        }
      ]
    });
    await renderAccountingScreen(data, "/accounting/security-master");

    enterAppleSecuritySearch();
    const securityRow = await findAppleSecuritySearchRow();
    expect(securityRow).toHaveAttribute("aria-controls", "security-master-identity-detail");
    expect(securityRow).toHaveAttribute("aria-expanded", "false");
    await user.click(securityRow);

    await waitFor(() => expect(securityRow).toHaveAttribute("aria-expanded", "true"));
    expect(securityRow).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("tab", { name: /^Identity\b/i })).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("heading", { name: "Security search" })).toBeInTheDocument();
    expect(await screen.findByText(/Identity drill-in · Apple Inc\./i)).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Security identity detail for Apple Inc." })).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Identifiers for Apple Inc." })).toBeInTheDocument();
    expect(screen.getByRole("row", {
      name: "Ticker AAPL, Primary, provider Bloomberg, valid Jan 1, 2024 – active"
    })).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Aliases for Apple Inc." })).toBeInTheDocument();
    expect(screen.getByText("AAPL.OQ")).toBeInTheDocument();
    expect(screen.getByText("Collector")).toBeInTheDocument();
  });

  it("renders reference coverage using authoritative identifiers and currency after selecting a security", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getSecurityDetail).mockImplementation(async (securityId) => ({
      securityId,
      displayName: "Reviewed reference instrument",
      status: "Active",
      classification: { assetClass: "Bond", subType: "Corporate", primaryIdentifierKind: "Isin", primaryIdentifierValue: "FR0000000001" },
      economicDefinition: { currency: "EUR", version: 7, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null, subType: "Corporate", assetFamily: "FixedIncome", issuerType: "Corporate" }
    }));

    await renderAccountingScreen(data, "/accounting/security-master");

    enterAppleSecuritySearch();
    const securityRow = await findAppleSecuritySearchRow();
    await user.click(securityRow);
    await user.click(screen.getByRole("tab", { name: /^Reference data\b/i }));

    expect(await screen.findByRole("heading", { name: "Multi-asset reference data" })).toBeInTheDocument();
    expect(api.getReferenceDataWorkbenchCoverage).toHaveBeenCalledWith(expect.objectContaining({
      securityId: "22222222-2222-2222-2222-222222222222",
      primaryIdentifierKind: "Isin",
      primaryIdentifierValue: "FR0000000001",
      currency: "EUR"
    }));

    const table = screen.getByRole("treegrid", {
      name: /Reference data source coverage for 22222222-2222-2222-2222-222222222222/
    });
    expect(within(table).getByText("Bond reference")).toBeInTheDocument();
    expect(within(table).getByText("Option chain import")).toBeInTheDocument();
    expect(screen.getByText(/couponRate/)).toBeInTheDocument();
  });

  it("opens Security Master reference data from tab deep links", async () => {
    const user = userEvent.setup();

    await renderAccountingScreen(data, "/accounting/security-master?tab=reference");

    enterAppleSecuritySearch();
    await user.click(await findAppleSecuritySearchRow());

    expect(screen.getByRole("tab", { name: /^Reference data\b/i })).toHaveAttribute("aria-selected", "true");
    expect(await screen.findByRole("heading", { name: "Multi-asset reference data" })).toBeInTheDocument();
  });

  it("replaces the Security Master review queues with a note when the Security master switch is off", async () => {
    renderWithRouter(<AccountingScreen data={data} securityMasterReviewEnabled={false} />, {
      initialEntries: ["/accounting/security-master"]
    });
    await waitForAsyncEffects();

    expect(screen.getByTestId("security-master-review-switched-off")).toHaveTextContent(
      "Security Master review queues are switched off"
    );
    expect(screen.getByRole("heading", { name: /Identifier conflicts/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /^Open exceptions/ })).not.toBeInTheDocument();
    expect(reviewQueueApi.listSecurityMasterExceptionCases).not.toHaveBeenCalled();
  });

  it("lands on outstanding work without choosing a security, and opens a case's record from its queue", async () => {
    const user = userEvent.setup();
    vi.mocked(reviewQueueApi.listSecurityMasterExceptionCases).mockResolvedValueOnce([{
      row: {
        caseId: "case-1", caseKey: "case-1", category: "Conflict", ruleCode: "conflict", securityId: "sec-case", severity: "High",
        title: "Maturity differs between sources", detail: "Two sources disagree.", status: "Open", assignee: null,
        openedAt: "2026-12-22T00:00:00Z", lastSeenAt: "2026-12-22T00:00:00Z", slaDueAt: "2026-12-23T00:00:00Z", closedAt: null, closedReason: null
      },
      slaBreached: true, ageHours: 30
    }]);
    vi.mocked(reviewQueueApi.listSecurityMasterHeldAmendments).mockRejectedValueOnce(new Error("Held queue offline"));
    vi.mocked(api.getSecurityIdentity).mockClear();
    renderWithRouter(<><AccountingScreen data={data} /><AccountingHistoryProbe /></>, {
      initialEntries: ["/accounting/security-master?fundAccountId=fund-alpha"]
    });
    const route = () => new URL(screen.getByLabelText("Accounting route").textContent!, "https://meridian.test");

    expect(await screen.findByRole("button", { name: "Open exceptions 1 1 past SLA." })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Changes in review 0 Nothing is awaiting action." })).toBeInTheDocument();
    // A queue that could not be read is never counted as empty.
    expect(await screen.findByRole("button", { name: /^Held amendments Not available/ })).toBeInTheDocument();
    expect(screen.getByRole("tab", { name: "Needs attention" })).toHaveAttribute("aria-selected", "true");
    expect(api.getSecurityIdentity).not.toHaveBeenCalled();
    expect(route().searchParams.get("securityId")).toBeNull();

    await user.click(screen.getByRole("button", { name: /^Open exceptions/ }));
    expect(document.getElementById("security-master-exceptions")).toHaveFocus();

    await user.click(within(screen.getByLabelText("Security Master exception queue")).getByRole("button", { name: "Open security" }));
    await waitFor(() => expect(api.getSecurityIdentity).toHaveBeenCalledWith("sec-case"));
    expect(screen.getByRole("tab", { name: "Securities" })).toHaveAttribute("aria-selected", "true");
    expect(route().searchParams.get("fundAccountId")).toBe("fund-alpha");
    expect(route().hash).toBe("#security-detail-page-title");

    await user.click(screen.getByRole("button", { name: "History back" }));
    await waitFor(() => expect(screen.getByRole("tab", { name: "Needs attention" })).toHaveAttribute("aria-selected", "true"));
  });

  it("does not leave the landing view when the explorer finishes loading behind it", async () => {
    const user = userEvent.setup();
    const explorer = await api.getFinancialRecordExplorer("security-instrument");
    let finishExplorer!: (value: typeof explorer) => void;
    vi.mocked(api.getFinancialRecordExplorer).mockImplementationOnce(() => new Promise((resolve) => { finishExplorer = resolve; }));
    const row = { ...explorer.rows[0], recordId: "security-instrument:sec-dev-001", detail: { ...explorer.rows[0].detail, recordId: "security-instrument:sec-dev-001" } };
    await renderAccountingScreen(data, "/accounting/security-master?view=securities");
    await user.click(screen.getByRole("tab", { name: "Needs attention" }));
    finishExplorer({ ...explorer, rows: [row], selectedRecord: row.detail });
    await waitForAsyncEffects();
    expect(screen.getByRole("tab", { name: "Needs attention" })).toHaveAttribute("aria-selected", "true");

    await user.click(screen.getByRole("tab", { name: "Securities" }));
    await waitFor(() => expect(api.getSecurityIdentity).toHaveBeenCalledWith("sec-dev-001"));
  });;

  it("falls back to the Security Master identity tab for invalid tab deep links", async () => {
    const user = userEvent.setup();

    await renderAccountingScreen(data, "/accounting/security-master?tab=unknown");

    enterAppleSecuritySearch();
    await user.click(await findAppleSecuritySearchRow());

    expect(screen.getByRole("tab", { name: /^Identity\b/i })).toHaveAttribute("aria-selected", "true");
    expect(document.getElementById("security-master-identity-tab-panel")).not.toHaveAttribute("hidden");
  });

  it("updates Security Master drill-in tabs in the route without clearing the selected row", async () => {
    const user = userEvent.setup();
    const { onLocationChange } = await renderAccountingScreenWithLocation(
      data,
      "/accounting/security-master?fundAccountId=fund-alpha"
    );

    enterAppleSecuritySearch();
    const securityRow = await findAppleSecuritySearchRow();
    await user.click(securityRow);
    await waitFor(() => expect(securityRow).toHaveAttribute("aria-selected", "true"));

    await user.click(screen.getByRole("tab", { name: /^Passport & controls\b/i }));

    expect(screen.getByRole("tab", { name: /^Passport & controls\b/i })).toHaveAttribute("aria-selected", "true");
    expect(securityRow).toHaveAttribute("aria-selected", "true");
    await waitFor(() => {
      const calls = onLocationChange.mock.calls;
      const latestSearch = calls[calls.length - 1]?.[0] ?? "";
      const params = new URLSearchParams(latestSearch);
      expect(params.get("fundAccountId")).toBe("fund-alpha");
      expect(params.get("tab")).toBe("passport");
    });
  });

  it("selects Security Master search rows with keyboard-expanded detail linkage", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getOperatorOverrides).mockResolvedValueOnce({
      securityId: "sec-1",
      values: {
        issuer: "Apple Inc.",
        couponRate: "5.25",
        finalMaturity: "2032-06-30"
      },
      updatedBy: "ops",
      updatedAt: "2026-05-12T10:00:00Z"
    });
    vi.mocked(api.searchSecurities).mockResolvedValueOnce([
      {
        securityId: "sec-1",
        displayName: "Apple Inc.",
        status: "Active",
        classification: {
          assetClass: "Equity",
          subType: "CommonStock",
          primaryIdentifierKind: "Ticker",
          primaryIdentifierValue: "AAPL"
        },
        economicDefinition: {
          currency: "USD",
          version: 3,
          effectiveFrom: "2024-01-01T00:00:00Z",
          effectiveTo: null,
          subType: "CommonStock",
          assetFamily: "Equity",
          issuerType: "Corporate"
        }
      }
    ]);
    vi.mocked(api.getSecurityIdentity).mockResolvedValueOnce({
      securityId: "sec-1",
      displayName: "Apple Inc.",
      assetClass: "Equity",
      status: "Active",
      version: 3,
      effectiveFrom: "2024-01-01T00:00:00Z",
      effectiveTo: null,
      identifiers: [],
      aliases: []
    });
    vi.mocked(api.getSecurityTrustSnapshot).mockResolvedValue(securityTrustSnapshot);

    await renderAccountingScreen(data, "/accounting/security-master");

    enterAppleSecuritySearch();
    const securityRow = await findAppleSecuritySearchRow();

    securityRow.focus();
    await user.keyboard("[Enter]");

    expect(securityRow).toHaveAttribute("aria-controls", "security-master-identity-detail");
    expect(securityRow).toHaveAttribute("aria-expanded", "true");
    const identitySummary = await screen.findByRole("region", { name: "Security identity detail for Apple Inc." });
    expect(identitySummary).not.toHaveTextContent("sec-1");
    const identityReferences = screen.getByText("Identity record references").closest("details");
    expect(identityReferences).not.toHaveAttribute("open");
    expect(within(identityReferences!).getByText("sec-1")).toBeInTheDocument();
    const record = screen.getByRole("region", { name: "Apple Inc." });
    expect(await within(record).findByText("Trust is blocked by 1 open conflict.")).toBeInTheDocument();
    expect(within(record).getAllByText("Trust", { selector: "dt" })[0].parentElement).toHaveTextContent("Blocked65 of 100");
    await user.click(within(record).getByRole("button", { name: "Review 1 open conflict" }));
    expect(screen.getByRole("tab", { name: /^Passport/ })).toHaveAttribute("aria-selected", "true");
    expect(screen.getByText("Security details")).toBeInTheDocument();
    expect(await screen.findByText("2 hidden overrides")).toBeInTheDocument();
    expect(screen.queryByText("Coupon Rate (%)")).not.toBeInTheDocument();
    expect(screen.queryByText("Final Maturity")).not.toBeInTheDocument();
    expect(screen.queryByText("S&P Rating")).not.toBeInTheDocument();
  });

  it("renders cash-flow schedules as selectable dense evidence with a detail panel", async () => {
    const user = userEvent.setup();
    vi.mocked(api.searchSecurities).mockResolvedValueOnce([
      {
        securityId: "sec-1",
        displayName: "Apple Inc.",
        status: "Active",
        classification: {
          assetClass: "Fixed Income",
          subType: "CorporateBond",
          primaryIdentifierKind: "CUSIP",
          primaryIdentifierValue: "037833AB1"
        },
        economicDefinition: {
          currency: "USD",
          version: 3,
          effectiveFrom: "2024-01-01T00:00:00Z",
          effectiveTo: null,
          subType: "CorporateBond",
          assetFamily: "Credit",
          issuerType: "Corporate"
        }
      }
    ]);
    vi.mocked(api.getSecurityIdentity).mockResolvedValueOnce({
      securityId: "sec-1",
      displayName: "Apple Inc.",
      assetClass: "Fixed Income",
      status: "Active",
      version: 3,
      effectiveFrom: "2024-01-01T00:00:00Z",
      effectiveTo: null,
      identifiers: [],
      aliases: []
    });

    const openLots = securityTrustSnapshot.openLotReadModel!;
    const firstLot = openLots.lots[0];
    vi.mocked(api.getSecurityTrustSnapshot).mockResolvedValueOnce({
      ...securityTrustSnapshot,
      openLotReadModel: {
        ...openLots,
        lots: [firstLot, { ...firstLot, runId: "run-73", sourceRecordId: "separate-run-source" }]
      }
    });

    await renderAccountingScreen(data, "/accounting/security-master");

    enterAppleSecuritySearch();
    await user.click(await findAppleSecuritySearchRow());
    await user.click(screen.getByRole("tab", { name: /^Schedules\b/i }));

    const table = await screen.findByRole("treegrid", { name: "Cash-flow and factor schedules for sec-1" });
    expect(table).toHaveTextContent("sched-1-coupon");
    const couponRow = screen.getByRole("row", { name: "Inspect schedule event Coupon for sec-1 on May 15, 2026" });
    const principalRow = screen.getByRole("row", { name: "Inspect schedule event Principal for sec-1 on Nov 15, 2026" });
    expect(couponRow).toHaveAttribute("aria-selected", "true");
    expect(couponRow).toHaveAttribute("aria-controls", "security-schedule-detail-panel");
    expect(screen.getByRole("region", { name: "Cash-flow schedule detail for Coupon on sec-1" })).toHaveTextContent("Posted");

    principalRow.focus();
    await user.keyboard("{Enter}");

    expect(principalRow).toHaveAttribute("aria-selected", "true");
    expect(principalRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Cash-flow schedule detail for Principal on sec-1" })).toHaveTextContent("126,250 USD");
    expect(screen.getByRole("toolbar", { name: "Cash-flow schedule status for sec-1" })).toHaveTextContent("2");

    await user.click(screen.getByRole("tab", { name: /^Lots\b/i }));

    expect(screen.getByRole("treegrid", { name: "Open lot summary for sec-1" })).toHaveTextContent("lot-1");
    expect(screen.getByRole("row", { name: "Inspect open lot lot-1 for AAPL in run run-42" })).toHaveAttribute("aria-controls", "security-open-lot-detail-panel");
    expect(screen.getByRole("region", { name: "Open lot detail for lot-1 on AAPL" })).toHaveTextContent("85,500");
    const otherRunLot = screen.getByRole("row", { name: "Inspect open lot lot-1 for AAPL in run run-73" });
    otherRunLot.focus();
    await user.keyboard("{Enter}");
    expect(otherRunLot).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("region", { name: "Open lot detail for lot-1 on AAPL" })).toHaveTextContent("separate-run-source");
  });

  it("renders corporate actions as selectable dense evidence with a detail panel", async () => {
    const user = userEvent.setup();
    vi.mocked(api.searchSecurities).mockResolvedValueOnce([
      {
        securityId: "sec-1",
        displayName: "Apple Inc.",
        status: "Active",
        classification: {
          assetClass: "Equity",
          subType: "CommonStock",
          primaryIdentifierKind: "Ticker",
          primaryIdentifierValue: "AAPL"
        },
        economicDefinition: {
          currency: "USD",
          version: 3,
          effectiveFrom: "2024-01-01T00:00:00Z",
          effectiveTo: null,
          subType: "CommonStock",
          assetFamily: "Equity",
          issuerType: "Corporate"
        }
      }
    ]);
    vi.mocked(api.getSecurityIdentity).mockResolvedValueOnce({
      securityId: "sec-1",
      displayName: "Apple Inc.",
      assetClass: "Equity",
      status: "Active",
      version: 3,
      effectiveFrom: "2024-01-01T00:00:00Z",
      effectiveTo: null,
      identifiers: [],
      aliases: []
    });
    vi.mocked(api.getCorporateActions).mockResolvedValueOnce(corporateActions);

    await renderAccountingScreen(data, "/accounting/security-master");

    enterAppleSecuritySearch();
    await user.click(await findAppleSecuritySearchRow());
    await user.click(screen.getByRole("tab", { name: /^Schedules\b/i }));

    const table = await screen.findByRole("treegrid", { name: "Corporate actions for sec-1" });
    expect(table).toBeInTheDocument();
    const dividendRow = screen.getByRole("row", { name: "Inspect corporate action Dividend for sec-1" });
    const splitRow = screen.getByRole("row", { name: "Inspect corporate action Stock split for sec-1" });
    expect(dividendRow).toHaveAttribute("aria-selected", "true");
    expect(dividendRow).toHaveAttribute("aria-controls", "corporate-action-detail-panel");
    expect(screen.getByRole("region", { name: "Corporate action detail for Dividend on sec-1" })).toHaveTextContent("0.24 USD / share");

    splitRow.focus();
    await user.keyboard("{Enter}");

    expect(splitRow).toHaveAttribute("aria-selected", "true");
    expect(splitRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Corporate action detail for Stock split on sec-1" })).toHaveTextContent("4:1 split");
    expect(screen.getByRole("region", { name: "Corporate action detail for Stock split on sec-1" })).toHaveTextContent("Pay date unavailable");
  });

  it("renders provider-specific security conflict actions", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getSecurityConflicts).mockResolvedValueOnce([securityConflict]);
    vi.mocked(api.resolveSecurityConflict).mockResolvedValueOnce({
      ...securityConflict,
      status: "Resolved"
    });

    await renderAccountingScreen(data, "/accounting/security-master");

    expect(await screen.findByRole("group", { name: /Identifier conflict conflict-1/i })).toBeInTheDocument();
    await user.click(screen.getByRole("tab", { name: "Securities" }));
    const conflictSummary = within(screen.getByLabelText("Explorer summary")).getByText("Open conflicts").parentElement;
    expect(conflictSummary).toHaveTextContent("1");
    expect(screen.getByLabelText("Applied explorer filters")).toHaveTextContent("1 open");
    await user.click(screen.getByRole("tab", { name: "Needs attention" }));
    expect(screen.getByText("Bloomberg → security sec-1")).toBeInTheDocument();
    expect(screen.getByText("Refinitiv → security sec-2")).toBeInTheDocument();

    const useBloomberg = screen.getByRole("button", {
      name: "Resolve identifier conflict conflict-1 on identifiers.CUSIP with Bloomberg value sec-1"
    });
    expect(useBloomberg).toHaveTextContent("Use Bloomberg");

    await user.click(useBloomberg);

    // The decision is reviewed first: nothing is sent, and no reason is filled in for the operator.
    const review = screen.getByRole("dialog", { name: "Resolve identifier conflict" });
    expect(api.resolveSecurityConflict).not.toHaveBeenCalled();
    expect(within(review).getByTestId("decision-review-subject")).toHaveTextContent("Bloomberg → security sec-1");
    expect(within(review).getByTestId("decision-review-subject")).toHaveTextContent("Refinitiv → security sec-2");
    expect(within(review).getByTestId("decision-review-consequence")).toHaveTextContent("The Bloomberg value becomes the retained value");
    const reason = within(review).getByRole("textbox", { name: "Reason (required)" });
    expect(reason).toHaveValue("");
    const confirm = within(review).getByRole("button", { name: "Use Bloomberg" });
    expect(confirm).toBeDisabled();

    await user.type(reason, "Bloomberg CUSIP matches the custodian statement.");
    await user.click(confirm);

    expect(api.resolveSecurityConflict).toHaveBeenCalledExactlyOnceWith({
      conflictId: "conflict-1",
      resolution: "AcceptA",
      resolvedBy: "operator",
      reason: "Bloomberg CUSIP matches the custodian statement."
    }, expect.objectContaining({ signal: expect.any(AbortSignal) }));
    expect(await screen.findByTestId("decision-review-receipt")).toHaveTextContent("Bloomberg CUSIP matches the custodian statement.");
  });

  it("surfaces Security Master conflict action disabled reasons while resolving", async () => {
    const user = userEvent.setup();
    let finishResolve!: () => void;
    vi.mocked(api.getSecurityConflicts).mockResolvedValueOnce([securityConflict]);
    vi.mocked(api.resolveSecurityConflict).mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          finishResolve = () => resolve({
            ...securityConflict,
            status: "Resolved"
          });
        })
    );

    await renderAccountingScreen(data, "/accounting/security-master");

    const useBloomberg = await screen.findByRole("button", {
      name: "Resolve identifier conflict conflict-1 on identifiers.CUSIP with Bloomberg value sec-1"
    });

    await user.click(useBloomberg);
    const review = screen.getByRole("dialog", { name: "Resolve identifier conflict" });
    await user.type(within(review).getByRole("textbox", { name: "Reason (required)" }), "Bloomberg CUSIP matches the custodian statement.");
    await user.click(within(review).getByRole("button", { name: "Use Bloomberg" }));

    const disabledReason = "Resolution is already in progress for identifier conflict conflict-1.";
    const disabledUseBloomberg = await screen.findByRole("button", {
      name: `Resolve identifier conflict conflict-1 on identifiers.CUSIP with Bloomberg value sec-1. Disabled: ${disabledReason}`
    });
    expect(disabledUseBloomberg).toBeDisabled();
    expect(disabledUseBloomberg).toHaveAttribute("title", disabledReason);
    expect(screen.getByRole("button", {
      name: `Dismiss identifier conflict conflict-1 on identifiers.CUSIP. Disabled: ${disabledReason}`
    })).toHaveAttribute("title", disabledReason);
    expect(screen.getByText("Resolving identifier conflict conflict-1.")).toHaveAttribute("role", "status");
    const refreshDisabledReason = "Wait until identifier conflict conflict-1 finishes resolving before refreshing the conflict queue.";
    expect(screen.queryByRole("button", { name: /Security Master identifier conflicts|while identifier conflict conflict-1 is resolving/ })).not.toBeInTheDocument();
    expect(screen.getByText(refreshDisabledReason)).toHaveAttribute("role", "status");

    finishResolve();

    await waitFor(() => {
      expect(screen.queryByRole("button", { name: /Disabled: Resolution is already in progress/ })).not.toBeInTheDocument();
      expect(screen.queryByText(refreshDisabledReason)).not.toBeInTheDocument();
    });
    expect(screen.queryByRole("button", { name: /Security Master identifier conflicts/ })).not.toBeInTheDocument();
  });

  it("recovers Security Master conflict loading failures with a retry command", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getSecurityConflicts)
      .mockRejectedValueOnce(new ApiError({
        path: "/api/workstation/security-master/conflicts",
        status: 503,
        detail: "Conflict API offline"
      }))
      .mockResolvedValueOnce([securityConflict]);

    await renderAccountingScreen(data, "/accounting/security-master");

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Conflict API offline");
    expect(within(alert).getByText("Meridian service returned 503. Open diagnostics for technical details.")).toBeInTheDocument();
    await user.click(screen.getByRole("tab", { name: "Securities" }));
    await user.click(screen.getByRole("tab", { name: "Needs attention" }));
    const retry = screen.getByRole("button", { name: "Retry loading Security Master identifier conflicts" });
    expect(retry).toHaveTextContent("Retry conflicts");
    const summary = within(screen.getByLabelText("Explorer summary")).getByText("Open conflicts").parentElement;
    expect(summary).toHaveTextContent("Not available");
    expect(screen.getByLabelText("Applied explorer filters")).toHaveTextContent("Not available");
    expect(document.body).not.toHaveTextContent(/0 open|no identifier conflicts detected|no open (identifier )?conflicts/i);

    await user.click(retry);

    expect(await screen.findByRole("group", { name: /Identifier conflict conflict-1/i })).toBeInTheDocument();
    expect(screen.getByLabelText("Applied explorer filters")).toHaveTextContent("1 open");
    expect(summary).not.toHaveTextContent("Not available");
    expect(screen.queryByRole("button", { name: /Security Master identifier conflicts/ })).not.toBeInTheDocument();
  });

  it("announces Security Master conflict resolution failures with structured details", async () => {
    const user = userEvent.setup();

    vi.mocked(api.getSecurityConflicts).mockResolvedValueOnce([securityConflict]);
    vi.mocked(api.resolveSecurityConflict).mockRejectedValueOnce(
      new ApiError({
        path: "/api/workstation/security-master/conflicts/conflict-1/resolve",
        status: 409,
        detail: "Resolution requires a newer conflict snapshot.",
        validationIssues: [
          {
            field: "resolution",
            label: "resolution",
            messages: ["Choose a resolution that matches the active provider record."]
          }
        ]
      })
    );

    await renderAccountingScreen(data, "/accounting/security-master");

    await user.click(await screen.findByRole("button", {
      name: "Resolve identifier conflict conflict-1 on identifiers.CUSIP with Bloomberg value sec-1"
    }));
    const review = screen.getByRole("dialog", { name: "Resolve identifier conflict" });
    await user.type(within(review).getByRole("textbox", { name: "Reason (required)" }), "Bloomberg CUSIP matches the custodian statement.");
    await user.click(within(review).getByRole("button", { name: "Use Bloomberg" }));

    // The review reports the failure and asks for a refreshed queue; it does not retry.
    const failed = await within(review).findByTestId("decision-review-failed");
    expect(failed).toHaveTextContent("Resolution requires a newer conflict snapshot.");
    expect(failed).toHaveTextContent("refresh the conflict queue");
    expect(api.resolveSecurityConflict).toHaveBeenCalledOnce();
    await user.click(within(review).getByRole("button", { name: "Cancel" }));

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Resolution requires a newer conflict snapshot.");
    expect(within(alert).getByText("Meridian service returned 409. Open diagnostics for technical details.")).toBeInTheDocument();
    expect(within(alert).getByText("resolution: Choose a resolution that matches the active provider record.")).toBeInTheDocument();
  });

  it("renders reconciliation detail on deep-link routes and updates selection", async () => {
    const user = userEvent.setup();

    await renderAccountingScreen(data, "/accounting/reconciliation");

    expect(screen.getByRole("region", { name: "Reconciliation detail for Paper Index Mean Reversion" })).toBeInTheDocument();
    expect(screen.getByLabelText("Reconciliation narrative for Paper Index Mean Reversion")).toHaveTextContent(
      /Open reconciliation breaks remain on this run/
    );
    expect(screen.getByRole("link", { name: "Open break checklist for Paper Index Mean Reversion; 1 open break" }))
      .toHaveAttribute("href", "#reconciliation-break-queue");
    expect(screen.getByRole("link", { name: "Review audit packet for Paper Index Mean Reversion" }))
      .toHaveAttribute("href", "/api/workstation/runs/run-42/review-packet");
    expect(screen.getByRole("region", { name: "Reconciliation break checklist" }))
      .toHaveAttribute("id", "reconciliation-break-queue");

    await user.click(screen.getByRole("row", { name: "Inspect reconciliation run Intraday Vol Carry" }));

    expect(screen.getByText(/Historical breaks have been worked through/)).toBeInTheDocument();
  });

  it("assigns through a versioned command with server-owned actor attribution", async () => {
    const user = userEvent.setup();
    const initial = inspectorCase(data.breakQueue[0]);
    const updated = { ...initial, version: 2, assignedTo: "ops-user" };
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);
    vi.mocked(api.getReconciliationBreakDetail).mockResolvedValueOnce(initial).mockResolvedValue(updated);
    vi.mocked(api.assignReconciliationBreak).mockResolvedValueOnce(successfulReconciliationCaseworkOperation(updated));
    await renderAccountingScreen(data, "/accounting/reconciliation");
    await inspectReconciliationBreak(user);
    await user.click(screen.getByText("Other decisions"));
    await user.click(screen.getByRole("button", { name: "Assign" }));
    await user.type(within(screen.getByRole("form", { name: "Assign case" })).getByRole("textbox", { name: "Assignee" }), "ops-user");
    await user.type(screen.getByRole("textbox", { name: "Assign rationale" }), "Investigate the retained evidence");
    await user.click(screen.getByRole("button", { name: "Confirm assign" }));
    await waitFor(() => expect(api.assignReconciliationBreak).toHaveBeenCalledWith(expect.objectContaining({ breakId: "run-42:cash", expectedVersion: 1, actor: "", assignee: "ops-user" })));
    expect(await screen.findByRole("status", { name: "Decision receipt" })).toHaveTextContent("Succeeded");
    expect(screen.getByRole("region", { name: "Case inspector" })).toHaveTextContent("ops-user");
  });

  it("keeps authenticated actor authority on the server when a browser session is present", async () => {
    const user = userEvent.setup();
    const session: SessionInfo = { displayName: "Avery Chen", role: "Fund operations", environment: "paper", activeWorkspace: "accounting", commandCount: 3 };
    const initial = inspectorCase(data.breakQueue[0]);
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);
    vi.mocked(api.getReconciliationBreakDetail).mockResolvedValue(initial);
    vi.mocked(api.assignReconciliationBreak).mockResolvedValueOnce(successfulReconciliationCaseworkOperation({ ...initial, version: 2, assignedTo: "ops-user" }));
    renderWithRouter(<AccountingScreen data={data} session={session} />, { initialEntries: ["/accounting/reconciliation"] });
    await waitForAsyncEffects();
    await inspectReconciliationBreak(user);
    await user.click(screen.getByText("Other decisions"));
    await user.click(screen.getByRole("button", { name: "Assign" }));
    await user.type(within(screen.getByRole("form", { name: "Assign case" })).getByRole("textbox", { name: "Assignee" }), "ops-user");
    await user.type(screen.getByRole("textbox", { name: "Assign rationale" }), "Reviewed assignment");
    await user.click(screen.getByRole("button", { name: "Confirm assign" }));
    await waitFor(() => expect(api.assignReconciliationBreak).toHaveBeenCalledWith(expect.objectContaining({ actor: "", expectedVersion: 1 })));
  });

  it("keys decision recovery to the signed-in username, not the session desk label", async () => {
    const user = userEvent.setup();
    signedInUsername.value = "a.chen";
    try {
      window.sessionStorage.clear();
      const session: SessionInfo = { displayName: "Meridian Operator", role: "Fund operations", environment: "paper", activeWorkspace: "accounting", commandCount: 3 };
      const scoped = data.breakQueue.map((item) => ({ ...item, tenantId: "tenant-alpha", companyId: "company-alpha" }));
      vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(scoped);
      // The command stays in flight so its recovery entry remains retained for inspection.
      vi.mocked(api.assignReconciliationBreak).mockReturnValueOnce(new Promise(() => undefined));
      renderWithRouter(<AccountingScreen data={{ ...data, breakQueue: scoped }} session={session} />, { initialEntries: ["/accounting/reconciliation"] });
      await waitForAsyncEffects();
      // The test viewport is the constrained layout: the case inspector opens on request.
      await inspectReconciliationBreak(user);
      await user.click(screen.getByText("Other decisions"));
      await user.click(screen.getByRole("button", { name: "Assign" }));
      await user.type(within(screen.getByRole("form", { name: "Assign case" })).getByRole("textbox", { name: "Assignee" }), "ops-user");
      await user.type(screen.getByRole("textbox", { name: "Assign rationale" }), "Reviewed assignment");
      await user.click(screen.getByRole("button", { name: "Confirm assign" }));
      await waitFor(() => expect(api.assignReconciliationBreak).toHaveBeenCalled());
      const keys = Object.keys(window.sessionStorage).filter((key) => key.startsWith("meridian:reconciliation:decision:"));
      expect(keys).toEqual([`meridian:reconciliation:decision:${JSON.stringify(["a.chen", "tenant-alpha", "company-alpha", "run-42:cash"])}`]);
      expect(keys.join()).not.toContain("Meridian Operator");
    } finally {
      signedInUsername.value = null;
      window.sessionStorage.clear();
    }
  });

  it("submits the reviewed version and rationale while the server supplies resolver identity", async () => {
    const user = userEvent.setup();
    const initial = inspectorCase(data.breakQueue[0]);
    const resolved = { ...initial, version: 2, status: "Resolved" as const, resolvedBy: "Avery Chen" };
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);
    vi.mocked(api.getReconciliationBreakDetail).mockResolvedValueOnce(initial).mockResolvedValue(resolved);
    vi.mocked(api.resolveReconciliationBreak).mockResolvedValueOnce(successfulReconciliationCaseworkOperation(resolved));
    await renderAccountingScreen(data, "/accounting/reconciliation");
    await inspectReconciliationBreak(user);
    await user.click(screen.getByRole("button", { name: "Resolve" }));
    await user.selectOptions(screen.getByRole("combobox", { name: "Root cause code" }), "BrokerCashTiming");
    await user.selectOptions(screen.getByRole("combobox", { name: "Resolution code" }), "EvidenceAccepted");
    await user.type(screen.getByRole("textbox", { name: "Resolve rationale" }), "Matched the balancing ledger entry.");
    await user.click(screen.getByRole("button", { name: "Confirm resolve" }));
    await waitFor(() => expect(api.resolveReconciliationBreak).toHaveBeenCalledWith({ breakId: "run-42:cash", status: "Resolved", expectedVersion: 1,
      rootCauseCode: "BrokerCashTiming", resolutionCode: "EvidenceAccepted", resolutionNote: "Matched the balancing ledger entry.", operatorRationale: "Matched the balancing ledger entry." }));
    expect(await screen.findByRole("status", { name: "Decision receipt" })).toHaveTextContent("version 2");
  });

  it("shows server-disabled decisions and keeps confirmation disabled without a rationale", async () => {
    const user = userEvent.setup();
    const initial = inspectorCase(data.breakQueue[0]);
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);
    vi.mocked(api.getReconciliationBreakDetail).mockResolvedValue({ ...initial, permittedCommands: [
      { action: "Resolve", enabled: true, disabledReason: null },
      { action: "Assign", enabled: false, disabledReason: "Requires an operations role." }
    ] });
    await renderAccountingScreen(data, "/accounting/reconciliation");
    await inspectReconciliationBreak(user);
    await user.click(screen.getByText("Other decisions"));
    expect(screen.getByRole("button", { name: "Assign" })).toBeDisabled();
    expect(screen.getByText("Requires an operations role.")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Resolve" }));
    expect(screen.getByRole("button", { name: "Confirm resolve" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Resolve" })).toHaveAttribute("title", "Complete or cancel the current decision first.");
  });

  it("opens the shared decision form for the selected URL-addressable case", async () => {
    const user = userEvent.setup();
    const fee = inspectorCase({ ...data.breakQueue[0], breakId: "run-57:fees", runId: "run-57", strategyName: "Intraday Vol Carry", category: "FeeMismatch", variance: -125, reason: "Fee accrual differs from broker statement." });
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce([data.breakQueue[0], fee]);
    await renderAccountingScreen(data, "/accounting/reconciliation?reconciliationRun=run-57&reconciliationBreak=run-57%3Afees");
    await waitFor(() => expect(screen.getByRole("button", { name: "Resolve" })).toBeEnabled());
    expect(screen.getByRole("region", { name: "Case inspector" })).toHaveTextContent("Fee accrual differs from broker statement.");
    await user.click(screen.getByRole("button", { name: "Resolve" }));
    expect(screen.getByRole("textbox", { name: "Resolve rationale" })).toBeInTheDocument();
    expect(screen.getByRole("form", { name: "Resolve case" })).toHaveTextContent("run-57:fees");
  });

  it("shows the current record on a version conflict and does not retry automatically", async () => {
    const user = userEvent.setup();
    const initial = inspectorCase(data.breakQueue[0]);
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);
    vi.mocked(api.getReconciliationBreakDetail).mockResolvedValueOnce(initial).mockResolvedValue({ ...initial, version: 2, assignedTo: "controller" });
    vi.mocked(api.resolveReconciliationBreak).mockRejectedValueOnce(new ApiError({ path: "/case", status: 409, detail: "Ledger write rejected" }));
    await renderAccountingScreen(data, "/accounting/reconciliation");
    await inspectReconciliationBreak(user);
    await user.click(screen.getByRole("button", { name: "Resolve" }));
    await user.type(screen.getByRole("textbox", { name: "Resolve rationale" }), "Reviewed cash mismatch");
    await user.click(screen.getByRole("button", { name: "Confirm resolve" }));
    const conflict = await screen.findByRole("alert", { name: "Case changed" });
    expect(conflict).toHaveTextContent("controller");
    expect(conflict).toHaveTextContent("Review the latest case before confirming again.");
    expect(screen.getByRole("button", { name: "Confirm resolve" })).toBeDisabled();
    expect(api.resolveReconciliationBreak).toHaveBeenCalledTimes(1);
  });

});

describe("AccountingScreen accessibility", () => {
  it.each([
    ["close-cockpit landing", "/accounting"],
    ["reconciliation", "/accounting/reconciliation"],
    ["journal entries", "/accounting/journal-entries"],
    ["capital accounts", "/accounting/capital-accounts"],
    ["exceptions", "/accounting/exceptions"],
    ["approvals", "/accounting/approvals"],
    ["security master", "/accounting/security-master"],
    ["configure", "/accounting/configure"],
    ["reporting", "/accounting/reporting"]
  ])("has no basic accessibility violations in the %s view", async (_view, route) => {
    const { container } = await renderAccountingScreen(data, route);

    const results = await axe(container);
    expect(
      results.violations.map((violation) => ({
        id: violation.id,
        targets: violation.nodes.map((node) => node.target)
      }))
    ).toEqual([]);
  });
});
