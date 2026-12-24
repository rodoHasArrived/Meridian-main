import { describe, expect, it } from "vitest";
import {
  buildOperationalExceptionWorkbenchState,
  buildReconciliationBreakQueueState,
  buildReconciliationBreakRows,
  buildReconciliationComparisonViewState,
  buildReconciliationDetailActions,
  buildReconciliationDetailViewState,
  buildReconciliationNarrative,
  buildReconciliationQueuePanelViewState,
  buildReconciliationResolveDialogState,
  buildReconciliationStatementRunsViewState,
} from "@/screens/accounting-screen.view-model";
import type {
  AccountingSystemReconciliationSummary,
  AccountingWorkspaceResponse,
  ReconciliationBreakQueueItem,
} from "@/types";

const reconciliationQueue: AccountingWorkspaceResponse["reconciliationQueue"] = [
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
];

const breakQueue: ReconciliationBreakQueueItem[] = [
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
    resolutionNote: null
  },
  {
    breakId: "run-57:fees",
    runId: "run-57",
    strategyName: "Intraday Vol Carry",
    category: "FeeMismatch",
    status: "Resolved",
    variance: 0,
    reason: "Fee variance resolved.",
    assignedTo: "ops.gov",
    detectedAt: "2026-01-02T00:00:00Z",
    lastUpdatedAt: "2026-01-02T00:00:00Z",
    reviewedBy: "ops.gov",
    reviewedAt: "2026-01-02T00:05:00Z",
    resolvedBy: "ops.gov",
    resolvedAt: "2026-01-02T00:10:00Z",
    resolutionNote: "Reviewed in accounting panel.",
    exceptionRoute: "fund-ops-review",
    toleranceProfileId: "fee-variance-ops",
    toleranceBand: 100,
    requiredSignoffRole: "Fund operations lead",
    signoffStatus: "Pending Signoff",
    routingTarget: "FundTrialBalance",
    routingDetail: "Open the accounting trial balance for evidence review.",
    recommendedAction: "Review matched fee entries before closing.",
    breakExplanation: {
      summary: "Provider fees and Meridian ledger fees now match after operator review.",
      sourceSystems: ["Provider activity", "Meridian ledger"],
      probableCause: "The provider posted fees after the first reconciliation pass.",
      ledgerImpact: "No remaining ledger adjustment is required.",
      suggestedNextAction: "Attach the provider activity evidence before close sign-off.",
      evidenceLinks: ["/accounting/evidence/provider-fees"]
    }
  }
];

