import { act, renderHook, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import {
  useCapitalAccountWorkbenchViewModel,
} from "@/screens/accounting-screen.view-model";
import type {
  CapitalAccountWorkbenchServices,
} from "@/screens/accounting-screen.view-model";
import {
  CAPITAL_ACCOUNT_ROLLFORWARD_NOT_ITEMISED_REASON,
  buildCapitalAccountRollforward
} from "@/screens/accounting-screen.capital-accounts.view-model";
import type {
  CapitalAccountWorkbench,
  PrivateCapitalFundEventLedgerRecord,
} from "@/types";

const fundEventLedgerRecord: PrivateCapitalFundEventLedgerRecord = {
  fundEventRecordId: "fund-event-ledger-record:fund-event:fund-alpha:capital-call:20260630",
  fundEventId: "fund-event:fund-alpha:capital-call:20260630",
  fundEventType: "CapitalCall",
  capitalAccountId: "capital-account:fund-alpha:lp-1",
  investorId: "investor:lp-1",
  approvalState: "Draft",
  journalEntryId: "manual-je-1",
  effectiveDate: "2026-06-30",
  currency: "USD",
  grossAmount: 125,
  netCapitalActivity: 125,
  capitalAccountOpeningNetActivity: 0,
  capitalAccountEndingNetActivity: 125,
  memo: "Manual close adjustment",
  paymentIntentId: "payment:fund-alpha:capital-call:manual-je-1",
  settlementReference: "settlement:fund-alpha:capital-call:20260630",
  activityRoute: "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Acapital-call%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
  evidenceRoute: "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Acapital-call%3A20260630/packet",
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
  nextActionRoute: "/api/ledger/private-capital/activity?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Acapital-call%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
  evidenceLinkCount: 2,
  capitalAccountSubledgerEntryCount: 1,
  ledgerImpactCount: 1,
  reportOutputCount: 1,
  validationIssueCount: 2,
  primaryReportOutputId: "report-output:fund-event:fund-alpha:capital-call:20260630:capitalcallnotice",
  primaryReportOutputType: "CapitalCallNotice",
  primaryReportRoute: "/api/ledger/private-capital/report-output?fundProfileId=fund-alpha&reportOutputId=report-output%3Afund-event%3Afund-alpha%3Acapital-call%3A20260630%3Acapitalcallnotice&fundEventId=fund-event%3Afund-alpha%3Acapital-call%3A20260630&capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1",
  reportWorkflowState: "Draft",
  publicationManifestId: null,
  retainedManifestPath: null,
  reportLineProvenanceCount: 1,
  evidenceLinks: [
    "/api/workstation/evidence/subjects/accounting-record/manual-je-1",
    "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-capital-call-manual-je-1/packet"
  ],
  evidenceCategories: [],
  fundEvent: {
    fundEventId: "fund-event:fund-alpha:capital-call:20260630",
    fundEventType: "CapitalCall",
    entryType: "CapitalCall",
    journalStatus: "Draft",
    journalEntryId: "manual-je-1",
    effectiveDate: "2026-06-30",
    capitalAccountId: "capital-account:fund-alpha:lp-1",
    investorId: "investor:lp-1",
    currency: "USD",
    grossAmount: 125,
    netCapitalActivity: 125,
    memo: "Manual close adjustment",
    paymentIntentId: "payment:fund-alpha:capital-call:manual-je-1",
    settlementReference: "settlement:fund-alpha:capital-call:20260630",
    evidenceLinks: [
      "/api/workstation/evidence/subjects/accounting-record/manual-je-1",
      "/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-capital-call-manual-je-1/packet"
    ],
    validationIssues: [],
    updatedAtUtc: "2026-06-30T00:00:00Z"
  },
  capitalAccountSubledgerEntries: [],
  ledgerImpacts: [],
  reportOutputs: [],
  validationIssues: [],
  paymentIntentEvidence: {
    paymentIntentId: "payment:fund-alpha:capital-call:manual-je-1",
    settlementReference: "settlement:fund-alpha:capital-call:20260630",
    status: "SettlementMatched",
    isReady: true,
    direction: "Inflow",
    amount: 125,
    currency: "USD",
    effectiveDate: "2026-06-30",
    summary: "Cash evidence matched.",
    cashEvidenceLinkCount: 1,
    cashEvidenceLinks: ["/api/workstation/evidence/subjects/cash-evidence/payment-fund-alpha-capital-call-manual-je-1/packet"],
    requiredEvidence: [],
    evidenceRoute: "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Acapital-call%3A20260630/packet"
  }
};

async function settleWorkbenchRequest(request: Promise<unknown>): Promise<void> {
  await act(async () => {
    await request.catch(() => undefined);
  });
}

function createCapitalAccountWorkbench(
  fundEventRecords: CapitalAccountWorkbench["investorAccounts"][number]["fundEventRecords"]
): CapitalAccountWorkbench {
  return {
    fundProfileId: "fund-alpha",
    ledgerBookId: "book-alpha",
    projectedAtUtc: "2026-06-30T17:00:00Z",
    capitalAccountId: "capital-account:fund-alpha:lp-1",
    investorId: "investor:lp-1",
    currency: "USD",
    workbenchRoute: "/api/ledger/private-capital/capital-account-workbench?capitalAccountId=capital-account%3Afund-alpha%3Alp-1",
    statusLabel: "Ready",
    statusReason: "Capital account projection loaded.",
    investorAccountCount: 1,
    fundEventCount: fundEventRecords?.length ?? 0,
    statementCount: 0,
    restatementLineageCount: 0,
    auditDrillThroughCount: 0,
    netCapitalActivity: 125,
    investorAccounts: [{
      accountKey: "capital-account:fund-alpha:lp-1|investor:lp-1|USD",
      capitalAccountId: "capital-account:fund-alpha:lp-1",
      investorId: "investor:lp-1",
      currency: "USD",
      activityRoute: "/api/ledger/private-capital/capital-account-subledger?capitalAccountId=capital-account%3Afund-alpha%3Alp-1",
      readiness: "Ready",
      readinessLabel: "Ready",
      readinessReason: "Retained evidence and statement support are available.",
      nextAction: "Open statement",
      nextActionRoute: "/api/ledger/private-capital/report-output?reportOutputId=report-output-1",
      openingNetActivity: 0,
      endingNetActivity: 125,
      netCapitalActivity: 125,
      contributions: 125,
      distributions: 0,
      subscriptions: 0,
      redemptions: 0,
      managementFees: 0,
      fundEventCount: fundEventRecords?.length ?? 0,
      postedFundEventCount: 0,
      approvalQueueCount: 0,
      publishedReportOutputCount: 0,
      evidenceLinkCount: 0,
      validationIssueCount: 0,
      evidenceCategorySummary: "No evidence categories projected.",
      evidenceLinks: [],
      evidenceCategories: [],
      fundEventRecords,
      subledgerEntries: [],
      ledgerImpacts: [],
      reportOutputs: [],
      validationIssues: [],
      paymentIntentEvidence: null
    }],
    allocationRules: [],
    statementLineage: [],
    auditDrillThroughs: [],
    validationIssues: [],
    liveCapabilities: [],
    plannedCapabilities: []
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((promiseResolve, promiseReject) => {
    resolve = promiseResolve;
    reject = promiseReject;
  });

  return { promise, resolve, reject };
}

describe("accounting capital account view model", () => {
  it("presents mixed-currency activity and offsetting account differences without a combined monetary total", async () => {
    const workbench = createCapitalAccountWorkbench([]);
    const eur = { currency: "EUR", investorAccountCount: 2, openingNetActivity: 200,
      netCapitalActivity: -10, endingNetActivity: 190, rollForwardDifference: 0,
      unreconciledAccountCount: 2, workbenchRoute: "/api/ledger/private-capital/capital-account-workbench?fundProfileId=fund-alpha&currency=EUR" };
    const usd = { ...eur, currency: "USD", investorAccountCount: 1, openingNetActivity: 75,
      netCapitalActivity: 125, endingNetActivity: 200, unreconciledAccountCount: 0,
      workbenchRoute: "/api/ledger/private-capital/capital-account-workbench?fundProfileId=fund-alpha&currency=USD" };
    const [account] = workbench.investorAccounts;
    const request = Promise.resolve({ ...workbench, currency: null, netCapitalActivity: null,
      investorAccountCount: 3,
      investorAccounts: [
        { ...account, openingNetActivity: 75, endingNetActivity: 200 },
        { ...account, currency: "EUR", accountKey: "lp-2|EUR", investorId: "lp-2",
          openingNetActivity: 100, netCapitalActivity: -5, endingNetActivity: 94 },
        { ...account, currency: "EUR", accountKey: "lp-3|EUR", investorId: "lp-3",
          openingNetActivity: 100, netCapitalActivity: -5, endingNetActivity: 96 }
      ],
      currencySummaries: [eur, usd] });
    const services = { getWorkbench: vi.fn().mockReturnValue(request) };
    const { result } = renderHook(() => useCapitalAccountWorkbenchViewModel(true, "", services));
    await settleWorkbenchRequest(request);
    expect(result.current.currencyRows).toMatchObject([
      { currency: "EUR", activity: "-€10.00 EUR", difference: "0", unreconciledAccountCount: 2, workbenchRoute: eur.workbenchRoute },
      { currency: "USD", activity: "+$125.00 USD", difference: "0", unreconciledAccountCount: 0, workbenchRoute: usd.workbenchRoute }
    ]);
    expect(result.current.summaryCards[0].detail).toBe("See subledger currency roll-forward");
  });

  it("applies only the latest scope's workbench when an earlier request resolves last", async () => {
    const alpha = deferred<CapitalAccountWorkbench>();
    const beta = deferred<CapitalAccountWorkbench>();
    const services: CapitalAccountWorkbenchServices = {
      getWorkbench: vi.fn((query) => (query.fundProfileId === "fund-alpha" ? alpha.promise : beta.promise))
    };
    const alphaWorkbench: CapitalAccountWorkbench = {
      ...createCapitalAccountWorkbench([]),
      workbenchRoute: "/api/ledger/private-capital/capital-account-workbench?fundProfileId=fund-alpha"
    };
    const betaWorkbench: CapitalAccountWorkbench = {
      ...createCapitalAccountWorkbench([]),
      fundProfileId: "fund-beta",
      workbenchRoute: "/api/ledger/private-capital/capital-account-workbench?fundProfileId=fund-beta"
    };

    const { result, rerender } = renderHook(
      ({ search }) => useCapitalAccountWorkbenchViewModel(true, search, services),
      { initialProps: { search: "?fundProfileId=fund-alpha" } }
    );
    rerender({ search: "?fundProfileId=fund-beta" });
    expect(services.getWorkbench).toHaveBeenCalledTimes(2);

    await act(async () => {
      beta.resolve(betaWorkbench);
    });
    expect(result.current.workbenchRouteLabel).toBe(betaWorkbench.workbenchRoute);
    expect(result.current.loading).toBe(false);

    // The earlier fund's response lands after the current one and must be discarded.
    await act(async () => {
      alpha.resolve(alphaWorkbench);
    });
    expect(result.current.workbenchRouteLabel).toBe(betaWorkbench.workbenchRoute);
    expect(result.current.loading).toBe(false);
    expect(result.current.errorText).toBeNull();
  });

  it("stops showing the previous scope's workbench while the next scope loads", async () => {
    const beta = deferred<CapitalAccountWorkbench>();
    const services: CapitalAccountWorkbenchServices = {
      getWorkbench: vi.fn((query) =>
        query.fundProfileId === "fund-alpha" ? Promise.resolve(createCapitalAccountWorkbench([])) : beta.promise)
    };

    const { result, rerender } = renderHook(
      ({ search }) => useCapitalAccountWorkbenchViewModel(true, search, services),
      { initialProps: { search: "?fundProfileId=fund-alpha" } }
    );
    await waitFor(() => expect(result.current.investorAccounts).toHaveLength(1));

    rerender({ search: "?fundProfileId=fund-beta" });

    expect(result.current.available).toBe(false);
    expect(result.current.investorAccounts).toEqual([]);
    expect(result.current.loading).toBe(true);
  });

  it("keeps the workbench unavailable when the first load fails", async () => {
    const request = Promise.reject(new Error("capital accounts offline"));
    const services: CapitalAccountWorkbenchServices = {
      getWorkbench: vi.fn().mockReturnValue(request)
    };

    const { result } = renderHook(() => useCapitalAccountWorkbenchViewModel(true, "", services));

    await settleWorkbenchRequest(request);
    expect(result.current.errorText).toBeTruthy();
    expect(result.current.available).toBe(false);
    expect(result.current.investorAccounts).toEqual([]);
  });

  it("loads the Capital Account Workbench with investor evidence, allocation rules, lineage, and audit drill-through rows", async () => {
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
      auditDrillThroughCount: 2,
      netCapitalActivity: 125,
      investorAccounts: [{
        accountKey: "capital-account:fund-alpha:lp-1|investor:lp-1|USD",
        capitalAccountId: "capital-account:fund-alpha:lp-1",
        investorId: "investor:lp-1",
        currency: "USD",
        activityRoute: "/api/ledger/private-capital/capital-account-subledger?capitalAccountId=capital-account%3Afund-alpha%3Alp-1",
        readiness: "Ready",
        readinessLabel: "Ready",
        readinessReason: "Retained evidence and statement support are available.",
        nextAction: "Open statement",
        nextActionRoute: "/api/ledger/private-capital/report-output?reportOutputId=report-output-1",
        openingNetActivity: 0,
        endingNetActivity: 125,
        netCapitalActivity: 125,
        contributions: 125,
        distributions: 0,
        subscriptions: 0,
        redemptions: 0,
        managementFees: 0,
        fundEventCount: 1,
        postedFundEventCount: 1,
        approvalQueueCount: 0,
        publishedReportOutputCount: 1,
        evidenceLinkCount: 2,
        validationIssueCount: 0,
        evidenceCategorySummary: "2/2 allocation evidence categories ready.",
        evidenceLinks: ["/evidence/source", "/evidence/cash"],
        evidenceCategories: [],
        fundEventRecords: [fundEventLedgerRecord],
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
          amount: 125,
          currency: "USD",
          effectiveDate: "2026-06-30",
          summary: "Cash evidence matched.",
          cashEvidenceLinkCount: 1,
          cashEvidenceLinks: ["/evidence/cash"],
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
        evidenceLinkCount: 2,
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
          amount: 125,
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
        reportLineProvenanceCount: 3,
        hasRestatementLineage: true,
        restatementStatus: "Restatement lineage retained.",
        restatementReasonCode: "capital-account-correction",
        restatementPriorVersionReportId: "prior-report",
        restatementApprover: "audit-partner",
        restatementChangedLineCount: 1,
        restatementEvidenceLinkCount: 1,
        reportOutputRoute: "/api/ledger/private-capital/report-output?reportOutputId=report-output-1",
        evidenceRoute: "/evidence/restatement",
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
        evidenceLinkCount: 2,
        evidenceLinks: ["/evidence/source", "/evidence/cash"],
        relatedIds: ["fund-event-1"]
      }],
      validationIssues: [],
      liveCapabilities: ["Investor-level capital account evidence", "Statement publication and restatement lineage"],
      plannedCapabilities: ["Full cap-table administration", "Broad LP portal self-service"]
    };
    const request = Promise.resolve(workbench);
    const services: CapitalAccountWorkbenchServices = {
      getWorkbench: vi.fn().mockReturnValue(request)
    };

    const { result } = renderHook(() => useCapitalAccountWorkbenchViewModel(
      true,
      "?capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1&currency=USD",
      services
    ));

    await settleWorkbenchRequest(request);
    expect(result.current.statusLabel).toBe("Restated lineage");
    expect(services.getWorkbench).toHaveBeenCalledWith(expect.objectContaining({
      capitalAccountId: "capital-account:fund-alpha:lp-1",
      investorId: "investor:lp-1",
      currency: "USD"
    }));
    expect(result.current.summaryCards).toEqual(expect.arrayContaining([
      expect.objectContaining({ id: "investor-accounts", value: "1" }),
      expect.objectContaining({ id: "statements", detail: "1 restatement lineage" })
    ]));
    expect(result.current.investorAccounts[0]).toMatchObject({
      title: "LP 1 capital account",
      netActivityLabel: "+$125.00 USD",
      paymentEvidenceLabel: "Settlement matched / Inflow / $125 USD / 1 cash evidence / settlement linked"
    });
    expect(result.current.fundEventCommandRows[0]).toMatchObject({
      title: "CapitalCall",
      readinessLabel: "Approval pending",
      readinessReasonLabel: "Submit the fund-event journal for approval before posting or stakeholder report output.",
      nextActionLabel: "Submit approval",
      commandCenterRouteLabel: "/api/ledger/private-capital/fund-event-command-center?fundProfileId=fund-alpha&fundEventId=fund-event%3Afund-alpha%3Acapital-call%3A20260630",
      evidenceRouteLabel: "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Acapital-call%3A20260630/packet",
      ledgerImpactLabel: "1 ledger impact(s)",
      subledgerLabel: "1 subledger movement(s)",
      reportOutputLabel: "1 report output(s)"
    });
    expect(result.current.allocationRules[0]).toMatchObject({
      label: "Source support",
      statusLabel: "Satisfied",
      routeLabel: "/evidence/source",
      policyLabel: "source-support:projection:1.1.1.1",
      effectiveWindowLabel: "2026-06-30 → 2026-06-30",
      formulaLabel: "fund_event.source_evidence_count > 0",
      approvalLabel: "Approved / approval-lp-1 / /accounting/approvals?approvalId=approval-lp-1",
      inputSummaryLabel: "1 input(s): fund-event fund-event:fund-alpha:capital-call +$125.00 USD",
      relatedFundEventLabel: "fund-event:fund-alpha:capital-call"
    });
    expect(result.current.statementLineage[0]).toMatchObject({
      title: "LP 1 Statement",
      statusLabel: "Restated",
      restatementLabel: "capital-account-correction / 1 changed line(s) / 1 evidence",
      changedLineRows: [
        expect.objectContaining({
          lineKey: "capital-account-ending",
          valueLabel: "100.00 → 125.00",
          evidenceLabel: "1 changed-line evidence"
        })
      ]
    });
    expect(result.current.auditDrillThroughs[0]).toMatchObject({
      title: "LP 1 subledger",
      statusLabel: "Available"
    });
    expect(result.current.liveCapabilities).toContain("Investor-level capital account evidence");
    expect(result.current.plannedCapabilities).toContain("Broad LP portal self-service");
  });

  it("renders investor accounts when fund-event records are absent from the projection", async () => {
    const workbench = createCapitalAccountWorkbench(null as unknown as CapitalAccountWorkbench["investorAccounts"][number]["fundEventRecords"]);
    const request = Promise.resolve(workbench);
    const services: CapitalAccountWorkbenchServices = {
      getWorkbench: vi.fn().mockReturnValue(request)
    };

    const { result } = renderHook(() => useCapitalAccountWorkbenchViewModel(
      true,
      "?capitalAccountId=capital-account%3Afund-alpha%3Alp-1&investorId=investor%3Alp-1&currency=USD",
      services
    ));

    await settleWorkbenchRequest(request);
    expect(result.current.statusLabel).toBe("Review required");
    expect(result.current.statusTone).toBe("warning");
    expect(result.current.statusReason).toContain("cash-support evidence review");
    expect(result.current.investorAccounts).toHaveLength(1);
    expect(result.current.investorAccounts[0]).toMatchObject({
      statusLabel: "Cash support review",
      statusTone: "warning",
      paymentEvidenceTone: "warning"
    });
    expect(result.current.fundEventCommandRows).toEqual([]);
  });

  it("does not present an empty capital-account projection as ready", async () => {
    const workbench: CapitalAccountWorkbench = {
      ...createCapitalAccountWorkbench([]),
      statusLabel: "Ready",
      statusReason: "Projection request completed.",
      investorAccountCount: 0,
      statementCount: 0,
      restatementLineageCount: 0,
      auditDrillThroughCount: 0,
      netCapitalActivity: 0,
      investorAccounts: [],
      allocationRules: [],
      statementLineage: [],
      auditDrillThroughs: []
    };
    const request = Promise.resolve(workbench);
    const services: CapitalAccountWorkbenchServices = {
      getWorkbench: vi.fn().mockReturnValue(request)
    };

    const { result } = renderHook(() => useCapitalAccountWorkbenchViewModel(true, "", services));

    await settleWorkbenchRequest(request);
    expect(result.current.available).toBe(true);
    expect(result.current.statusLabel).toBe("No activity loaded");
    expect(result.current.statusTone).toBe("warning");
    expect(result.current.statusReason).toContain("no investor accounts, allocation evidence, statement lineage, or audit routes");
    expect(result.current.summaryCards).toEqual(expect.arrayContaining([
      expect.objectContaining({ id: "allocation-rules", value: "0", tone: "warning" }),
      expect.objectContaining({ id: "audit-drill-throughs", value: "0", tone: "warning" })
    ]));
  });

  it("keeps ancillary evidence in review when no investor capital account matches", async () => {
    const populated = createCapitalAccountWorkbench([]);
    const workbench: CapitalAccountWorkbench = {
      ...populated,
      statusLabel: "Ready",
      statusReason: "Supporting evidence loaded.",
      investorAccountCount: 0,
      investorAccounts: [],
      auditDrillThroughCount: 1,
      auditDrillThroughs: [{
        drillThroughId: "drill-supporting-evidence",
        kind: "evidence",
        label: "Supporting evidence",
        summary: "Retained support is available, but no investor account matched.",
        route: "/reporting/evidence",
        isAvailable: true,
        evidenceLinkCount: 1,
        evidenceLinks: ["/reporting/evidence"],
        relatedIds: []
      }]
    };
    const request = Promise.resolve(workbench);
    const services: CapitalAccountWorkbenchServices = {
      getWorkbench: vi.fn().mockReturnValue(request)
    };

    const { result } = renderHook(() => useCapitalAccountWorkbenchViewModel(true, "", services));

    await settleWorkbenchRequest(request);
    expect(result.current.available).toBe(true);
    expect(result.current.statusLabel).toBe("Review required");
    expect(result.current.statusTone).toBe("warning");
    expect(result.current.statusReason).toContain("no investor capital accounts matched this scope");
  });
});

describe("capital account rollforward proof", () => {
  type InvestorAccount = CapitalAccountWorkbench["investorAccounts"][number];
  type SubledgerEntry = InvestorAccount["subledgerEntries"][number];

  function investorAccount(overrides: Partial<InvestorAccount> = {}): InvestorAccount {
    return { ...createCapitalAccountWorkbench([]).investorAccounts[0], ...overrides };
  }

  function subledgerEntry(
    subledgerEntryId: string,
    fundEventType: string,
    effectiveDate: string,
    netCapitalActivity: number,
    runningNetActivity: number,
    overrides: Partial<SubledgerEntry> = {}
  ): SubledgerEntry {
    return {
      subledgerEntryId,
      capitalAccountId: "capital-account:fund-alpha:lp-1",
      investorId: "investor:lp-1",
      currency: "USD",
      fundEventId: `fund-event:${subledgerEntryId}`,
      fundEventType,
      entryType: "CapitalCall",
      approvalState: "Posted",
      journalEntryId: `je-${subledgerEntryId}`,
      effectiveDate,
      grossAmount: Math.abs(netCapitalActivity),
      netCapitalActivity,
      runningNetActivity,
      memo: "",
      evidenceLinks: [],
      validationIssues: [],
      updatedAtUtc: "2026-06-30T00:00:00Z",
      isPosted: true,
      ...overrides
    };
  }

  it("uses one net capital activity movement when no subledger entries are loaded, and does not call it a proof", () => {
    const rollforward = buildCapitalAccountRollforward(investorAccount());

    expect(rollforward).toMatchObject({
      openingLabel: "Opening net activity",
      closingLabel: "Ending net activity",
      opening: 0,
      closing: 125,
      currency: "USD",
      verdict: "unsupported",
      verdictLabel: "Not itemised",
      unsupportedReason: CAPITAL_ACCOUNT_ROLLFORWARD_NOT_ITEMISED_REASON
    });
    expect(rollforward.movements).toEqual([{
      id: "capital-account:fund-alpha:lp-1|investor:lp-1|USD:net-capital-activity",
      label: "Net capital activity",
      value: 125
    }]);
    expect(rollforward.unsupportedReason).toContain("no subledger entries are loaded");
    expect(rollforward.openingDerivation).toContain("no subledger entries behind it");
    expect(rollforward.openingDerivation).toContain("not a separately stated opening balance");
  });

  it("never reports a tie for an account with no subledger entries, whatever the net", () => {
    // The projection reports a zero opening and one number as both the net and the ending when
    // there are no entries, so these figures agree for every value.
    for (const net of [0, 125, -9_999_999.99, 0.1 + 0.2, 1e12 + 0.01]) {
      for (const subledgerEntries of [[], undefined as unknown as SubledgerEntry[]]) {
        const rollforward = buildCapitalAccountRollforward(investorAccount({
          openingNetActivity: 0,
          netCapitalActivity: net,
          endingNetActivity: net,
          subledgerEntries
        }));

        expect(rollforward.verdict).toBe("unsupported");
        expect(rollforward.verdictLabel).toBe("Not itemised");
      }
    }
  });

  it("still reports an out-by or an unusable amount for an account with no subledger entries", () => {
    const out = buildCapitalAccountRollforward(investorAccount({
      openingNetActivity: 0,
      netCapitalActivity: 125,
      endingNetActivity: 200
    }));
    expect(out.verdict).toBe("out");
    expect(out.verdictLabel).toBe("Out by $75.00");

    const unusable = buildCapitalAccountRollforward(investorAccount({
      openingNetActivity: 0,
      netCapitalActivity: Number.NaN,
      endingNetActivity: 125
    }));
    expect(unusable.verdict).toBe("indeterminate");
    expect(unusable.verdictLabel).toBe("Not provable");
  });

  it("builds movements from subledger entry net capital activity, never from the activity buckets", () => {
    const rollforward = buildCapitalAccountRollforward(investorAccount({
      openingNetActivity: 100,
      endingNetActivity: 180,
      netCapitalActivity: 80,
      // Buckets whose signs do not sum to the net: they must not reach the proof.
      contributions: 125,
      distributions: 45,
      subscriptions: 7,
      redemptions: 3,
      managementFees: 9,
      subledgerEntries: [
        subledgerEntry("entry-1", "CapitalCall", "2026-06-10", 125, 225),
        subledgerEntry("entry-2", "Distribution", "2026-06-20", -45, 180, { isPosted: false })
      ]
    }));

    expect(rollforward.movements).toEqual([
      { id: "entry-1", label: "CapitalCall", value: 125, note: "2026-06-10" },
      { id: "entry-2", label: "Distribution", value: -45, note: "2026-06-20 · not posted" }
    ]);
    expect(rollforward.opening).toBe(100);
    expect(rollforward.closing).toBe(180);
    expect(rollforward.verdict).toBe("tied");
    expect(rollforward.verdictLabel).toBe("Ties");
    expect(rollforward.unsupportedReason).toBeUndefined();
    expect(rollforward.openingDerivation).toContain("derived by the capital-account summary");
  });

  it("reports the out-by amount when the stated ending is not explained by the movements", () => {
    const rollforward = buildCapitalAccountRollforward(investorAccount({
      openingNetActivity: 100,
      endingNetActivity: 200,
      subledgerEntries: [
        subledgerEntry("entry-1", "CapitalCall", "2026-06-10", 125, 225),
        subledgerEntry("entry-2", "Distribution", "2026-06-20", -45, 180)
      ]
    }));

    expect(rollforward.verdict).toBe("out");
    expect(rollforward.verdictLabel).toBe("Out by $20.00");
  });

  it("does not read an unusable amount as zero", () => {
    const rollforward = buildCapitalAccountRollforward(investorAccount({
      openingNetActivity: 0,
      endingNetActivity: Number.NaN,
      netCapitalActivity: 125
    }));

    expect(rollforward.closing).toBeNull();
    expect(rollforward.verdict).toBe("indeterminate");
    expect(rollforward.verdictLabel).toBe("Not provable");
  });

  it("carries the rollforward on every investor row and keeps the existing roll-forward and activity text", async () => {
    const workbench = createCapitalAccountWorkbench([]);
    const request = Promise.resolve(workbench);
    const services: CapitalAccountWorkbenchServices = {
      getWorkbench: vi.fn().mockReturnValue(request)
    };

    const { result } = renderHook(() => useCapitalAccountWorkbenchViewModel(true, "", services));

    await settleWorkbenchRequest(request);
    const row = result.current.investorAccounts[0];
    expect(row.rollForwardLabel).toBe("$0 USD opening → +$125.00 USD ending");
    expect(row.activityMixLabel).toBe("Contributions $125 USD / Distributions $0 USD / Subscriptions $0 USD / Redemptions $0 USD / Fees $0 USD");
    expect(row.rollforward).toEqual(buildCapitalAccountRollforward(workbench.investorAccounts[0]));
  });
});