describe("accounting-screen reconciliation view model", () => {
  it("does not silently replace an explicitly selected break that disappeared", () => {
    const state = buildReconciliationBreakQueueState({
      breakQueue, selectedBreakId: "missing-break", loading: false, loadError: null, action: null, actionError: null
    });
    expect(state.selectedBreakId).toBeNull();
    expect(state.selectedDetail).toBeNull();
    expect(state.rows.every((row) => !row.isSelected)).toBe(true);
  });

  it("builds operational exception workbench state from reconciliation queues", () => {
    const breakRows = buildReconciliationBreakRows([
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
    ], null, "run-42:cash");

    const state = buildOperationalExceptionWorkbenchState({
      reconciliationQueue,
      breakRows
    });

    expect(state.title).toBe("Operational exception workbench");
    expect(state.metricRows.find((metric) => metric.id === "active-breaks")).toMatchObject({
      value: "1",
      tone: "warning"
    });
    expect(state.metricRows.find((metric) => metric.id === "comments")?.value).toBe("2");
    expect(state.metricRows.find((metric) => metric.id === "audit-evidence")?.value).toBe("3");
    expect(state.cases[0]).toMatchObject({
      id: "run-42:cash",
      ownerLabel: "Unassigned",
      slaLabel: "Review required · assign owner · set sign-off role",
      routeHref: "/accounting/ledger"
    });
  });

  it("fails exception urgency closed when nominal SLA state lacks ownership, evidence, and sign-off policy", () => {
    const openBreak: ReconciliationBreakQueueItem = {
      ...breakQueue[0],
      slaState: "OnTrack",
      slaBadgeLabel: "OnTrack",
      evidenceCount: 0,
      requiredSignoffRole: null
    };

    const state = buildReconciliationBreakQueueState({
      breakQueue: [openBreak],
      selectedBreakId: openBreak.breakId,
      loading: false,
      loadError: null,
      action: null,
      actionError: null
    });
    const urgency = state.selectedDetail?.fields.find((field) => field.label === "Urgency");

    expect(urgency?.value).toBe("Review required · assign owner · attach evidence · set sign-off role");
    expect(urgency?.value).not.toContain("OnTrack");
  });

  it("derives statement run rows and detail tabs from endpoint supplied counts", () => {
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [
        {
          runId: "statement-run-1",
          importId: "import-1",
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
      ],
      fallbackQueue: reconciliationQueue,
      selectedRunId: "statement-run-1",
      loading: false,
      error: null
    });

    expect(state).toMatchObject({
      title: "Statement runs",
      tableLabel: "Accounting statement runs",
      hasRows: true,
      loadingText: null,
      errorText: null
    });
    expect(state.rows[0]).toMatchObject({
      brokerCustodianLabel: "Northern Trust",
      accountLabel: "Fund A - Prime",
      periodLabel: "2026-04",
      statusLabel: "Review required",
      validationIssueCountLabel: "4",
      matchCountLabel: "24",
      breakCountLabel: "2",
      caseCountLabel: "1",
      importedAtLabel: "May 1, 2026, 00:04 UTC",
      unavailableReason: null
    });
    expect(state.tabs.map((tab) => tab.label)).toEqual([
      "Overview",
      "Validation",
      "Positions",
      "Cash",
      "Transactions",
      "Breaks & Cases",
      "Evidence"
    ]);
    expect(state.tabs.every((tab) => !tab.disabled)).toBe(true);
  });

  it("reports match counts as not reported on rows derived from the queue", () => {
    // With no statement runs the desk synthesizes rows from the reconciliation queue, which carries
    // no match totals. Printing the placeholder zeros would tell an operator the statement matched
    // nothing, when the truth is that Meridian has no match data for the run.
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      loading: false,
      error: null
    });

    expect(state.rows.length).toBeGreaterThan(0);
    expect(state.rows[0].matchCountLabel).toBe("Not available");
    expect(state.rows[0].unavailableReason).toContain("Match counts");
    expect(state.rows[0].ariaLabel).toContain("match counts not reported");
    expect(state.rows[0].ariaLabel).not.toContain("0 matches");
  });

  it("keeps break and case counts on derived rows, since the queue does report those", () => {
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      loading: false,
      error: null
    });

    expect(state.rows[0].breakCountLabel).not.toBe("Not available");
    expect(state.rows[0].caseCountLabel).not.toBe("Not available");
  });

  it("does not credit the reconciliation service for totals it never supplied", () => {
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      loading: false,
      error: null
    });

    for (const id of ["positions", "cash", "transactions"]) {
      const tab = state.tabs.find((entry) => entry.id === id);
      expect(tab?.badgeLabel).toBeNull();
      expect(tab?.description).toContain("not reported");
      expect(tab?.description).not.toContain("supplied by the reconciliation service");
    }
  });

  it.each([
    ["Failed", "Not compared", "danger", "not compared"],
    ["ReviewRequired", "Review required", "warning", "no open breaks"],
    ["Completed", "Matched", "success", "no open breaks"]
  ])("shows a %s run without open breaks as %s", (status, value, tone, meta) => {
    const state = buildReconciliationComparisonViewState({
      statementRuns: [
        {
          runId: "statement-run-1",
          importId: "import-1",
          startedAtUtc: "2026-05-01T00:00:00Z",
          completedAtUtc: null,
          positionMatches: 0,
          cashMatches: 0,
          transactionMatches: 0,
          openExceptionCount: 0,
          status
        }
      ],
      fallbackQueue: [],
      cashFlow: null,
      selectedRunId: null
    });

    expect(state.ledgerLines[0]).toMatchObject({ amountLabel: value, statusTone: tone });
    expect(state.ledgerLines[0].meta).toContain(meta);
  });

  it("still shows reported match counts when the service supplies a run", () => {
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [
        {
          runId: "statement-run-1",
          importId: "import-1",
          startedAtUtc: "2026-05-01T00:00:00Z",
          completedAtUtc: "2026-05-01T00:03:00Z",
          positionMatches: 8,
          cashMatches: 3,
          transactionMatches: 13,
          openExceptionCount: 2
        }
      ],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      loading: false,
      error: null
    });

    expect(state.rows[0].matchCountLabel).toBe("24");
    expect(state.rows[0].unavailableReason ?? "").not.toContain("Match counts");
    expect(state.tabs.find((entry) => entry.id === "positions")?.badgeLabel).toBe("8");
    expect(state.tabs.find((entry) => entry.id === "positions")?.description).toContain(
      "supplied by the reconciliation service"
    );
  });

  it("reports a genuine zero as zero, not as unreported", () => {
    // A service-reported run that truly matched nothing must still read 0 -- the point of the
    // change is to separate that fact from "we do not know".
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [
        {
          runId: "statement-run-zero",
          importId: "import-zero",
          startedAtUtc: "2026-05-01T00:00:00Z",
          completedAtUtc: "2026-05-01T00:03:00Z",
          positionMatches: 0,
          cashMatches: 0,
          transactionMatches: 0,
          openExceptionCount: 4
        }
      ],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      loading: false,
      error: null
    });

    expect(state.rows[0].matchCountLabel).toBe("0");
    expect(state.rows[0].ariaLabel).toContain("0 matches");
    expect(state.tabs.find((entry) => entry.id === "cash")?.badgeLabel).toBe("0");
  });

  it("keeps the statement inspector unselected when an explicit run is unavailable", () => {
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [
        {
          runId: "statement-run-1",
          importId: "import-1",
          startedAtUtc: "2026-05-01T00:00:00Z",
          completedAtUtc: "2026-05-01T00:03:00Z",
          positionMatches: 8,
          cashMatches: 3,
          transactionMatches: 13,
          openExceptionCount: 2,
          brokerCustodian: "Northern Trust",
          account: "Fund A - Prime",
          period: "2026-04",
          status: "ReviewRequired"
        }
      ],
      fallbackQueue: reconciliationQueue,
      selectedRunId: "run-42",
      loading: false,
      error: null
    });

    expect(state.rows[0]).toMatchObject({
      runId: "statement-run-1",
      isSelected: false
    });
    expect(state.tabs.every((tab) => tab.disabled)).toBe(true);
  });

  it("warns when a retained bank match is stale even without open exceptions", () => {
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [{
        runId: "bank", importId: "bank", startedAtUtc: "2026-05-01T00:00:00Z", completedAtUtc: "",
        status: "ReviewRequired", positionMatches: 0, cashMatches: 1, transactionMatches: 2, openExceptionCount: 0,
        bankReview: { receiptId: "receipt", digest: "proof", current: false, matchedMovements: 2, reportWorkflowId: "report-1",
          categories: [{ category: "Bank fee", movements: 2, reviewRequired: 1 }],
          corroboratedMovements: 1, unallocatedFeedMovements: 0, cashMatches: 1 }
      }],
      fallbackQueue: [], selectedRunId: "bank", loading: false, error: null
    });
    expect(state.tabs[0].description).toContain("Resume the statement report");
    expect(state.bankReportWorkflowId).toBe("report-1");
    expect(state.tabs[0].description).toContain("Bank fee · 2 total · 1 for classification review");
    expect(state.tabs[0].description).toContain("2 matched to the ledger, 1 also confirmed by the bank");
  });

  it("orders statement runs by the latest retained service timestamp", () => {
    const state = buildReconciliationStatementRunsViewState({
      statementRuns: [
        {
          runId: "older-run",
          importId: "older-import",
          startedAtUtc: "2026-05-01T00:00:00Z",
          completedAtUtc: "2026-05-01T00:03:00Z",
          importedAtUtc: "2026-05-01T00:04:00Z",
          positionMatches: 1,
          cashMatches: 0,
          transactionMatches: 0,
          openExceptionCount: 0
        },
        {
          runId: "newer-run",
          importId: "newer-import",
          startedAtUtc: "2026-05-02T00:00:00Z",
          completedAtUtc: "2026-05-02T00:03:00Z",
          importedAtUtc: "2026-05-02T00:04:00Z",
          positionMatches: 1,
          cashMatches: 0,
          transactionMatches: 0,
          openExceptionCount: 0
        }
      ],
      fallbackQueue: [],
      selectedRunId: null,
      loading: false,
      error: null
    });

    expect(state.rows.map((row) => row.runId)).toEqual(["newer-run", "older-run"]);
    expect(state.rows[0].isSelected).toBe(true);
  });

  it("derives the compact reconciliation comparison from statement and cash-flow evidence", () => {
    const state = buildReconciliationComparisonViewState({
      statementRuns: [
        {
          runId: "statement-run-1",
          importId: "import-1",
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
      ],
      fallbackQueue: reconciliationQueue,
      selectedRunId: "statement-run-1",
      cashFlow: {
        totalCash: 120000,
        totalLedgerCash: 120500,
        netVariance: 500,
        totalFinancing: 1400,
        runsWithCashSignals: 4,
        runsWithCashVariance: 1,
        tone: "warning",
        summary: "Cash-flow coverage is available for 4 runs; 1 run needs variance review."
      }
    });

    expect(state).toMatchObject({
      title: "Cash reconciliation - broker statement vs. ledger",
      statementHeading: "Statement",
      ledgerHeading: "Ledger",
      matchedBadgeLabel: "24 matched",
      openBadgeLabel: "2 open",
      statementBalanceLabel: "Not available",
      ledgerBalanceLabel: "Not available",
      varianceLabel: "Can't assess",
      varianceTone: "default"
    });
    expect(state.rows[0]).toMatchObject({
      statementTitle: "Northern Trust",
      statementValue: "24 matched",
      ledgerValue: "2 open",
      statusTone: "warning"
    });
    expect(state.lineSource).toBe("runs");
    expect(state.statementLines).toHaveLength(state.rows.length);
    expect(state.statementLines[0]).toMatchObject({
      matchKey: "statement-run-1",
      title: "Northern Trust",
      amountLabel: "24 matched",
      statusTone: "warning"
    });
    expect(state.ledgerLines[0].matchKey).toBe("statement-run-1");
    expect(state.summaryUnavailableReason).toContain("does not declare a currency");
  });

  it("drives the reconciliation comparison from transaction-level external GL detail when loaded", () => {
    const systemReconciliation: AccountingSystemReconciliationSummary = {
      reconciliationId: "gl-recon-txn",
      importId: "gl-import-txn",
      providerId: "quickbooks-fixture",
      fundProfileId: "fund-alpha",
      periodStart: "2026-06-01",
      periodEnd: "2026-06-30",
      generatedAtUtc: "2026-07-01T00:00:00Z",
      matchedCount: 1,
      breakCount: 3,
      totalExternalDebits: 1000,
      totalExternalCredits: 200,
      totalMeridianDebits: 700,
      totalMeridianCredits: 100,
      postingEnabled: false,
      postingDisabledReason: "Open breaks remain.",
      evidenceReferences: [],
      rows: [
        { rowId: "r-matched", accountCode: "1100", accountName: "Cash", currency: "USD", status: "Matched", externalDebit: 500, externalCredit: 0, meridianDebit: 500, meridianCredit: 0, variance: 0, detail: "Settlement credit.", evidenceRef: null },
        { rowId: "r-variance", accountCode: "6000", accountName: "Fees", currency: "EUR", status: "Variance", externalDebit: 0, externalCredit: 200, meridianDebit: 0, meridianCredit: 180, variance: 20, detail: "Commission variance.", evidenceRef: null },
        { rowId: "r-review", accountCode: "1500", accountName: "Custody", currency: "USD", status: "ReviewRequired", externalDebit: 850, externalCredit: 0, meridianDebit: 850, meridianCredit: 0, variance: 0, detail: "Custody fee timing.", evidenceRef: null },
        { rowId: "r-miss-ext", accountCode: "7000", accountName: "Mgmt fee payable", currency: "USD", status: "MissingExternal", externalDebit: 0, externalCredit: 0, meridianDebit: 300, meridianCredit: 0, variance: -300, detail: "Ledger-only accrual.", evidenceRef: null },
        { rowId: "r-miss-mer", accountCode: "4000", accountName: "Interest", currency: "USD", status: "MissingMeridian", externalDebit: 142, externalCredit: 0, meridianDebit: 0, meridianCredit: 0, variance: 142, detail: "Statement-only interest.", evidenceRef: null }
      ]
    };

    const state = buildReconciliationComparisonViewState({
      statementRuns: [],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      cashFlow: null,
      systemReconciliation
    });

    expect(state.lineSource).toBe("transactions");
    expect(state.statementHeading).toBe("Custodian statement");
    expect(state.ledgerHeading).toBe("Internal ledger");

    // Statement side drops the ledger-only (MissingExternal) row; ledger side drops the statement-only (MissingMeridian) row.
    expect(state.statementLines.map((line) => line.matchKey)).toEqual(["r-matched", "r-variance", "r-review", "r-miss-mer"]);
    expect(state.ledgerLines.map((line) => line.matchKey)).toEqual(["r-matched", "r-variance", "r-review", "r-miss-ext"]);

    expect(state.statementLines[0]).toMatchObject({ id: "r-matched:statement", title: "Cash", statusLabel: "Matched", statusTone: "success" });
    expect(state.statementLines.find((line) => line.matchKey === "r-review")?.statusTone).toBe("warning");
    expect(state.statementLines.find((line) => line.matchKey === "r-miss-mer")).toMatchObject({ statusLabel: "Missing in ledger", statusTone: "danger" });
    expect(state.ledgerLines.find((line) => line.matchKey === "r-miss-ext")).toMatchObject({ statusLabel: "Missing in statement", statusTone: "danger" });

    // Every line retains its currency; amounts in different currencies are never aggregated.
    expect(state.statementLines[0].amountLabel).toBe("500.00 USD");
    expect(state.statementLines.find((line) => line.matchKey === "r-variance")?.amountLabel).toBe("−200.00 EUR");

    // Summary and badges follow the system reconciliation totals.
    expect(state.matchedBadgeLabel).toBe("1 matched");
    expect(state.openBadgeLabel).toBe("3 open");
    expect(state.statementBalanceLabel).toBe("Not available");
    expect(state.ledgerBalanceLabel).toBe("Not available");
    expect(state.varianceLabel).toBe("Can't assess");
    expect(state.varianceTone).toBe("default");
    expect(state.summaryUnavailableReason).toContain("multiple currencies (USD, EUR)");
  });

  it("does not report balanced when a transaction-level reconciliation has open breaks despite tied totals", () => {
    const systemReconciliation: AccountingSystemReconciliationSummary = {
      reconciliationId: "gl-recon-tb",
      importId: "gl-import-tb",
      providerId: "quickbooks-fixture",
      fundProfileId: "fund-alpha",
      periodStart: "2026-06-01",
      periodEnd: "2026-06-30",
      generatedAtUtc: "2026-07-01T00:00:00Z",
      matchedCount: 0,
      breakCount: 2,
      totalExternalDebits: 1000,
      totalExternalCredits: 1000,
      totalMeridianDebits: 1000,
      totalMeridianCredits: 1000,
      postingEnabled: false,
      postingDisabledReason: "Open breaks remain.",
      evidenceReferences: [],
      rows: [
        { rowId: "tb-1", accountCode: "1100", accountName: "Cash", currency: "USD", status: "Variance", externalDebit: 500, externalCredit: 0, meridianDebit: 480, meridianCredit: 0, variance: 20, detail: "Cash variance.", evidenceRef: null },
        { rowId: "tb-2", accountCode: "2000", accountName: "Payables", currency: "USD", status: "Variance", externalDebit: 0, externalCredit: 500, meridianDebit: 0, meridianCredit: 480, variance: -20, detail: "Payables variance.", evidenceRef: null }
      ]
    };

    const state = buildReconciliationComparisonViewState({
      statementRuns: [],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      cashFlow: null,
      systemReconciliation
    });

    // Debit/credit totals tie out (net variance 0) but two breaks remain — must not read "Balanced".
    expect(state.varianceLabel).toBe("2 open breaks");
    expect(state.varianceTone).toBe("warning");
  });

  it("keeps the comparison summary on the run-level source when the GL reconciliation has no row detail", () => {
    const systemReconciliation: AccountingSystemReconciliationSummary = {
      reconciliationId: "gl-recon-empty",
      importId: "gl-import-empty",
      providerId: "quickbooks-fixture",
      fundProfileId: "fund-alpha",
      periodStart: "2026-06-01",
      periodEnd: "2026-06-30",
      generatedAtUtc: "2026-07-01T00:00:00Z",
      matchedCount: 9,
      breakCount: 0,
      totalExternalDebits: 99999,
      totalExternalCredits: 0,
      totalMeridianDebits: 99999,
      totalMeridianCredits: 0,
      postingEnabled: false,
      postingDisabledReason: "No row detail.",
      evidenceReferences: [],
      rows: []
    };

    const state = buildReconciliationComparisonViewState({
      statementRuns: [],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      cashFlow: {
        totalCash: 120000,
        totalLedgerCash: 120500,
        netVariance: 500,
        totalFinancing: 1400,
        runsWithCashSignals: 4,
        runsWithCashVariance: 1,
        tone: "warning",
        summary: "Cash-flow coverage is available."
      },
      systemReconciliation
    });

    // No GL row detail => panes show run-level lines, so the summary must stay on the run-level source too.
    expect(state.lineSource).toBe("runs");
    expect(state.statementBalanceLabel).toBe("Not available");
    expect(state.ledgerBalanceLabel).toBe("Not available");
    expect(state.varianceLabel).toBe("Can't assess");
    expect(state.summaryUnavailableReason).toContain("does not declare a currency");
  });

  it("derives reconciliation detail queue row state and empty inspector copy", () => {
    const state = buildReconciliationQueuePanelViewState(reconciliationQueue, "run-57");

    expect(state).toMatchObject({
      title: "Reconciliation detail queue",
      overviewTitle: "Reconciliation queue",
      overviewCaption: "Read-only reconciliation queue summary. Open the reconciliation area to inspect selected run detail.",
      overviewActionHref: "/accounting/reconciliation",
      overviewActionLabel: "Open reconciliation",
      overviewActionAriaLabel: "Open Accounting reconciliation area",
      listLabel: "Reconciliation runs",
      detailPanelId: "reconciliation-run-detail-panel",
      hasRows: true
    });
    expect(state.rows[0]).toMatchObject({
      runId: "run-42",
      isSelected: false,
      isExpanded: false,
      controlsId: "reconciliation-run-detail-panel",
      reconciliationTone: "warning",
      openBreakLabel: "1 open",
      selectAriaLabel: "Inspect reconciliation run Paper Index Mean Reversion"
    });
    expect(state.rows[1]).toMatchObject({
      runId: "run-57",
      isSelected: true,
      isExpanded: true,
      reconciliationTone: "primary",
      openBreakLabel: "0 open"
    });

    const emptyState = buildReconciliationQueuePanelViewState([], null);
    expect(emptyState.hasRows).toBe(false);
    expect(emptyState.rows).toEqual([]);
    expect(emptyState.detailEmptyAriaLabel).toBe("No reconciliation run selected");
  });

  it("derives reconciliation break action state and live announcements", () => {
    const rows = buildReconciliationBreakRows(breakQueue, { breakId: "run-42:cash", command: "assign" });

    expect(rows[0]).toMatchObject({
      breakId: "run-42:cash",
      actionBusy: true,
      varianceLabel: "+500.00 Unit unavailable",
      varianceTone: "success",
      statusBadgeVariant: "danger",
      ownerLabel: "Unassigned",
      rowSelectAriaLabel: "Inspect reconciliation break run-42:cash",
      assignLabel: "Assigning...",
      canAssign: false,
      canResolve: false,
      canDismiss: false
    });
    expect(rows[1]).toMatchObject({
      breakId: "run-57:fees",
      resolveLabel: "Resolve",
      canAssign: false,
      canResolve: false,
      canDismiss: false
    });

    const state = buildReconciliationBreakQueueState({
      breakQueue,
      selectedBreakId: "run-57:fees",
      loading: false,
      loadError: null,
      action: { breakId: "run-42:cash", command: "assign" },
      actionError: null
    });

    expect(state.hasBreaks).toBe(true);
    expect(state.tableLabel).toBe("Reconciliation break queue");
    expect(state.selectedBreakId).toBe("run-57:fees");
    expect(state.selectedDetail).toMatchObject({
      id: "reconciliation-break-detail-panel",
      title: "Intraday Vol Carry - Cash variance needs review",
      statusLabel: "Resolved",
      statusBadgeVariant: "success",
      analysisText: "Provider fees and Meridian ledger fees now match after operator review.",
      recommendedActionText: "Attach the provider activity evidence before close sign-off.",
      routingActionLabel: "Open routing target",
      routingActionHref: "/accounting/ledger",
      routingActionAriaLabel: "Open routing target for reconciliation break run-57:fees"
    });
    expect(state.selectedDetail?.fields).toEqual(expect.arrayContaining([
      { label: "Detected", value: "Jan 2, 2026" },
      { label: "Updated", value: "Jan 2, 2026" },
      { label: "Exception route", value: "fund-ops-review" },
      { label: "Tolerance profile", value: "fee-variance-ops" },
      { label: "Tolerance band", value: "100.00" },
      {
        label: "Required sign-off",
        value: "Decision captured; sign-off: Pending Signoff by Fund operations lead. Close approval remains blocked."
      },
      { label: "Decision note", value: "Reviewed in accounting panel." },
      { label: "Explanation summary", value: "Provider fees and Meridian ledger fees now match after operator review." },
      { label: "Source systems", value: "Provider activity, Meridian ledger" },
      { label: "Probable cause", value: "The provider posted fees after the first reconciliation pass." },
      { label: "Ledger impact", value: "No remaining ledger adjustment is required." },
      { label: "Suggested next action", value: "Attach the provider activity evidence before close sign-off." },
      { label: "Explanation evidence", value: "/accounting/evidence/provider-fees" }
    ]));
    expect(state.rows[1]).toMatchObject({
      isSelected: true,
      isExpanded: true,
      detailPanelId: "reconciliation-break-detail-panel"
    });
    expect(state.statusAnnouncement).toBe("Assigning reconciliation break run-42:cash.");
  });

  it("derives reconciliation empty and failure copy", () => {
    const empty = buildReconciliationBreakQueueState({
      breakQueue: [],
      loading: false,
      loadError: null,
      action: null,
      actionError: null
    });

    expect(empty.hasBreaks).toBe(false);
    expect(empty.selectedDetail).toBeNull();
    expect(empty.detailEmptyAriaLabel).toBe("No reconciliation break selected");
    expect(empty.emptyText).toBe("No reconciliation breaks in the current queue.");
    expect(empty.statusAnnouncement).toBe("No reconciliation breaks in the current queue.");

    const failed = buildReconciliationBreakQueueState({
      breakQueue,
      loading: false,
      loadError: "Provider offline",
      action: null,
      actionError: "Review endpoint rejected"
    });

    expect(failed.errorText).toBe("Reconciliation break queue failed: Provider offline");
    expect(failed.actionErrorText).toBe("Break action failed: Review endpoint rejected");
    expect(failed.statusAnnouncement).toBe("Break action failed: Review endpoint rejected");
  });

  it("keeps quantity variance and tolerance units in labels and accessible detail", () => {
    const item: ReconciliationBreakQueueItem = { ...breakQueue[0], variance: 2.5, toleranceBand: 100,
      measures: [{ kind: "Quantity", expected: 10, actual: 12.5, variance: 2.5, tolerance: 0.0001,
        unit: "Shares (multiplier 1)", unavailableReason: null }] };
    const [row] = buildReconciliationBreakRows([item], null);
    expect(row.varianceLabel).toBe("+2.5 Shares (multiplier 1)");
    expect(row.rowAriaLabel).toContain("Variance +2.5 Shares (multiplier 1)");
    expect(row.rowAriaLabel).not.toContain("$");
    const state = buildReconciliationBreakQueueState({ breakQueue: [item], selectedBreakId: item.breakId,
      loading: false, loadError: null, action: null, actionError: null });
    expect(state.selectedDetail?.fields).toContainEqual({ label: "Tolerance band", value: "0.0001 Shares (multiplier 1)" });
  });

  it("does not render an incomparable typed quantity as a scalar currency residual", () => {
    const item: ReconciliationBreakQueueItem = { ...breakQueue[0], variance: 999,
      measures: [{ kind: "Quantity", expected: null, actual: null, variance: null, tolerance: 0.01,
        unit: "Shares", unavailableReason: "Native units disagree." }] };
    const [row] = buildReconciliationBreakRows([item], null);
    expect(row.varianceLabel).toBe("Not available");
    expect(row.varianceTone).toBe("default");
    expect(row.rowAriaLabel).not.toContain("999");
    expect(row.rowAriaLabel).not.toContain("$");
  });

  it("keeps partially available quantity and basis comparisons distinct from a balanced money summary", () => {
    const item: ReconciliationBreakQueueItem = { ...breakQueue[0], variance: 0, measures: [
      { kind: "Quantity", expected: null, actual: null, variance: null, tolerance: 0.01,
        unit: "Shares", unavailableReason: "Native quantity coverage is unavailable." },
      { kind: "CostBasis", expected: 100, actual: 100, variance: 0, tolerance: 0.01, unit: "EUR" }
    ] };
    const [row] = buildReconciliationBreakRows([item], null);

    expect(row.varianceLabel).toBe("Multiple");
    expect(row.varianceTone).toBe("default");
    expect(row.rowAriaLabel).toContain("Variance Multiple");
    expect(row.rowAriaLabel).not.toContain("0 EUR");
  });

  it("preserves retained exact quantity residuals and tolerances over rounded numeric fields", () => {
    const item: ReconciliationBreakQueueItem = { ...breakQueue[0], variance: -999,
      measures: [{ kind: "Quantity", expected: 1, expectedExact: "1.0000000000000000000000000000", actual: 1,
        actualExact: "1.0000000000000000000000000001", variance: 0,
        varianceExact: "0.0000000000000000000000000001", tolerance: 0,
        toleranceExact: "0.0000000000000000000000000001", unit: "Shares" }] };
    const state = buildReconciliationBreakQueueState({ breakQueue: [item], selectedBreakId: item.breakId,
      loading: false, loadError: null, action: null, actionError: null });

    expect(state.rows[0].varianceLabel).toBe("+0.0000000000000000000000000001 Shares");
    expect(state.rows[0].varianceTone).toBe("success");
    expect(state.rows[0].rowAriaLabel).not.toContain("999");
    expect(state.selectedDetail?.fields).toContainEqual({ label: "Tolerance band", value: "0.0000000000000000000000000001 Shares" });
  });

  it("does not revive numeric residual or tolerance fields when exact observations are explicitly unavailable", () => {
    const item: ReconciliationBreakQueueItem = { ...breakQueue[0], variance: 999, toleranceBand: 100,
      measures: [{ kind: "Value", expected: 10, actual: 20, actualExact: null, variance: 10,
        varianceExact: "10", tolerance: 5, toleranceExact: null, unit: "EUR" }] };
    const state = buildReconciliationBreakQueueState({ breakQueue: [item], selectedBreakId: item.breakId,
      loading: false, loadError: null, action: null, actionError: null });

    expect(state.rows[0].varianceLabel).toBe("Not available");
    expect(state.rows[0].varianceTone).toBe("default");
    expect(state.selectedDetail?.fields).toContainEqual({ label: "Tolerance band", value: "Unavailable" });
    expect(state.rows[0].rowAriaLabel).not.toContain("999");
  });

  it("derives reconciliation resolve dialog labels and validation state", () => {
    const blankResolve = buildReconciliationResolveDialogState("run-42:cash", "Resolved", "  ");

    expect(blankResolve).toMatchObject({
      breakId: "run-42:cash",
      status: "Resolved",
      inputId: "rationale-run-42:cash",
      helpId: "rationale-help-run-42:cash",
      formAriaLabel: "Resolve reconciliation break run-42:cash",
      label: "Resolve rationale",
      submitLabel: "Confirm resolve",
      submitAriaLabel: "Confirm resolve for reconciliation break run-42:cash",
      cancelLabel: "Cancel",
      cancelAriaLabel: "Cancel resolve for reconciliation break run-42:cash",
      isSubmitDisabled: true
    });

    const dismiss = buildReconciliationResolveDialogState("run-42:cash", "Dismissed", "Reviewed duplicate break");

    expect(dismiss).toMatchObject({
      label: "Dismiss rationale",
      placeholder: "Describe why this break is being dismissed...",
      submitLabel: "Confirm dismiss",
      isSubmitDisabled: false
    });
  });

  it("keeps reconciliation narratives in the view model", () => {
    expect(buildReconciliationNarrative(reconciliationQueue[0])).toContain("Open reconciliation breaks remain");
    expect(buildReconciliationNarrative({ ...reconciliationQueue[0], reconciliationStatus: "Balanced" })).toContain("currently balanced");
    expect(buildReconciliationNarrative({ ...reconciliationQueue[0], reconciliationStatus: "NotStarted" })).toContain("Accounting review work");
    expect(buildReconciliationNarrative({ ...reconciliationQueue[0], reconciliationStatus: "NotStarted" })).not.toContain("governance review work");
  });

  it("derives reconciliation detail presentation state", () => {
    expect(buildReconciliationDetailViewState(reconciliationQueue[0])).toMatchObject({
      eyebrow: "Reconciliation detail",
      title: "Paper Index Mean Reversion",
      description: "Current reconciliation status: Breaks open.",
      ariaLabel: "Reconciliation detail for Paper Index Mean Reversion",
      narrativeLabel: "Reconciliation narrative for Paper Index Mean Reversion",
      fields: [
        { label: "Mode", value: "PAPER", tone: "default", ariaLabel: "Mode: PAPER" },
        { label: "Run status", value: "Running", tone: "default", ariaLabel: "Run status: Running" },
        { label: "Break count", value: "2", tone: "default", ariaLabel: "Break count: 2" },
        { label: "Open breaks", value: "1", tone: "warning", ariaLabel: "Open breaks: 1" },
        { label: "Last updated", value: "3m ago", tone: "default", ariaLabel: "Last updated: 3m ago" }
      ]
    });
  });

  it("derives reconciliation detail actions from the selected run", () => {
    expect(buildReconciliationDetailActions(reconciliationQueue[0])).toEqual({
      breakChecklistTargetId: "reconciliation-break-queue",
      breakChecklistHref: "#reconciliation-break-queue",
      breakChecklistLabel: "Open break checklist",
      breakChecklistAriaLabel: "Open break checklist for Paper Index Mean Reversion; 1 open break",
      evidencePacketHref: "/reporting/evidence?subjectKind=reconciliation-review&subjectId=run-42",
      evidencePacketLabel: "Evidence packet",
      evidencePacketAriaLabel: "Open reconciliation evidence packet for Paper Index Mean Reversion",
      auditPacketHref: "/api/workstation/runs/run-42/review-packet",
      auditPacketLabel: "Review audit packet",
      auditPacketAriaLabel: "Review audit packet for Paper Index Mean Reversion"
    });
  });

});

describe("accounting-screen reconciliation tie-out proof", () => {
  function systemReconciliation(
    overrides: Partial<AccountingSystemReconciliationSummary> = {}
  ): AccountingSystemReconciliationSummary {
    return {
      reconciliationId: "gl-recon-proof",
      importId: "gl-import-proof",
      providerId: "quickbooks-fixture",
      fundProfileId: "fund-alpha",
      periodStart: "2026-06-01",
      periodEnd: "2026-06-30",
      generatedAtUtc: "2026-07-01T00:00:00Z",
      matchedCount: 1,
      breakCount: 0,
      totalExternalDebits: 500,
      totalExternalCredits: 0,
      totalMeridianDebits: 500,
      totalMeridianCredits: 0,
      postingEnabled: false,
      postingDisabledReason: "Posting/export remains disabled.",
      evidenceReferences: [],
      rows: [
        { rowId: "r-cash", accountCode: "1100", accountName: "Cash", currency: "USD", status: "Matched", externalDebit: 500, externalCredit: 0, meridianDebit: 500, meridianCredit: 0, variance: 0, detail: "Tied.", evidenceRef: null }
      ],
      ...overrides
    };
  }

  function build(reconciliation: AccountingSystemReconciliationSummary | null, cashFlow: Parameters<typeof buildReconciliationComparisonViewState>[0]["cashFlow"] = null) {
    return buildReconciliationComparisonViewState({
      statementRuns: [],
      fallbackQueue: reconciliationQueue,
      selectedRunId: null,
      cashFlow,
      systemReconciliation: reconciliation
    });
  }

  function exactReconciliation(statement: string, ledger: string, currency: string, variance = "0") {
    const base = systemReconciliation();
    return systemReconciliation({
      matchedCount: variance === "0" ? 1 : 0, breakCount: variance === "0" ? 0 : 1,
      totalExternalDebitsExact: statement, totalExternalCreditsExact: "0",
      totalMeridianDebitsExact: ledger, totalMeridianCreditsExact: "0",
      rows: [{ ...base.rows[0], currency, status: variance === "0" ? "Matched" : "Variance",
        externalDebitExact: statement, externalCreditExact: "0", meridianDebitExact: ledger,
        meridianCreditExact: "0", varianceExact: variance }]
    });
  }

  it("uses retained exact operands beyond binary-number precision and preserves a subminor EUR difference", () => {
    const state = build(exactReconciliation("9007199254740993.125", "9007199254740993.124", "EUR", "0.001"));

    expect(state.statementLines[0].amountLabel).toBe("9,007,199,254,740,993.125 EUR");
    expect(state.ledgerLines[0].amountLabel).toBe("9,007,199,254,740,993.124 EUR");
    expect(state.statementBalanceLabel).toBe(state.statementLines[0].amountLabel);
    expect(state.ledgerBalanceLabel).toBe(state.ledgerLines[0].amountLabel);
    expect(state.netVarianceExact).toBe("0.001");
    expect(state.varianceLabel).toBe("Out by 0.001 EUR");
    expect(state.statementBalance).toBeNull();
    expect(state.ledgerBalance).toBeNull();
    expect(state.tieOut).toBeNull();
    expect(state.tieOutUnavailableReason).toContain("cannot preserve");
    expect(state.legacyPrecisionNotice).toBeUndefined();
  });

  it.each([
    ["JPY", "1250", "1,250 JPY", 0],
    ["KWD", "1250.125", "1,250.125 KWD", 3],
    ["EUR", "0", "0.00 EUR", 2],
    ["USD", "0.0001", "0.0001 USD", 4]
  ])("keeps %s minor units and retained precision without collapsing zero", (currency, amount, label, digits) => {
    const state = build(exactReconciliation(String(amount), String(amount), String(currency)));
    expect(state.statementLines[0].amountLabel).toBe(label);
    expect(state.statementBalanceLabel).toBe(label);
    expect(state.varianceLabel).toBe("Balanced");
    expect(state.tieOut?.digits).toBe(digits);
  });

  it("distinguishes zero, a missing operand, and an explicitly unavailable exact operand", () => {
    const original = exactReconciliation("0", "0", "EUR");
    const missing = { ...original.rows[0], rowId: "missing", externalDebitExact: undefined,
      externalDebit: undefined as unknown as number };
    const unavailable = { ...original.rows[0], rowId: "unavailable", externalDebit: 500, externalDebitExact: null };
    const malformed = { ...original.rows[0], rowId: "malformed", externalDebit: 500, externalDebitExact: "EUR 500" };
    const state = build({ ...original, rows: [original.rows[0], missing, unavailable, malformed] });
    expect(state.statementLines.map((line) => line.amountLabel)).toEqual(["0.00 EUR", "Not available", "Not available", "Not available"]);
    expect(state.varianceLabel).toBe("Can't assess");
    expect(state.tieOut).toBeNull();
    expect(state.summaryUnavailableReason).toContain("source line amount is unavailable");

    const unavailableTotal = build({ ...original, totalExternalDebits: 500, totalExternalDebitsExact: null });
    expect(unavailableTotal.statementBalanceLabel).toBe("Not available");
    expect(unavailableTotal.statementBalanceExact).toBeNull();
    expect(unavailableTotal.ledgerBalanceLabel).toBe("0.00 EUR");
    expect(unavailableTotal.varianceLabel).toBe("Can't assess");
  });

  it("does not infer USD when a row has no declared currency", () => {
    const state = build(exactReconciliation("500", "500", ""));
    expect(state.statementLines[0].amountLabel).toBe("500.00 Currency unavailable");
    expect(state.statementBalanceLabel).toBe("Not available");
    expect(state.netVarianceExact).toBeNull();
    expect(state.varianceLabel).toBe("Can't assess");
    expect(state.summaryUnavailableReason).toContain("no declared currency");
    expect(state.tieOut).toBeNull();
  });

  it("keeps source-side currencies distinct when the legacy row currency describes only the ledger", () => {
    const original = exactReconciliation("500", "500", "USD");
    const state = build({ ...original, matchedCount: 0, breakCount: 1, rows: [{ ...original.rows[0],
      status: "Variance", externalCurrency: "EUR", meridianCurrency: "USD" }] });

    expect(state.statementLines[0].amountLabel).toBe("500.00 EUR");
    expect(state.ledgerLines[0].amountLabel).toBe("500.00 USD");
    expect(state.statementBalanceLabel).toBe("Not available");
    expect(state.ledgerBalanceLabel).toBe("Not available");
    expect(state.netVarianceExact).toBeNull();
    expect(state.varianceLabel).toBe("Can't assess");
    expect(state.summaryUnavailableReason).toContain("multiple currencies (EUR, USD)");
    expect(state.tieOut).toBeNull();
  });

  it("does not revive the legacy row currency when source-side currencies are explicitly unknown", () => {
    const original = exactReconciliation("0", "0", "USD");
    const state = build({ ...original, rows: [{ ...original.rows[0], externalCurrency: null, meridianCurrency: null }] });

    expect(state.statementLines[0].amountLabel).toBe("0.00 Currency unavailable");
    expect(state.ledgerLines[0].amountLabel).toBe("0.00 Currency unavailable");
    expect(state.statementLines[0].meta).not.toContain("USD");
    expect(state.statementBalanceLabel).toBe("Not available");
    expect(state.varianceLabel).toBe("Can't assess");
    expect(state.summaryUnavailableReason).toContain("no declared currency");
    expect(state.tieOut).toBeNull();
  });

  it("uses only present source sides to assess the currencies of one-sided rows", () => {
    const original = exactReconciliation("242", "300", "USD", "-58");
    const state = build({ ...original, matchedCount: 0, breakCount: 2, rows: [
      { ...original.rows[0], rowId: "external-only", status: "MissingMeridian", externalCurrency: "EUR", meridianCurrency: null,
        externalDebitExact: "242", meridianDebitExact: "0", varianceExact: "242" },
      { ...original.rows[0], rowId: "ledger-only", status: "MissingExternal", externalCurrency: null, meridianCurrency: "EUR",
        externalDebitExact: "0", meridianDebitExact: "300", varianceExact: "-300" }
    ] });

    expect(state.statementLines.map((line) => line.amountLabel)).toEqual(["242.00 EUR"]);
    expect(state.ledgerLines.map((line) => line.amountLabel)).toEqual(["300.00 EUR"]);
    expect(state.varianceLabel).toBe("Out by 58.00 EUR");
    expect(state.summaryUnavailableReason).toBeUndefined();
    expect(state.tieOut?.currency).toBe("EUR");
    expect(state.tieOut?.status).toBe("exception");
  });

  it("does not assign a balance or currency to a source with no recorded rows", () => {
    const original = exactReconciliation("500", "0", "USD", "500");
    const state = build({ ...original, rows: [{ ...original.rows[0], status: "MissingMeridian",
      externalCurrency: "EUR", meridianCurrency: null }] });

    expect(state.statementLines[0].amountLabel).toBe("500.00 EUR");
    expect(state.ledgerLines).toEqual([]);
    expect(state.ledgerBalanceLabel).toBe("Not available");
    expect(state.varianceLabel).toBe("Can't assess");
    expect(state.summaryUnavailableReason).toContain("one source has no reconciliation rows");
    expect(state.tieOut).toBeNull();
  });

  it("suppresses the numeric proof when subtraction cannot reproduce the exact decimal difference", () => {
    const state = build(exactReconciliation("0.3", "0.2", "EUR", "0.1"));
    expect(state.netVarianceExact).toBe("0.1");
    expect(state.varianceLabel).toBe("Out by 0.10 EUR");
    expect(state.tieOut).toBeNull();
    expect(state.tieOutUnavailableReason).toContain("cannot preserve");
  });

  it("shows a nonzero KWD residual even when the old proof's half-cent rule would call it tied", () => {
    const state = build({ ...exactReconciliation("10.001", "10.000", "KWD", "0.001"), breakCount: 0 });
    expect(state.varianceLabel).toBe("Difference 0.001 KWD");
    expect(state.varianceTone).toBe("warning");
    expect(state.tieOut).toBeNull();
    expect(state.netVarianceExact).toBe("0.001");
  });

  it("carries the numbers behind the summary labels and declares tied only when balanced", () => {
    const state = build(systemReconciliation());

    expect(state.varianceLabel).toBe("Balanced");
    expect(state).toMatchObject({ statementBalance: 500, ledgerBalance: 500, netVariance: 0, matchedCount: 1, openCount: 0 });
    expect(state.tieOut).toMatchObject({
      title: "Tie-out proof",
      context: "External GL reconciliation · 2026-06-01 to 2026-06-30",
      type: "one-to-one",
      currency: "USD",
      notation: "currency",
      sourceA: { label: "Custodian statement", value: 500, count: 1 },
      sourceB: { label: "Internal ledger", value: 500, count: 1 },
      items: [],
      status: "tied"
    });
    expect(state.tieOut?.statusNote).toBeUndefined();
  });

  it("lists open rows as identified-but-unexplained items and declares an exception for a net variance", () => {
    const state = build(systemReconciliation({
      matchedCount: 1,
      breakCount: 2,
      totalExternalDebits: 742,
      totalExternalCredits: 0,
      totalMeridianDebits: 800,
      totalMeridianCredits: 0,
      rows: [
        { rowId: "r-cash", accountCode: "1100", accountName: "Cash", currency: "USD", status: "Matched", externalDebit: 500, externalCredit: 0, meridianDebit: 500, meridianCredit: 0, variance: 0, detail: "Tied.", evidenceRef: null },
        { rowId: "r-miss-ext", accountCode: "7000", accountName: "Mgmt fee payable", currency: "USD", status: "MissingExternal", externalDebit: 0, externalCredit: 0, meridianDebit: 300, meridianCredit: 0, variance: -300, detail: "Ledger-only accrual.", evidenceRef: null },
        { rowId: "r-miss-mer", accountCode: "4000", accountName: "", currency: "USD", status: "MissingMeridian", externalDebit: 242, externalCredit: 0, meridianDebit: 0, meridianCredit: 0, variance: 242, detail: "Statement-only interest.", evidenceRef: "qbo:trial-balance:interest", evidenceReferences: ["qbo:trial-balance:interest", "qbo:statement:interest"] }
      ]
    }));

    expect(state.varianceLabel).toBe("Out by 58.00 USD");
    expect(state).toMatchObject({ statementBalance: 742, ledgerBalance: 800, netVariance: -58, openCount: 2 });
    expect(state.tieOut?.status).toBe("exception");
    expect(state.tieOut?.statusNote).toBeUndefined();
    // Statement side drops the ledger-only row and the ledger side drops the statement-only row.
    expect(state.tieOut?.sourceA).toEqual({ label: "Custodian statement", value: 742, count: 2 });
    expect(state.tieOut?.sourceB).toEqual({ label: "Internal ledger", value: 800, count: 2 });
    expect(state.tieOut?.items).toEqual([
      { id: "r-miss-ext", label: "Mgmt fee payable", value: -300, explained: false, condition: "missing", conditionLabel: "Missing in statement", evidence: undefined },
      { id: "r-miss-mer", label: "4000", value: 242, explained: false, condition: "missing", conditionLabel: "Missing in ledger", evidence: "2 evidence references" }
    ]);
  });

  it("never calls offsetting breaks tied, and says why the exception stands", () => {
    const state = build(systemReconciliation({
      matchedCount: 0,
      breakCount: 2,
      totalExternalDebits: 1000,
      totalExternalCredits: 1000,
      totalMeridianDebits: 1000,
      totalMeridianCredits: 1000,
      rows: [
        { rowId: "tb-1", accountCode: "1100", accountName: "Cash", currency: "USD", status: "Variance", externalDebit: 500, externalCredit: 0, meridianDebit: 480, meridianCredit: 0, variance: 20, detail: "Cash variance.", evidenceRef: "qbo:cash" },
        { rowId: "tb-2", accountCode: "2000", accountName: "Payables", currency: "USD", status: "Variance", externalDebit: 0, externalCredit: 500, meridianDebit: 0, meridianCredit: 480, variance: -20, detail: "Payables variance.", evidenceRef: null }
      ]
    }));

    expect(state.varianceLabel).toBe("2 open breaks");
    expect(state.netVariance).toBe(0);
    expect(state.tieOut?.status).toBe("exception");
    expect(state.tieOut?.statusNote).toBe("2 open breaks remain although the totals net to zero. Offsetting breaks are not a tie-out.");
    expect(state.tieOut?.items.map((item) => [item.label, item.value, item.conditionLabel, item.evidence])).toEqual([
      ["Cash", 20, "Variance", "1 evidence reference"],
      ["Payables", -20, "Variance", undefined]
    ]);
  });

  it("carries a side that is not a usable number as null, never zero", () => {
    const state = build(systemReconciliation({
      // A missing total can only arrive through a malformed payload; it must not be read as 0.
      totalExternalDebits: Number.NaN
    }));

    expect(state.statementBalance).toBeNull();
    expect(state.netVariance).toBeNull();
    expect(state.tieOut).toBeNull();
    expect(state.statementBalanceLabel).toBe("Not available");
    expect(state.ledgerBalanceLabel).toBe("500.00 USD");
    expect(state.summaryUnavailableReason).toContain("Comparison unavailable");
    expect(state.varianceLabel).not.toBe("Balanced");
  });

  it("withholds mixed-currency aggregates while preserving each row's currency", () => {
    const state = build(systemReconciliation({
      breakCount: 1,
      totalExternalDebits: 500,
      totalExternalCredits: 200,
      totalMeridianDebits: 500,
      totalMeridianCredits: 180,
      rows: [
        { rowId: "r-cash", accountCode: "1100", accountName: "Cash", currency: "USD", status: "Matched", externalDebit: 500, externalCredit: 0, meridianDebit: 500, meridianCredit: 0, variance: 0, detail: "Tied.", evidenceRef: null },
        { rowId: "r-fees", accountCode: "6000", accountName: "Fees", currency: "EUR", status: "Variance", externalDebit: 0, externalCredit: 200, meridianDebit: 0, meridianCredit: 180, variance: -20, detail: "Commission variance.", evidenceRef: null }
      ]
    }));

    expect(state.tieOut).toBeNull();
    expect(state.statementBalanceExact).toBeNull();
    expect(state.ledgerBalanceExact).toBeNull();
    expect(state.netVarianceExact).toBeNull();
    expect(state.statementLines.map((line) => line.amountLabel)).toEqual(["500.00 USD", "−200.00 EUR"]);
    expect(state.summaryUnavailableReason).toContain("multiple currencies (USD, EUR)");
  });

  it("offers no tie-out for the run-level fallback and keeps not-loaded balances null", () => {
    const notLoaded = build(null);
    expect(notLoaded.lineSource).toBe("runs");
    expect(notLoaded.tieOut).toBeNull();
    expect(notLoaded).toMatchObject({
      statementBalanceLabel: "Not loaded",
      ledgerBalanceLabel: "Not loaded",
      statementBalance: null,
      ledgerBalance: null,
      netVariance: null,
      varianceLabel: "Can't assess",
      varianceTone: "default"
    });

    const cashOnly = build(null, {
      totalCash: 120000,
      totalLedgerCash: 120500,
      netVariance: 500,
      totalFinancing: 1400,
      runsWithCashSignals: 4,
      runsWithCashVariance: 1,
      tone: "warning",
      summary: "Cash-flow coverage is available."
    });
    expect(cashOnly.tieOut).toBeNull();
    expect(cashOnly).toMatchObject({ statementBalance: null, ledgerBalance: null, netVariance: null });
    expect(cashOnly.summaryUnavailableReason).toContain("does not declare a currency");
  });

  it("does not infer a currency or tied status from a zero-valued cash summary", () => {
    const emptyCashFlow = {
      totalCash: 0,
      totalLedgerCash: 0,
      netVariance: 0,
      totalFinancing: 0,
      runsWithCashSignals: 0,
      runsWithCashVariance: 0,
      tone: "default" as const,
      summary: "Cash-flow coverage is not yet available."
    };
    expect(build(null, emptyCashFlow)).toMatchObject({
      statementBalance: null,
      ledgerBalance: null,
      netVariance: null,
      varianceLabel: "Can't assess",
      varianceTone: "default"
    });
    const measuredCashFlow = { ...emptyCashFlow, runsWithCashSignals: 1 };
    expect(build(null, measuredCashFlow)).toMatchObject({
      statementBalance: null,
      ledgerBalance: null,
      netVariance: null,
      varianceLabel: "Can't assess",
      varianceTone: "default"
    });
    expect(build(null, { ...measuredCashFlow, totalLedgerCash: Number.NaN })).toMatchObject({
      statementBalance: null,
      ledgerBalance: null,
      netVariance: null,
      varianceLabel: "Can't assess",
      varianceTone: "default"
    });
  });
});
