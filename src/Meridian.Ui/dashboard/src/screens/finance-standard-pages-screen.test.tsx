import { createAmountPassport, passportIdentity } from "@/test/amount-passport-fixtures";
import { ApiError } from "@/lib/api-errors";
import { getAmountPassport } from "@/lib/amount-passport-api";
import { AmountPassportProvider } from "@/components/meridian/amount-passport";
import { act, fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { ReactElement } from "react";
import { useLocation } from "react-router-dom";
import * as api from "@/lib/api";
import * as ledgerReportsApi from "@/lib/ledger-reports-api";
import {
  AccountDetailScreen,
  ApprovalInboxScreen,
  CloseCalendarScreen,
  ConsolidationWorkflowScreen,
  FactorPaydownScreen,
  LedgerExplorerScreen,
  ReconciliationMatchWorkbenchScreen,
  ReportPreviewValidationScreen,
  ReportRunDetailScreen
} from "@/screens/finance-standard-pages-screen";
import { FundScopeNarrowingProvider, type FundScopeNarrowingContextValue } from "@/lib/operating-scope/fund-scope-context";
import { collectScopeStructureOptions, UNAVAILABLE_SCOPE_STRUCTURE } from "@/lib/operating-scope/structure-options";
import { requireFirst } from "@/test/fixtures";
import { TestMemoryRouter, renderWithRouter, waitForAsyncEffects } from "@/test/render";
import type { AccountingWorkspaceResponse } from "@/types";

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  return {
    ...actual,
    getOperationsCloseCalendar: vi.fn(),
    getReconciliationBreakQueue: vi.fn(),
    getRunLedgerJournal: vi.fn(),
    getRunTrialBalance: vi.fn()
  };
});

vi.mock("@/lib/amount-passport-api", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/lib/amount-passport-api")>(), getAmountPassport: vi.fn()
}));

vi.mock("@/lib/ledger-reports-api", () => ({
  getLedgerBooks: vi.fn(),
  getLedgerPeriods: vi.fn(),
  getLedgerPeriodTrialBalance: vi.fn(),
  getLedgerPeriodPnlSummary: vi.fn(),
  getLedgerPeriodJournalEntries: vi.fn()
}));

const LEDGER_BOOK_ID = "00000000-0000-0000-0000-0000000000aa";
const LEDGER_PERIOD_ID = "11111111-1111-1111-1111-111111111111";

function mockPostedBook() {
  vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([{
    ledgerBookId: LEDGER_BOOK_ID,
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
  }] as never);
  vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([{
    periodId: LEDGER_PERIOD_ID,
    ledgerBookId: LEDGER_BOOK_ID,
    fiscalYear: 2026,
    periodNo: 7,
    label: "July 2026",
    startDate: "2026-07-01",
    endDate: "2026-07-31",
    status: "HardClosed",
    openedAt: "2026-07-01T00:00:00Z",
    closedAt: "2026-08-02T00:00:00Z",
    version: 1
  }] as never);
  vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue([] as never);
  vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockRejectedValue(new Error("not configured"));
  vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([] as never);
}

function mockPostedAmount() {
  mockPostedBook();
  const identity = passportIdentity({ subjectId: "je-proof:line-proof:debit" });
  identity.scope = { ...identity.scope, ledgerBookId: LEDGER_BOOK_ID, periodId: LEDGER_PERIOD_ID, fundProfileId: "fund-alpha" };
  const proofPacket = createAmountPassport(identity, "Cash debit", "500");
  vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockImplementation(async (periodId) => periodId === LEDGER_PERIOD_ID ? [{
    journalEntryId: "je-proof", periodId: LEDGER_PERIOD_ID, ledgerBookId: LEDGER_BOOK_ID,
    timestamp: "2026-07-31T00:00:00Z", description: "Scoped posting", totalDebits: 500, totalCredits: 500,
    isBalanced: true, lines: [{ entryId: "line-proof", journalEntryId: "je-proof", timestamp: "2026-07-31T00:00:00Z", amountPassport: proofPacket.reference,
      accountName: "Cash", accountType: "Asset", symbol: "AAPL", debit: 500, credit: 0, description: "Selected line" }]
  }] : []);
  vi.mocked(getAmountPassport).mockResolvedValue(proofPacket);
  return proofPacket;
}

const data = {
  metrics: [],
  reconciliationQueue: [
    {
      runId: "run-42",
      strategyName: "Paper Index Mean Reversion",
      trialBalance: [
        {
          accountId: "acct-cash",
          accountCode: "1000",
          accountName: "Cash",
          accountType: "Asset",
          balance: 120500
        }
      ]
    }
  ],
  breakQueue: [
    {
      breakId: "break-cash-1",
      runId: "run-42",
      strategyName: "Paper Index Mean Reversion",
      category: "CashAmountVariance",
      status: "Open",
      variance: 125,
      reason: "Bank cash differs from the ledger.",
      assignedTo: null,
      detectedAt: "2026-06-30T00:00:00Z",
      lastUpdatedAt: "2026-06-30T01:00:00Z",
      reviewedBy: null,
      reviewedAt: null,
      resolvedBy: null,
      resolvedAt: null,
      resolutionNote: null
    }
  ],
  closePlans: [
    {
      period: "2026-06",
      tasks: [
        { label: "Run trial balance", status: "Pending" },
        { label: "Controller approval", status: "Blocked" }
      ],
      approvals: [
        { approvalId: "approval-je-1", label: "Journal entry approval", status: "Submitted" }
      ],
      closeCalendar: [
        { label: "Lock period", dueDate: "2026-07-05" }
      ]
    }
  ],
  cashFlow: {
    totalCash: 0,
    totalLedgerCash: 0,
    netVariance: 0,
    totalFinancing: 0,
    runsWithCashSignals: 0,
    runsWithCashVariance: 0,
    tone: "success",
    summary: "No cash-flow signals."
  },
  reporting: {
    profileCount: 0,
    recommendedProfiles: [],
    profiles: [],
    templates: [
      { templateId: "trial-balance-pack", family: "Financial Statements", name: "Trial Balance Pack", version: "1.0", sections: ["summary"] }
    ],
    recentRuns: [
      {
        runId: "run-tb-1",
        templateId: "trial-balance-pack",
        reportName: "Trial Balance Pack",
        status: "Draft",
        actor: "controller",
        startedAtUtc: "2026-06-30T12:00:00Z",
        inputDatasets: ["ledger", "evidence"],
        parameters: {
          entityScope: "Fund Alpha",
          accountingBasis: "GAAP",
          outputFormat: "PDF"
        },
        validationWarnings: ["Open reconciliation break"],
        generatedFiles: ["trial-balance.pdf"],
        distributionRecipients: ["Controller"]
      }
    ],
    summary: "Reporting fixtures."
  }
} as unknown as AccountingWorkspaceResponse;

async function renderPage(node: ReactElement, route: string) {
  const result = renderWithRouter(<AmountPassportProvider enabled scopeKey="test" session="controller">{node}</AmountPassportProvider>,
    { initialEntries: [route] });
  await waitForAsyncEffects();
  return result;
}

/**
 * Renders the ledger explorer alongside a probe publishing the live query string, so a test can
 * assert what a copied or refreshed link would actually carry after an interaction.
 */
function renderLedgerExplorerWithLocation(initialEntry: string): () => string {
  function LocationProbe() {
    return <output data-testid="route-search">{useLocation().search}</output>;
  }

  render(
    <TestMemoryRouter initialEntries={[initialEntry]}>
      <LedgerExplorerScreen data={data} />
      <LocationProbe />
    </TestMemoryRouter>
  );

  return () => screen.getByTestId("route-search").textContent ?? "";
}

describe("finance standard pages", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("renders the report preview and validation checkpoint tabs", async () => {
    await renderPage(<ReportPreviewValidationScreen data={data.reporting} />, "/reporting/preview?runId=run-tb-1");

    expect(screen.getByRole("heading", { name: "Report Preview & Validation" })).toBeInTheDocument();
    expect(screen.getByRole("tab", { name: "Preview" })).toBeInTheDocument();
    expect(screen.getByRole("tab", { name: "Validation Issues" })).toBeInTheDocument();
    expect(screen.getAllByText("Open reconciliation break")).toHaveLength(2);
    expect(screen.getByRole("button", { name: "Run report" })).toBeDisabled();
  });

  it("places the run action next to a ready report preview", async () => {
    const readyData = {
      ...data,
      reporting: {
        ...data.reporting,
        recentRuns: [{ ...requireFirst(data.reporting.recentRuns, "reporting.recentRuns"), validationWarnings: [] }]
      }
    } as unknown as AccountingWorkspaceResponse;

    await renderPage(<ReportPreviewValidationScreen data={readyData} />, "/reporting/preview?runId=run-tb-1");

    expect(screen.getByText("Ready to run")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Run report" })).toHaveAttribute(
      "href",
      "/reporting/run?templateId=trial-balance-pack%3A1.0"
    );
  });

  it("routes an unapproved preview to governance instead of advertising it as runnable", async () => {
    const draftTemplateData = {
      ...data,
      reporting: {
        ...data.reporting,
        templates: [{ ...requireFirst(data.reporting.templates, "reporting.templates"), lifecycleStatus: "Draft" }],
        recentRuns: [{ ...requireFirst(data.reporting.recentRuns, "reporting.recentRuns"), validationWarnings: [] }]
      }
    } as unknown as AccountingWorkspaceResponse;

    await renderPage(<ReportPreviewValidationScreen data={draftTemplateData} />, "/reporting/preview?runId=run-tb-1");

    expect(screen.queryByRole("link", { name: "Run report" })).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Review template" })).toHaveAttribute(
      "href",
      "/reporting/governance?templateId=trial-balance-pack%3A1.0"
    );
  });

  it("keeps a run-scoped preview on the requested run instead of the first recent run", async () => {
    const scopedData = {
      ...data,
      reporting: {
        ...data.reporting,
        recentRuns: [
          { ...requireFirst(data.reporting.recentRuns, "reporting.recentRuns"), runId: "run-first", reportName: "First recent report", validationWarnings: [] },
          { ...requireFirst(data.reporting.recentRuns, "reporting.recentRuns"), runId: "run-selected", reportName: "Requested report", validationWarnings: ["Requested-run warning"] }
        ]
      }
    } as unknown as AccountingWorkspaceResponse;

    await renderPage(<ReportPreviewValidationScreen data={scopedData} />, "/reporting/preview?runId=run-selected");

    expect(screen.getAllByText("Requested report").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Requested-run warning").length).toBeGreaterThan(0);
    expect(screen.queryByText("First recent report")).not.toBeInTheDocument();
  });

  it("routes an approval-pending preview to review and renders retained output evidence", async () => {
    const approvalData = {
      ...data,
      reporting: {
        ...data.reporting,
        recentRuns: [{
          ...requireFirst(data.reporting.recentRuns, "reporting.recentRuns"),
          status: "AwaitingApproval",
          asOfDate: null,
          sectionCount: 1,
          lineageLinkedSections: 1,
          validationWarnings: [],
          generatedFiles: [],
          artifacts: [
            "/api/fund-structure/report-packs/report-1/evidence-bundle",
            "publication-manifest:manifest-1"
          ]
        }]
      }
    } as unknown as AccountingWorkspaceResponse;

    await renderPage(<ReportPreviewValidationScreen data={approvalData} />, "/reporting/preview?runId=run-tb-1");

    expect(screen.getByRole("link", { name: "Review approval" })).toHaveAttribute(
      "href",
      "/reporting/run-status?runId=run-tb-1"
    );
    expect(screen.queryByRole("link", { name: "Review template" })).not.toBeInTheDocument();
    expect(screen.getByText("Template sections: Summary.")).toBeInTheDocument();
    expect(screen.getByText("1 of 1 sections carry retained lineage into approval review.")).toBeInTheDocument();
    expect(screen.getAllByText("Evidence bundle retained for approval review.").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Publication manifest retained for release control.").length).toBeGreaterThan(0);

    const confidence = screen.getByRole("region", { name: "Report preview confidence" });
    const freshness = within(confidence).getByText("Freshness:", { selector: "summary span.text-muted-foreground" }).parentElement;
    expect(freshness).toHaveTextContent("Needs review");
    expect(freshness).toHaveTextContent("No as-of date retained");
  });

  it("does not claim run readiness when no report is selected", async () => {
    const emptyReportingData = {
      ...data,
      reporting: {
        ...data.reporting,
        recentRuns: [],
        templates: []
      }
    } as unknown as AccountingWorkspaceResponse;

    await renderPage(<ReportPreviewValidationScreen data={emptyReportingData} />, "/reporting/preview");

    expect(screen.getAllByText("No report selected").length).toBeGreaterThan(0);
    expect(screen.queryByRole("link", { name: "Run report" })).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Choose report" })).toHaveAttribute("href", "/reporting/library");
  });

  it("requires an explicit preview run instead of selecting the first recent run", async () => {
    await renderPage(<ReportPreviewValidationScreen data={data.reporting} />, "/reporting/preview");
    expect(screen.getByLabelText("Report run")).toHaveValue("");
    expect(screen.queryByText("Open reconciliation break")).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Run report" })).not.toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Report run"), { target: { value: "run-tb-1" } });
    expect(await screen.findByRole("button", { name: "Run report" })).toBeDisabled();
  });

  it("labels report choices by retained names while keeping exact run identifiers inspectable", async () => {
    await renderPage(<ReportPreviewValidationScreen data={data.reporting} />, "/reporting/preview");
    const selector = screen.getByLabelText("Report run");
    const option = within(selector).getByRole("option", { name: /Trial Balance Pack/ });
    expect(option).toHaveValue("run-tb-1");
    expect(option).not.toHaveTextContent("run-tb-1");
    expect(screen.getByText("run-tb-1", { exact: true })).not.toBeVisible();
    await userEvent.click(screen.getByText("Report run identifiers", { exact: true }));
    expect(screen.getByText("run-tb-1", { exact: true })).toBeVisible();
    fireEvent.change(selector, { target: { value: "run-tb-1" } });
    expect(selector).toHaveValue("run-tb-1");
  });

  it("names retained preview choices without exposing identifiers and preserves the exact selected run", async () => {
    const retained = requireFirst(data.reporting.recentRuns, "reporting.recentRuns");
    const previewData = {
      ...data.reporting,
      recentRuns: [
        { ...retained, runId: "report-run-first", reportName: "Monthly statement", status: "Published", asOfDate: "2026-05-31" },
        { ...retained, runId: "report-run-second", reportName: "Monthly statement", status: "Published", asOfDate: "2026-05-31" }
      ]
    };
    await renderPage(<ReportPreviewValidationScreen data={previewData} />, "/reporting/preview");

    const selector = screen.getByLabelText("Report run");
    const second = within(selector).getByRole("option", { name: /Monthly statement.*Retained run 2/ });
    expect(second).toHaveValue("report-run-second");
    expect(within(selector).getAllByRole("option").every((option) => !option.textContent?.includes("report-run-"))).toBe(true);
    fireEvent.change(selector, { target: { value: "report-run-second" } });

    expect(selector).toHaveValue("report-run-second");
    const audit = within(screen.getByText("Run audit details", { exact: true }).closest("details")!);
    expect(audit.getByText("report-run-second", { exact: true })).not.toBeVisible();
    fireEvent.click(screen.getByText("Run audit details", { exact: true }));
    expect(audit.getByText("report-run-second", { exact: true })).toBeVisible();
    expect(audit.queryByText("report-run-first", { exact: true })).not.toBeInTheDocument();
    const identifiers = within(screen.getByText("Report run identifiers", { exact: true }).closest("details")!);
    expect(identifiers.getByText("report-run-first", { exact: true })).not.toBeVisible();
  });

  it("does not substitute reporting-workspace fixtures when run detail has no runId", async () => {
    await renderPage(<ReportRunDetailScreen data={data} />, "/reporting/runs/detail");

    expect(screen.getByRole("alert")).toHaveTextContent("Select a report run");
    expect(screen.queryByText("Entity Scope: Fund Alpha")).not.toBeInTheDocument();
  });

  it("renders account detail with the standard trial-balance drill path fields", async () => {
    vi.mocked(api.getRunTrialBalance).mockResolvedValueOnce([{
      accountName: "Cash",
      accountType: "Asset",
      symbol: null,
      financialAccountId: "acct-cash",
      balance: 120500,
      entryCount: 3,
      security: null,
      entityScopeDisplayName: "Fund Alpha",
      sourceJournalEntryId: "je-cash-1",
      approvalIds: ["approval-je-1"]
    }]);

    await renderPage(<AccountDetailScreen data={data} />, "/accounting/accounts/detail?accountId=acct-cash");

    expect(screen.getByRole("heading", { name: "Account Detail" })).toBeInTheDocument();
    expect(await screen.findByText("$120,500.00")).toBeInTheDocument();
    const trustSummary = screen.getByRole("region", { name: "Data confidence" });
    expect(trustSummary).toHaveTextContent("Trial balance");
    expect(trustSummary).toHaveTextContent("Selected ledger run");
    expect(trustSummary).toHaveTextContent("Accounting basis missing");
    expect(trustSummary).toHaveTextContent("Needs review");
    expect(screen.getByRole("link", { name: "Open run ledger activity" })).toHaveAttribute("href", "/strategy/run-ledger?runId=run-42");
    expect(screen.getByRole("link", { name: "Open source journal entry" })).toHaveAttribute("href", "/accounting/journal-entries/detail?journalEntryId=je-cash-1&runId=run-42");
    expect(screen.getByRole("link", { name: "Review approvals" })).toHaveAttribute("href", "/accounting/approvals?approvalId=approval-je-1");
  });

  it("does not present account freshness as current when no ledger run is available", async () => {
    const withoutRuns = {
      ...data,
      reconciliationQueue: []
    } as unknown as AccountingWorkspaceResponse;

    await renderPage(<AccountDetailScreen data={withoutRuns} />, "/accounting/accounts/detail?accountId=acct-cash");

    const trustSummary = screen.getByRole("region", { name: "Data confidence" });
    expect(trustSummary).toHaveTextContent("No run selected");
    expect(trustSummary).toHaveTextContent("No response loaded");
    expect(trustSummary).not.toHaveTextContent("Current response");
    expect(api.getRunTrialBalance).not.toHaveBeenCalled();
  });

  it("reads Accounting's ledger from the posted journal, not from a strategy run", async () => {
    // This is the surface the workspace links to as "Validate the ledger". It used to load
    // getRunLedgerJournal for whichever run headed the reconciliation queue -- a simulation
    // artifact under the name an operator reads as the book of record.
    mockPostedBook();
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([
      {
        journalEntryId: "je-cash-1",
        periodId: LEDGER_PERIOD_ID,
        ledgerBookId: LEDGER_BOOK_ID,
        timestamp: "2026-07-31T00:00:00Z",
        description: "Cash sweep",
        totalDebits: 500,
        totalCredits: 500,
        isBalanced: true,
        lines: []
      }
    ] as never);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");

    expect(screen.getByRole("heading", { name: "Ledger Explorer" })).toBeInTheDocument();
    expect(api.getRunLedgerJournal).not.toHaveBeenCalled();
    expect(ledgerReportsApi.getLedgerPeriodJournalEntries).toHaveBeenCalledWith(LEDGER_PERIOD_ID);

    // Scoped by ledger book and period, the posted book's own coordinates -- not by run.
    expect(screen.getByLabelText("Ledger book")).toBeInTheDocument();
    expect(screen.getByLabelText("Ledger period")).toBeInTheDocument();
    expect(screen.queryByLabelText("Run / period")).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Group consolidation" })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Factor paydown" })).not.toBeInTheDocument();
    const consolidation = new URL(screen.getByRole("link", { name: "Open consolidation" }).getAttribute("href")!, "http://localhost");
    expect(consolidation.pathname).toBe("/accounting/consolidation");
    expect(consolidation.searchParams.get("ledgerBookId")).toBe(LEDGER_BOOK_ID);
    expect(consolidation.searchParams.get("periodId")).toBe(LEDGER_PERIOD_ID);

    // The drill-through carries the period, which is how the detail screen resolves a posted
    // entry. It used to carry a runId, which no posted entry has.
    // The Journal ID column shows the ID itself (not generic link copy), and the posted
    // amounts keep their cents.
    const ledgerTable = await screen.findByRole("table", { name: "Ledger Explorer results" });
    expect(ledgerTable).not.toHaveTextContent("Open journal detail");
    expect(ledgerTable).toHaveTextContent("$500.00");
    expect(screen.getByRole("link", { name: "Open journal je-cash-1" })).toHaveTextContent("je-cash-1");
    expect(screen.getByRole("link", { name: "Open journal je-cash-1" })).toHaveAttribute(
      "href",
      `/accounting/journal-entries/detail?journalEntryId=je-cash-1&periodId=${LEDGER_PERIOD_ID}`
    );
  });

  it.each([
    { periodId: "prior-period" },
    { ledgerBookId: "other-book" },
    { ledgerBookId: null },
    { lines: [{
      entryId: "line-1", journalEntryId: "unrelated-parent", timestamp: "2026-07-31T00:00:00Z",
      accountName: "Cash", accountType: "Asset", debit: 5, credit: 0, description: "Mismatched posting"
    }] }
  ])("rejects an entire journal response with a foreign or missing scope %j and retries in place", async mismatch => {
    mockPostedBook();
    const entry = {
      journalEntryId: "valid-entry", ledgerBookId: LEDGER_BOOK_ID, periodId: LEDGER_PERIOD_ID,
      timestamp: "2026-07-31T00:00:00Z", description: "Matching cash sweep",
      totalDebits: 500, totalCredits: 500, isBalanced: true, lines: []
    };
    const other = { ...entry, ...mismatch, journalEntryId: "foreign-entry", description: "Foreign cash sweep" };
    const journal = vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries)
      .mockResolvedValueOnce([entry, other]).mockResolvedValueOnce([entry]);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    expect(await screen.findByText("Posted journal unavailable")).toBeVisible();
    expect(screen.getByText(/does not match the selected book and period/).closest('[role="alert"]')).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Ledger Explorer results" })).not.toBeInTheDocument();
    expect(screen.queryByText(/foreign-entry|valid-entry|cash sweep/i)).not.toBeInTheDocument();
    expect(screen.queryByText("Journal references")).not.toBeInTheDocument();
    expect(screen.queryByText("Table options")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Download journal CSV (complete period)" })).not.toBeInTheDocument();
    expect(screen.queryByText(/No posted entries match/)).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Retry journal" }));
    expect(await screen.findByRole("table", { name: "Ledger Explorer results" })).toHaveTextContent("Matching cash sweep");
    expect(journal).toHaveBeenCalledTimes(2);
    expect(journal).toHaveBeenLastCalledWith(LEDGER_PERIOD_ID);
    expect(screen.queryByText("Posted journal unavailable")).not.toBeInTheDocument();
    expect(screen.getByLabelText("Ledger period")).toHaveFocus();
  });

  it("distinguishes a missing journal period from a successful empty response", async () => {
    mockPostedBook();
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries)
      .mockRejectedValueOnce(new ApiError({ path: "/api/ledger/periods/x/journal-entries", status: 404 }))
      .mockResolvedValueOnce([]);
    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    expect(await screen.findByText(/selected ledger period could not be found/)).toBeVisible();
    expect(screen.queryByRole("button", { name: "Download journal CSV (complete period)" })).not.toBeInTheDocument();
    expect(screen.queryByText(/0 posted journals · 0 posting lines/)).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Retry journal" }));
    expect(await screen.findByText(/0 posted journals · 0 posting lines/)).toBeVisible();
    expect(screen.queryByText("Posted journal unavailable")).not.toBeInTheDocument();
  });

  it("shows the retained cents at rest and balances the displayed postings without double counting the journal", async () => {
    mockPostedBook();
    const posting = (entryId: string, side: "debit" | "credit", exactValue: string) => {
      const identity = passportIdentity({ subjectId: `je-large:${entryId}:${side}` });
      identity.scope = { ...identity.scope, ledgerBookId: LEDGER_BOOK_ID, periodId: LEDGER_PERIOD_ID, fundProfileId: "fund-alpha" };
      return {
        entryId, journalEntryId: "je-large", timestamp: "2026-07-31T00:00:00Z",
        accountName: entryId, accountType: "Asset", description: "Settlement",
        debit: side === "debit" ? Number(exactValue) : 0,
        credit: side === "credit" ? Number(exactValue) : 0,
        amountPassport: createAmountPassport(identity, entryId, exactValue).reference
      };
    };
    const total = "9007199254740993.01";
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([{
      journalEntryId: "je-large", periodId: LEDGER_PERIOD_ID, ledgerBookId: LEDGER_BOOK_ID,
      timestamp: "2026-07-31T00:00:00Z", description: "Settlement", isBalanced: true,
      totalDebits: Number(total), totalCredits: Number(total),
      lines: [posting("Cash", "debit", "0.01"), posting("Cost", "debit", "9007199254740993"), posting("Fees", "credit", total)]
    }]);
    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    const table = await screen.findByRole("table", { name: "Ledger Explorer results" });
    const footer = within(table).getByRole("row", { name: "Ledger totals" });
    expect(footer).toHaveTextContent("Totals$9,007,199,254,740,993.01$9,007,199,254,740,993.01Balanced");
    expect(table.querySelector("tr.ledger-row--journal")).toHaveTextContent("$9,007,199,254,740,993.01");
    const amount = within(table).getByRole("button", { name: "Inspect credit $9,007,199,254,740,993.01 for Fees in journal je-large" });
    expect(amount).toBeVisible();
    fireEvent.change(screen.getByRole("searchbox", { name: /Search by account/ }), { target: { value: "9007199254740993.00" } });
    expect(await screen.findByRole("row", { name: "Ledger totals" })).toHaveTextContent("Balanced");
    expect(table.querySelectorAll("tr.ledger-row--posting")).toHaveLength(3);
    expect(screen.getByText(/1 posted journal · 3 posting lines/)).toBeVisible();
    expect(screen.getByText("4 rows")).toBeVisible();
    fireEvent.change(screen.getByRole("searchbox", { name: /Search by account/ }), { target: { value: "no such journal" } });
    expect(await screen.findByText(/0 posted journals · 0 posting lines/)).toBeVisible();
    expect(screen.queryByText(/Select a posting amount/)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Download journal CSV (complete period)" })).toBeEnabled();
  });

  it("selects a retained posting amount by entry identity and exact book, period and fund scope", async () => {
    const proofPacket = mockPostedAmount();
    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    expect(getAmountPassport).not.toHaveBeenCalled();
    fireEvent.click(await screen.findByRole("button", { name: "Inspect debit $500.00 for Cash in journal je-proof" }));
    const drawer = await screen.findByRole("dialog", { name: "Amount passport" });
    expect(await within(drawer).findByRole("link", { name: /^Retained journal line/ })).toHaveAttribute("href", proofPacket.evidence[0]!.href);
    expect(getAmountPassport).toHaveBeenCalledWith(proofPacket.reference.identity, expect.objectContaining({ signal: expect.any(AbortSignal) }));
    fireEvent.keyDown(within(drawer).getByRole("button", { name: "Close drawer" }), { key: "Escape" });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("requires a fresh amount click after visiting Trial balance and returning to Ledger", async () => {
    mockPostedAmount();
    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    fireEvent.click(await screen.findByRole("button", { name: "Inspect debit $500.00 for Cash in journal je-proof" }));
    expect(await screen.findByRole("link", { name: /^Retained journal line/ })).toBeInTheDocument();

    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    const amount = await screen.findByRole("button", { name: "Inspect debit $500.00 for Cash in journal je-proof" });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(getAmountPassport).toHaveBeenCalledTimes(1);
    fireEvent.click(amount);
    expect(await screen.findByRole("link", { name: /^Retained journal line/ })).toBeInTheDocument();
    expect(getAmountPassport).toHaveBeenCalledTimes(2);
  });

  it.each(["book", "period"] as const)("requires a fresh amount click after a %s scope round trip", async (scope) => {
    mockPostedAmount();
    const otherBookId = "00000000-0000-0000-0000-0000000000cc";
    const otherPeriodId = "88888888-8888-8888-8888-888888888888";
    const book = {
      ledgerBookId: LEDGER_BOOK_ID, fundProfileId: "fund-alpha", fundStructureNodeId: "entity-alpha",
      fundStructureNodeKind: "Fund", displayName: "Alpha Master Fund", baseCurrency: "USD",
      createdAt: "2026-01-01T00:00:00Z", updatedAt: "2026-01-01T00:00:00Z", accountingBasis: "Primary",
      accountingPolicyId: "legacy-v1", accountingPolicyVersion: "legacy-v1"
    };
    const period = {
      periodId: LEDGER_PERIOD_ID, ledgerBookId: LEDGER_BOOK_ID, fiscalYear: 2026, periodNo: 7,
      label: "July 2026", startDate: "2026-07-01", endDate: "2026-07-31", status: "HardClosed",
      openedAt: "2026-07-01T00:00:00Z", closedAt: "2026-08-02T00:00:00Z", version: 1
    };
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([
      book, { ...book, ledgerBookId: otherBookId, displayName: "Beta Feeder Fund" }
    ] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockImplementation(async (query) => {
      const otherPeriod = { ...period, periodId: otherPeriodId, periodNo: 6, label: "June 2026",
        ledgerBookId: scope === "book" ? otherBookId : LEDGER_BOOK_ID };
      return (query?.ledgerBookId === otherBookId ? [otherPeriod]
        : scope === "period" ? [period, otherPeriod] : [period]) as never;
    });
    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    fireEvent.click(await screen.findByRole("button", { name: "Inspect debit $500.00 for Cash in journal je-proof" }));
    expect(await screen.findByRole("link", { name: /^Retained journal line/ })).toBeInTheDocument();

    const selector = () => document.getElementById(`ledger-${scope}-select`) as HTMLSelectElement;
    fireEvent.change(selector(), { target: { value: scope === "book" ? otherBookId : otherPeriodId } });
    await waitForAsyncEffects();
    await waitForAsyncEffects();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    fireEvent.change(selector(), { target: { value: scope === "book" ? LEDGER_BOOK_ID : LEDGER_PERIOD_ID } });
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    const amount = await screen.findByRole("button", { name: "Inspect debit $500.00 for Cash in journal je-proof" });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(getAmountPassport).toHaveBeenCalledTimes(1);
    fireEvent.click(amount);
    expect(await screen.findByRole("link", { name: /^Retained journal line/ })).toBeInTheDocument();
    expect(getAmountPassport).toHaveBeenCalledTimes(2);
  });

  it("discards pending evidence after a tab round trip until the operator selects the amount again", async () => {
    const proofPacket = mockPostedAmount();
    let completeProof!: (packet: typeof proofPacket) => void;
    vi.mocked(getAmountPassport).mockImplementationOnce(() => new Promise((resolve) => { completeProof = resolve; }));
    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    fireEvent.click(await screen.findByRole("button", { name: "Inspect debit $500.00 for Cash in journal je-proof" }));
    expect(await screen.findByRole("dialog")).toHaveTextContent("Loading amount passport");
    const signal = vi.mocked(getAmountPassport).mock.calls[0][1]?.signal;

    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    expect(signal?.aborted).toBe(true);
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();
    await screen.findByRole("button", { name: "Inspect debit $500.00 for Cash in journal je-proof" });
    await act(async () => { completeProof(proofPacket); });

    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /^Retained journal line/ })).not.toBeInTheDocument();
    expect(getAmountPassport).toHaveBeenCalledTimes(1);
    fireEvent.click(await screen.findByRole("button", { name: "Inspect debit $500.00 for Cash in journal je-proof" }));
    expect(await screen.findByRole("link", { name: /^Retained journal line/ })).toBeInTheDocument();
    expect(getAmountPassport).toHaveBeenCalledTimes(2);
  });

  it("labels posted amounts in the book's currency and claims no evidence it does not have", async () => {
    // Two misstatements on a governed book of record: the debits and credits were formatted in
    // dollars beside a trial balance in the book's own currency, and the evidence column asserted
    // "Linked" from lineCount — which counts debit and credit lines, not evidence.
    mockPostedBook();
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([{
      ledgerBookId: LEDGER_BOOK_ID,
      fundProfileId: "fund-alpha",
      fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
      fundStructureNodeKind: "Fund",
      displayName: "Feeder Fund",
      baseCurrency: "EUR",
      createdAt: "2026-01-01T00:00:00Z",
      updatedAt: "2026-01-01T00:00:00Z",
      accountingBasis: "Primary",
      accountingPolicyId: "legacy-v1",
      accountingPolicyVersion: "legacy-v1"
    }] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([
      {
        journalEntryId: "je-cash-1",
        periodId: LEDGER_PERIOD_ID,
        ledgerBookId: LEDGER_BOOK_ID,
        timestamp: "2026-07-31T00:00:00Z",
        description: "Cash sweep",
        totalDebits: 500,
        totalCredits: 500,
        isBalanced: true,
        lines: [
          {
            entryId: "entry-1",
            journalEntryId: "je-cash-1",
            timestamp: "2026-07-31T00:00:00Z",
            accountName: "Cash",
            accountType: "Asset",
            symbol: null,
            financialAccountId: "1000",
            debit: 500,
            credit: 0,
            description: "Cash sweep",
            dimensions: { entityId: "entity-lux" }
          }
        ]
      }
    ] as never);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");

    const table = await screen.findByRole("table", { name: "Ledger Explorer results" });
    expect(screen.getByText(/1 posted journal · 1 posting line for/)).toBeVisible();
    expect(table).not.toHaveTextContent("Evidence status");
    expect(table).not.toHaveTextContent("Linked");
    expect(table).toHaveTextContent("€500.00");
    expect(table).not.toHaveTextContent("$500");
    // Posting lines inherit their entry's status; instruction copy is not a status value.
    expect(table).not.toHaveTextContent("Select amount for proof");
    // A general-ledger grid: journal rows, indented posting lines, plain amounts and a totals row.
    expect(table).not.toHaveTextContent("Posting amount");
    expect(table).not.toHaveTextContent("00:00 UTC");
    const totals = within(table).getByRole("row", { name: "Ledger totals" });
    expect(totals).toHaveTextContent("Totals");
    // This fixture's only posting is a one-sided debit, so the totals row reports the difference.
    expect(totals).toHaveTextContent("€500.00€0.00Difference €500.00");
    expect(totals).not.toHaveTextContent("Balanced");
    expect(table.querySelector("tr.ledger-row--posting")).not.toBeNull();
    expect(screen.getAllByRole("button", { name: /^Inspect (debit|credit) / }).length).toBeGreaterThan(0);
    // Missing display-name evidence must not promote an internal identifier to an entity name, and
    // when no row has a name the Entity column is said once rather than "unavailable" on every row.
    expect(table).not.toHaveTextContent("Entity name unavailable");
    expect(screen.getByText("Entity: no posting has an entity name; entity IDs are in each journal's detail and in exports")).toBeInTheDocument();
    expect(table).not.toHaveTextContent("entity-lux");
    expect(table).not.toHaveTextContent("All entities");
  });

  it("keeps entity references in the source book when posted entries carry no entity names", async () => {
    mockPostedBook();
    const feederBookId = "00000000-0000-0000-0000-0000000000cc";
    const sourceBook = (await ledgerReportsApi.getLedgerBooks())[0]!;
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([
      sourceBook,
      { ...sourceBook, ledgerBookId: feederBookId, displayName: "Feeder Fund", baseCurrency: "EUR" }
    ]);
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockImplementation(async (query) => query?.ledgerBookId === feederBookId ? [{
      periodId: LEDGER_PERIOD_ID, ledgerBookId: feederBookId, fiscalYear: 2026, periodNo: 7,
      label: "July 2026", startDate: "2026-07-01", endDate: "2026-07-31", status: "HardClosed",
      openedAt: "2026-07-01T00:00:00Z", closedAt: "2026-08-02T00:00:00Z", version: 1
    }] as never : []);
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([{
      journalEntryId: "je-feeder", periodId: LEDGER_PERIOD_ID, ledgerBookId: feederBookId,
      timestamp: "2026-07-31T00:00:00Z", description: "Feeder posting", totalDebits: 500, totalCredits: 500,
      isBalanced: true, lines: [{ entryId: "line-feeder", journalEntryId: "je-feeder",
        timestamp: "2026-07-31T00:00:00Z", accountName: "Cash", accountType: "Asset", symbol: null,
        financialAccountId: "1000", debit: 500, credit: 0, description: "Feeder posting", dimensions: { entityId: "entity-feeder" } }]
    }] as never);

    await renderPage(<LedgerExplorerScreen data={data} />,
      `/accounting/ledger?ledgerBookId=${feederBookId}&periodId=${LEDGER_PERIOD_ID}&symbol=EURUSD&asOf=2026-07-31`);

    // Posted entries carry entity IDs but no entity names, so the Entity column is said once and
    // the entity reference stays in Journal references (and in exports), in the source book's scope.
    const table = await screen.findByRole("table", { name: "Ledger Explorer results" });
    expect(within(table).queryByRole("columnheader", { name: "Entity" })).not.toBeInTheDocument();
    expect(screen.getByText("Entity: no posting has an entity name; entity IDs are in each journal's detail and in exports")).toBeInTheDocument();
    expect(screen.getByText(/je-feeder · Entity reference: entity-feeder/)).toBeInTheDocument();
  });

  it("opens consolidation as a scoped workflow rather than a ledger tail", async () => {
    mockPostedBook();
    await renderPage(<ConsolidationWorkflowScreen />, `/accounting/consolidation?ledgerBookId=${LEDGER_BOOK_ID}&periodId=${LEDGER_PERIOD_ID}`);
    expect(screen.getByRole("heading", { name: "Group consolidation" })).toBeInTheDocument();
    expect(screen.getByLabelText("Elimination book ID")).toHaveValue(LEDGER_BOOK_ID);
    expect(screen.getByLabelText("Elimination period ID")).toHaveValue(LEDGER_PERIOD_ID);
    expect(ledgerReportsApi.getLedgerPeriodJournalEntries).not.toHaveBeenCalled();
  });

  it("opens factor paydown with the governed book and period selectors", async () => {
    mockPostedBook();
    await renderPage(<FactorPaydownScreen />, `/accounting/factor-paydown?ledgerBookId=${LEDGER_BOOK_ID}&periodId=${LEDGER_PERIOD_ID}`);
    expect(screen.getByRole("region", { name: "Factor paydown" })).toBeInTheDocument();
    expect(screen.getByLabelText("Ledger book")).toHaveValue(LEDGER_BOOK_ID);
    expect(screen.getByLabelText("Ledger period")).toHaveValue(LEDGER_PERIOD_ID);
    expect(ledgerReportsApi.getLedgerPeriodJournalEntries).not.toHaveBeenCalled();
    expect(screen.queryByRole("heading", { name: "Group consolidation" })).not.toBeInTheDocument();
  });

  it("keeps the journal tab's selected book when the operator visits the trial balance", async () => {
    // Mounting the tab conditionally stopped the duplicate requests but threw its hook state away,
    // so a non-default book silently reverted to the first one on the way back. The tab stays
    // mounted and idle instead.
    mockPostedBook();
    const FEEDER_BOOK_ID = "00000000-0000-0000-0000-0000000000cc";
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([
      {
        ledgerBookId: LEDGER_BOOK_ID,
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
        fundStructureNodeKind: "Fund",
        displayName: "Alpha Master Fund",
        baseCurrency: "USD",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-01-01T00:00:00Z",
        accountingBasis: "Primary",
        accountingPolicyId: "legacy-v1",
        accountingPolicyVersion: "legacy-v1"
      },
      {
        ledgerBookId: FEEDER_BOOK_ID,
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
        fundStructureNodeKind: "Fund",
        displayName: "Beta Feeder Fund",
        baseCurrency: "EUR",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-01-01T00:00:00Z",
        accountingBasis: "Primary",
        accountingPolicyId: "legacy-v1",
        accountingPolicyVersion: "legacy-v1"
      }
    ] as never);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");

    // The trial-balance tab renders its own book selector under the same label, so target the
    // journal tab's by id.
    const journalBookSelect = () => document.getElementById("ledger-book-select") as HTMLSelectElement | null;

    await waitForAsyncEffects();
    expect(journalBookSelect()?.value).toBe(LEDGER_BOOK_ID);
    fireEvent.change(journalBookSelect()!, { target: { value: FEEDER_BOOK_ID } });
    await waitForAsyncEffects();
    expect(journalBookSelect()?.value).toBe(FEEDER_BOOK_ID);

    // Away to the trial balance and back, through the tabs themselves.
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    expect(journalBookSelect()).toBeNull();

    // The trial-balance tab reads the same scope rather than resolving its own. Holding two
    // independent scopes meant this tab defaulted to the first book and wrote it into the route,
    // so coming back showed book B under a URL that said A.
    const trialBalanceBookSelect = screen.getByRole("combobox", { name: "Ledger book" });
    expect(trialBalanceBookSelect).toHaveValue("Beta Feeder Fund · EUR");
    expect(ledgerReportsApi.getLedgerPeriods).toHaveBeenLastCalledWith({ ledgerBookId: FEEDER_BOOK_ID });

    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();

    expect(journalBookSelect()?.value).toBe(FEEDER_BOOK_ID);
  });

  it("waits for the returning tab's own period response before judging the sibling's selection", async () => {
    // The retained tab keeps its last successful period list while idle, and the marker saying that
    // list was authoritative survived with it. Coming back, route resolution judged the sibling
    // tab's period against the STALE list -- rejected it, and wrote the old period back before the
    // refresh landed, silently undoing the operator's selection on the way between tabs.
    mockPostedBook();
    const AUGUST_PERIOD_ID = "44444444-4444-4444-4444-444444444444";
    const july = {
      periodId: LEDGER_PERIOD_ID,
      ledgerBookId: LEDGER_BOOK_ID,
      fiscalYear: 2026,
      periodNo: 7,
      label: "July 2026",
      startDate: "2026-07-01",
      endDate: "2026-07-31",
      status: "HardClosed",
      openedAt: "2026-07-01T00:00:00Z",
      closedAt: "2026-08-02T00:00:00Z",
      version: 1
    };
    const august = {
      ...july,
      periodId: AUGUST_PERIOD_ID,
      periodNo: 8,
      label: "August 2026",
      startDate: "2026-08-01",
      endDate: "2026-08-31",
      closedAt: "2026-09-02T00:00:00Z"
    };
    // August closes between the first tab's load and the second's, so only the later responses
    // carry it -- which is exactly what makes the retained list stale.
    vi.mocked(ledgerReportsApi.getLedgerPeriods)
      .mockResolvedValueOnce([july] as never)
      .mockResolvedValue([july, august] as never);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    await waitForAsyncEffects();

    const journalPeriodSelect = () => document.getElementById("ledger-period-select") as HTMLSelectElement | null;
    expect(journalPeriodSelect()?.value).toBe(LEDGER_PERIOD_ID);

    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();

    // The operator picks the period that closed since, on the tab that can see it.
    const trialBalancePeriodSelect = screen.getByRole("combobox", { name: "Period" });
    await userEvent.click(trialBalancePeriodSelect);
    await userEvent.click(screen.getByRole("option", { name: "August 2026 · Hard closed" }));
    await waitForAsyncEffects();
    expect(trialBalancePeriodSelect).toHaveValue("August 2026 · Hard closed");

    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(journalPeriodSelect()?.value).toBe(AUGUST_PERIOD_ID);
  });

  it("keeps naming the period when a returning tab's period refresh fails but its entries load", async () => {
    // A partial outage: the retained tab comes back, its period request fails and its journal
    // request succeeds. Emptying the period list on that failure left governed entries rendered
    // under a selector saying no period was available and a scope label naming none -- posted
    // entries on screen with nothing saying which period they belong to. The last good list for
    // THIS book is still correctly labelled, so it stays until a response replaces it.
    mockPostedBook();
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([
      {
        journalEntryId: "je-cash-1",
        periodId: LEDGER_PERIOD_ID,
        ledgerBookId: LEDGER_BOOK_ID,
        timestamp: "2026-07-31T00:00:00Z",
        description: "Cash sweep",
        totalDebits: 500,
        totalCredits: 500,
        isBalanced: true,
        lines: []
      }
    ] as never);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    await waitForAsyncEffects();

    const periodSelect = () => document.getElementById("ledger-period-select") as HTMLSelectElement | null;
    expect(periodSelect()?.value).toBe(LEDGER_PERIOD_ID);

    // The period endpoint goes down while the tab is idle; the journal endpoint stays up.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));

    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    // The entries are still on screen...
    expect(await screen.findByRole("table", { name: "Ledger Explorer results" })).toHaveTextContent("Cash sweep");
    // ...so the period they belong to has to still be named.
    expect(periodSelect()?.value).toBe(LEDGER_PERIOD_ID);
    expect(screen.queryByText(/No ledger periods exist yet/)).not.toBeInTheDocument();
  });

  it("drops the outgoing book's period when discovery falls back to another book", async () => {
    // A book can be deleted while its tab is idle. Discovery then replaces the selection with the
    // first available book -- but the report and journal effects key off selectedPeriodId, not
    // selectedBookId, so the outgoing book's period survived the swap and its entries reloaded
    // under the fallback book's label and base currency. On a book of record that is one book's
    // figures presented as another's.
    const FEEDER_BOOK_ID = "00000000-0000-0000-0000-0000000000cc";
    const FEEDER_PERIOD_ID = "55555555-5555-5555-5555-555555555555";
    const masterBook = {
      ledgerBookId: LEDGER_BOOK_ID,
      fundProfileId: "fund-alpha",
      fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
      fundStructureNodeKind: "Fund",
      displayName: "Alpha Master Fund",
      baseCurrency: "USD",
      createdAt: "2026-01-01T00:00:00Z",
      updatedAt: "2026-01-01T00:00:00Z",
      accountingBasis: "Primary",
      accountingPolicyId: "legacy-v1",
      accountingPolicyVersion: "legacy-v1"
    };
    const feederBook = {
      ...masterBook,
      ledgerBookId: FEEDER_BOOK_ID,
      displayName: "Beta Feeder Fund",
      baseCurrency: "EUR"
    };
    const period = (periodId: string, ledgerBookId: string, label: string) => ({
      periodId,
      ledgerBookId,
      fiscalYear: 2026,
      periodNo: 7,
      label,
      startDate: "2026-07-01",
      endDate: "2026-07-31",
      status: "HardClosed",
      openedAt: "2026-07-01T00:00:00Z",
      closedAt: "2026-08-02T00:00:00Z",
      version: 1
    });

    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([masterBook, feederBook] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockImplementation((query) =>
      Promise.resolve(query?.ledgerBookId === FEEDER_BOOK_ID
        ? [period(FEEDER_PERIOD_ID, FEEDER_BOOK_ID, "July 2026 (feeder)")]
        : [period(LEDGER_PERIOD_ID, LEDGER_BOOK_ID, "July 2026")]) as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue([] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockRejectedValue(new Error("not configured"));
    // Only the feeder period has entries, so seeing them names the book they came from.
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockImplementation((periodId) =>
      Promise.resolve(periodId === FEEDER_PERIOD_ID
        ? [{
          journalEntryId: "je-feeder-1",
          periodId: FEEDER_PERIOD_ID,
          ledgerBookId: FEEDER_BOOK_ID,
          timestamp: "2026-07-31T00:00:00Z",
          description: "Feeder sweep",
          totalDebits: 500,
          totalCredits: 500,
          isBalanced: true,
          lines: []
        }]
        : []) as never);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    await waitForAsyncEffects();

    const bookSelect = () => document.getElementById("ledger-book-select") as HTMLSelectElement | null;
    const periodSelect = () => document.getElementById("ledger-period-select") as HTMLSelectElement | null;

    fireEvent.change(bookSelect()!, { target: { value: FEEDER_BOOK_ID } });
    await waitForAsyncEffects();
    expect(periodSelect()?.value).toBe(FEEDER_PERIOD_ID);
    expect(await screen.findByRole("table", { name: "Ledger Explorer results" })).toHaveTextContent("Feeder sweep");

    // The feeder book is deleted while the tab is idle, and the surviving book cannot answer for
    // its periods -- so nothing arrives to replace the outgoing selection.
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([masterBook] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));

    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(bookSelect()?.value).toBe(LEDGER_BOOK_ID);
    expect(periodSelect()?.value).toBe("");
    expect(screen.queryByText("Feeder sweep")).not.toBeInTheDocument();
  });

  it("says so when the retained period list could not be refreshed", async () => {
    // Retention keeps the period named through an outage, which leaves the selector looking
    // entirely normal. Nothing on this tab consumed the discovery error, so the operator had no
    // sign that the list was stale and might be missing periods closed since.
    mockPostedBook();

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    await waitForAsyncEffects();
    expect(screen.queryByText("Ledger periods are unavailable.")).not.toBeInTheDocument();

    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(screen.getByText("Ledger periods are unavailable.")).toBeInTheDocument();
  });

  it("shows no figures for a period the shared route no longer names", async () => {
    // Round 4 and round 5 combined: the sibling tab selects a period this one has never seen, and
    // this tab's refresh then fails, so it cannot resolve what the route asks for. Loading its own
    // retained period anyway put one period's entries on screen under a URL naming another --
    // a link that does not reproduce the scope it opens.
    mockPostedBook();
    const AUGUST_PERIOD_ID = "44444444-4444-4444-4444-444444444444";
    const july = {
      periodId: LEDGER_PERIOD_ID,
      ledgerBookId: LEDGER_BOOK_ID,
      fiscalYear: 2026,
      periodNo: 7,
      label: "July 2026",
      startDate: "2026-07-01",
      endDate: "2026-07-31",
      status: "HardClosed",
      openedAt: "2026-07-01T00:00:00Z",
      closedAt: "2026-08-02T00:00:00Z",
      version: 1
    };
    const august = { ...july, periodId: AUGUST_PERIOD_ID, periodNo: 8, label: "August 2026" };
    vi.mocked(ledgerReportsApi.getLedgerPeriods)
      .mockResolvedValueOnce([july] as never)
      .mockResolvedValue([july, august] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([
      {
        journalEntryId: "je-cash-1",
        periodId: LEDGER_PERIOD_ID,
        ledgerBookId: LEDGER_BOOK_ID,
        timestamp: "2026-07-31T00:00:00Z",
        description: "Cash sweep",
        totalDebits: 500,
        totalCredits: 500,
        isBalanced: true,
        lines: []
      }
    ] as never);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    await waitForAsyncEffects();
    expect(await screen.findByRole("table", { name: "Ledger Explorer results" })).toHaveTextContent("Cash sweep");

    // The sibling tab discovers August and selects it, putting it in the shared route.
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    await userEvent.click(screen.getByRole("combobox", { name: "Period" }));
    await userEvent.click(screen.getByRole("option", { name: "August 2026 · Hard closed" }));
    await waitForAsyncEffects();

    // Coming back, this tab cannot refresh, so it can never resolve August.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(screen.queryByText("Cash sweep")).not.toBeInTheDocument();
  });

  it("drops a retained period the book has since reported it no longer holds", async () => {
    // A successful EMPTY response is the book answering that it holds no periods at all, so a
    // retained selection does not exist. The validation effect returned early on an empty list, so
    // the tab reloaded that period's figures and wrote it back into the shared route -- results
    // for a period its own selector no longer offered.
    mockPostedBook();
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([
      {
        journalEntryId: "je-cash-1",
        periodId: LEDGER_PERIOD_ID,
        ledgerBookId: LEDGER_BOOK_ID,
        timestamp: "2026-07-31T00:00:00Z",
        description: "Cash sweep",
        totalDebits: 500,
        totalCredits: 500,
        isBalanced: true,
        lines: []
      }
    ] as never);

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    await waitForAsyncEffects();
    expect(await screen.findByRole("table", { name: "Ledger Explorer results" })).toHaveTextContent("Cash sweep");

    // The period is deleted while the tab is idle, and discovery now says so authoritatively.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([] as never);
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect((document.getElementById("ledger-period-select") as HTMLSelectElement | null)?.value).toBe("");
    expect(screen.queryByText("Cash sweep")).not.toBeInTheDocument();
  });

  it("keeps the deep link when book discovery fails on a returning tab", async () => {
    // A books outage clears every selection, but the applied ids still matched the query values,
    // so neither pending gate blocked the write-back and periodId was deleted. Book discovery
    // establishes nothing about whether the period exists, so an outage there must not damage an
    // otherwise valid bookmark -- the same rule the period request already follows.
    mockPostedBook();

    const search = renderLedgerExplorerWithLocation(
      `/accounting/ledger?ledgerBookId=${LEDGER_BOOK_ID}&periodId=${LEDGER_PERIOD_ID}`
    );
    await waitForAsyncEffects();
    await waitForAsyncEffects();
    expect(search()).toContain(LEDGER_PERIOD_ID);

    // The books endpoint goes down while the tab is idle.
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockRejectedValue(new Error("Ledger books are unavailable."));
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    // The link survives to be retried.
    expect(search()).toContain(LEDGER_BOOK_ID);
    expect(search()).toContain(LEDGER_PERIOD_ID);
  });

  it("waits for its own books response before judging a sibling tab's book", async () => {
    // A book can be added while this tab is idle. Its retained list was still marked settled on
    // the way back, so route resolution judged the sibling's newly discovered book against that
    // stale list, called it absent, and wrote the old book back into the shared URL before
    // getBooks returned -- undoing the sibling's selection.
    const SECOND_BOOK_ID = "00000000-0000-0000-0000-0000000000cc";
    const SECOND_PERIOD_ID = "66666666-6666-6666-6666-666666666666";
    mockPostedBook();
    const masterBook = {
      ledgerBookId: LEDGER_BOOK_ID,
      fundProfileId: "fund-alpha",
      fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
      fundStructureNodeKind: "Fund",
      displayName: "Alpha Master Fund",
      baseCurrency: "USD",
      createdAt: "2026-01-01T00:00:00Z",
      updatedAt: "2026-01-01T00:00:00Z",
      accountingBasis: "Primary",
      accountingPolicyId: "legacy-v1",
      accountingPolicyVersion: "legacy-v1"
    };
    const addedBook = { ...masterBook, ledgerBookId: SECOND_BOOK_ID, displayName: "Beta Feeder Fund" };
    const period = (periodId: string, ledgerBookId: string, label: string) => ({
      periodId,
      ledgerBookId,
      fiscalYear: 2026,
      periodNo: 7,
      label,
      startDate: "2026-07-01",
      endDate: "2026-07-31",
      status: "HardClosed",
      openedAt: "2026-07-01T00:00:00Z",
      closedAt: "2026-08-02T00:00:00Z",
      version: 1
    });
    // Only the master book exists when the Ledger tab first loads.
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([masterBook] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockImplementation((query) =>
      Promise.resolve(query?.ledgerBookId === SECOND_BOOK_ID
        ? [period(SECOND_PERIOD_ID, SECOND_BOOK_ID, "July 2026 (feeder)")]
        : [period(LEDGER_PERIOD_ID, LEDGER_BOOK_ID, "July 2026")]) as never);

    const search = renderLedgerExplorerWithLocation("/accounting/ledger");
    await waitForAsyncEffects();
    expect(search()).toContain(LEDGER_BOOK_ID);

    // The second book is created while this tab is idle, and the sibling selects it.
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([masterBook, addedBook] as never);
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    await userEvent.click(screen.getByRole("combobox", { name: "Ledger book" }));
    await userEvent.click(screen.getByRole("option", { name: "Beta Feeder Fund · USD" }));
    await waitForAsyncEffects();
    expect(search()).toContain(SECOND_BOOK_ID);

    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    // The sibling's book survives the return rather than being overwritten from a stale list.
    expect(search()).toContain(SECOND_BOOK_ID);
    expect((document.getElementById("ledger-book-select") as HTMLSelectElement | null)?.value)
      .toBe(SECOND_BOOK_ID);
  });

  it("clears a deep-linked scope that book discovery says does not exist", async () => {
    // A successful EMPTY books response authoritatively establishes that this deployment has no
    // books. Waiting on a non-empty list instead left the request unresolved for ever, so the
    // write-back stayed gated and a link naming a book that is not here was never cleaned up.
    mockPostedBook();
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([] as never);

    const search = renderLedgerExplorerWithLocation(
      `/accounting/ledger?ledgerBookId=${LEDGER_BOOK_ID}&periodId=${LEDGER_PERIOD_ID}`
    );
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(search()).not.toContain(LEDGER_BOOK_ID);
    expect(search()).not.toContain(LEDGER_PERIOD_ID);
  });

  it("does not restore a period the shared route has already given up", async () => {
    // A sibling tab established that the book has no periods and dropped periodId from the route.
    // The retained tab still held its old period, and with the route naming none there was nothing
    // pending to block the write-back -- so it put the stale period back into the shared scope.
    mockPostedBook();

    const search = renderLedgerExplorerWithLocation(
      `/accounting/ledger?ledgerBookId=${LEDGER_BOOK_ID}&periodId=${LEDGER_PERIOD_ID}`
    );
    await waitForAsyncEffects();
    expect(search()).toContain(LEDGER_PERIOD_ID);

    // The sibling tab discovers, authoritatively, that the book now has no periods.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([] as never);
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();
    expect(search()).not.toContain(LEDGER_PERIOD_ID);

    // Coming back, this tab cannot refresh, so it never gets an answer of its own -- and must not
    // publish the period it is still holding over a route that has given it up.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(search()).not.toContain(LEDGER_PERIOD_ID);
  });

  it("does not tell the operator to create a ledger book during an outage", async () => {
    // The empty-results cell hard-coded "create a ledger book and period" for any zero-option
    // result. With the selector above now reporting the API error, an outage showed the failure
    // and an instruction to create accounting data at the same time.
    mockPostedBook();
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(screen.queryByText(/Create a ledger book and period/)).not.toBeInTheDocument();
    expect(screen.getAllByText("Ledger periods are unavailable.").length).toBeGreaterThan(0);
  });

  it("publishes a period the operator picks while the refresh is failing", async () => {
    // The retained options stay selectable through a failed refresh, so a choice made from them is
    // real. Reusing the URL's period whenever nothing had settled left the selector on the new
    // period and the route on the old one -- and that mismatch then suppressed the journal and
    // balance loads, so the period on screen never loaded anything at all.
    const JUNE_PERIOD_ID = "77777777-7777-7777-7777-777777777777";
    mockPostedBook();
    const july = {
      periodId: LEDGER_PERIOD_ID,
      ledgerBookId: LEDGER_BOOK_ID,
      fiscalYear: 2026,
      periodNo: 7,
      label: "July 2026",
      startDate: "2026-07-01",
      endDate: "2026-07-31",
      status: "HardClosed",
      openedAt: "2026-07-01T00:00:00Z",
      closedAt: "2026-08-02T00:00:00Z",
      version: 1
    };
    // Deliberately EARLIER than July, so July stays the default everywhere and the only thing that
    // can put this period in the route is the operator choosing it.
    const june = { ...july, periodId: JUNE_PERIOD_ID, periodNo: 6, label: "June 2026" };
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([july, june] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockImplementation((periodId) =>
      Promise.resolve(periodId === JUNE_PERIOD_ID
        ? [{
          journalEntryId: "je-june-1",
          periodId: JUNE_PERIOD_ID,
          ledgerBookId: LEDGER_BOOK_ID,
          timestamp: "2026-06-30T00:00:00Z",
          description: "June sweep",
          totalDebits: 500,
          totalCredits: 500,
          isBalanced: true,
          lines: []
        }]
        : []) as never);

    const search = renderLedgerExplorerWithLocation("/accounting/ledger");
    await waitForAsyncEffects();
    await waitForAsyncEffects();
    expect(search()).toContain(LEDGER_PERIOD_ID);

    // Go idle, and the period endpoint fails before this tab comes back.
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();
    // Nothing has settled, and the route still names the period this tab was holding.
    expect(search()).toContain(LEDGER_PERIOD_ID);

    // The retained options are still on offer, so the operator picks the other one.
    const periodSelect = document.getElementById("ledger-period-select") as HTMLSelectElement;
    fireEvent.change(periodSelect, { target: { value: JUNE_PERIOD_ID } });
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(periodSelect.value).toBe(JUNE_PERIOD_ID);
    // The shared route follows the choice...
    expect(search()).toContain(JUNE_PERIOD_ID);
    expect(search()).not.toContain(LEDGER_PERIOD_ID);
    // ...and the period on screen actually loads.
    expect(await screen.findByRole("table", { name: "Ledger Explorer results" })).toHaveTextContent("June sweep");
  });

  it.each([1, 2])("allows an explicit period choice when the linked period is unconfirmed (cached count %i)", async (cachedCount) => {
    // The pending gate exists so a deep link is applied before the URL is written back. But a
    // period the operator picked by hand supersedes that request, and without saying so the gate
    // never opened: the screen showed the period they chose while the URL went on naming the one
    // a sibling had put there, with no way out of it.
    const JUNE_PERIOD_ID = "88888888-8888-8888-8888-888888888888";
    mockPostedBook();
    const july = {
      periodId: LEDGER_PERIOD_ID,
      ledgerBookId: LEDGER_BOOK_ID,
      fiscalYear: 2026,
      periodNo: 7,
      label: "July 2026",
      startDate: "2026-07-01",
      endDate: "2026-07-31",
      status: "HardClosed",
      openedAt: "2026-07-01T00:00:00Z",
      closedAt: "2026-08-02T00:00:00Z",
      version: 1
    };
    // Earlier than July, so it is never anyone's default -- only a deliberate pick puts it in play.
    const june = { ...july, periodId: JUNE_PERIOD_ID, periodNo: 6, label: "June 2026" };
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([july, june].slice(0, cachedCount) as never);

    // The route already names June while this tab last applied July: the shared scope moved on
    // while the tab was elsewhere, which is what leaves the request pending.
    const search = renderLedgerExplorerWithLocation(
      `/accounting/ledger?ledgerBookId=${LEDGER_BOOK_ID}&periodId=${LEDGER_PERIOD_ID}`
    );
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    // The sibling can see June even if Ledger only cached July.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([july, june] as never);
    fireEvent.click(screen.getByRole("tab", { name: "Trial balance" }));
    await waitForAsyncEffects();
    await userEvent.click(screen.getByRole("combobox", { name: "Period" }));
    await userEvent.click(screen.getByRole("option", { name: "June 2026 · Hard closed" }));
    await waitForAsyncEffects();
    expect(search()).toContain(JUNE_PERIOD_ID);

    // Back on a tab whose own refresh fails, so nothing can settle.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));
    fireEvent.click(screen.getByRole("tab", { name: "Ledger" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(screen.getByText("Ledger period unconfirmed")).toBeVisible();
    expect(screen.queryByText(/0 posted journals · 0 posting lines/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Download journal CSV (complete period)" })).not.toBeInTheDocument();

    // A native select does not emit change when the operator picks the already selected value.
    const periodSelect = screen.getByLabelText("Ledger period");
    expect(periodSelect).toHaveValue("");
    expect(within(periodSelect).getAllByRole("option")).toHaveLength(cachedCount + 1);
    expect(within(periodSelect).getByRole("option", { name: "Choose a ledger period" })).toBeDisabled();
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockClear();
    await userEvent.selectOptions(periodSelect, LEDGER_PERIOD_ID);
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(periodSelect).toHaveValue(LEDGER_PERIOD_ID);
    expect(search()).toContain(LEDGER_PERIOD_ID);
    expect(search()).not.toContain(JUNE_PERIOD_ID);
    expect(screen.queryByText("Ledger period unconfirmed")).not.toBeInTheDocument();
    expect(within(periodSelect).queryByRole("option", { name: "Choose a ledger period" })).not.toBeInTheDocument();
    expect(ledgerReportsApi.getLedgerPeriodJournalEntries).toHaveBeenLastCalledWith(LEDGER_PERIOD_ID);
    expect(screen.getByRole("button", { name: "Download journal CSV (complete period)" })).toBeDisabled();
  });

  it("offers no ledger filter it does not apply", async () => {
    // "Unposted", "Reversals", "Manual JEs" and "System Generated" changed a label and nothing
    // else, and the results header reported the unfiltered count as that view's. On a governed
    // book of record a control that appears to filter and does not is a misstatement.
    mockPostedBook();

    await renderPage(<LedgerExplorerScreen data={data} />, "/accounting/ledger");

    expect(screen.queryByRole("button", { name: "Manual JEs" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Unposted" })).not.toBeInTheDocument();
    // Search does filter, so it stays.
    expect(screen.getByLabelText("Search by account, amount, journal ID, source, security, entity")).toHaveAttribute(
      "placeholder",
      "Cash, $120,500, AAPL, cash sweep"
    );
  });

  it("switches the ledger explorer to the trial balance tab via the view search param", async () => {
    mockPostedBook();
    vi.mocked(api.getRunLedgerJournal).mockResolvedValue([]);
    vi.mocked(api.getRunTrialBalance).mockResolvedValue([]);

    const tabData = {
      ...data,
      reconciliationQueue: [
        {
          runId: "run-42",
          strategyName: "Paper Index Mean Reversion",
          mode: "paper",
          status: "Running",
          lastUpdated: "3m ago",
          breakCount: 1,
          openBreakCount: 1,
          reconciliationStatus: "BreaksOpen"
        }
      ]
    } as unknown as AccountingWorkspaceResponse;

    await renderPage(<LedgerExplorerScreen data={tabData} />, "/accounting/ledger?view=trial-balance&runId=run-42");

    expect(screen.getByRole("tab", { name: "Trial balance" })).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("tab", { name: "Ledger" })).toHaveAttribute("aria-selected", "false");
    expect(screen.queryByLabelText("Search by account, amount, journal ID, source, security, entity")).not.toBeInTheDocument();
  });

  it("renders the shared case inspector in the reconciliation match workbench", async () => {
    await renderPage(<ReconciliationMatchWorkbenchScreen data={data} />, `/accounting/reconciliation/match?reconciliationBreak=${encodeURIComponent(data.breakQueue[0].breakId)}`);

    expect(screen.getByRole("heading", { name: "Reconciliation Match Workbench" })).toBeInTheDocument();
    expect(screen.getAllByText("Cash variance needs review").length).toBeGreaterThan(0);
    expect(screen.getByRole("link", { name: "Open reconciliation casework" })).toHaveAttribute("href", `/accounting/reconciliation?reconciliationBreak=${encodeURIComponent(data.breakQueue[0].breakId)}`);
    expect(screen.getByRole("combobox", { name: "Case" })).toHaveValue(data.breakQueue[0].breakId);
    expect(screen.getByRole("region", { name: "Case inspector" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Record match decision" })).not.toBeInTheDocument();
  });

  it("names duplicate case choices without exposing keys and preserves exact selection and evidence links", async () => {
    const first = requireFirst(data.breakQueue, "reconciliation break");
    const second = { ...first, breakId: "run-42:second-case" };
    await renderPage(
      <ReconciliationMatchWorkbenchScreen data={{ ...data, breakQueue: [first, second] }} />,
      `/accounting/reconciliation/match?reconciliationBreak=${encodeURIComponent(first.breakId)}`
    );

    const selector = screen.getByRole("combobox", { name: "Case" });
    const secondOption = within(selector).getByRole("option", { name: /Retained case 2$/ });
    expect(secondOption).toHaveValue(second.breakId);
    expect(within(selector).getAllByRole("option").every((option) =>
      !option.textContent?.includes(first.breakId) && !option.textContent?.includes(second.breakId))).toBe(true);
    fireEvent.change(selector, { target: { value: second.breakId } });

    expect(selector).toHaveValue(second.breakId);
    expect(screen.getByRole("link", { name: "Open reconciliation casework" })).toHaveAttribute(
      "href", `/accounting/reconciliation?reconciliationBreak=${encodeURIComponent(second.breakId)}`);
    expect(screen.getByRole("link", { name: "Retained evidence" })).toHaveAttribute(
      "href", `/reporting/evidence?subjectKind=reconciliation-break&subjectId=${encodeURIComponent(second.breakId)}`);
  });

  it.each([
    "runId=import-run&caseId=case%3Asource-break&breakId=source-break",
    "caseId=case%3Asource-break",
    "breakId=statement%3Aqueue-break",
    "runId=import-run"
  ])("opens the addressed statement break in Match with %s", async (query) => {
    const priorBreak = requireFirst(data.breakQueue, "prior reconciliation break");
    const importedBreak = {
      ...priorBreak,
      breakId: "statement:queue-break",
      runId: "statement-reconciliation",
      sourceBreakId: "source-break",
      sourceImportId: "import-run",
      reason: "Imported custodian cash differs from the ledger."
    };
    await renderPage(
      <ReconciliationMatchWorkbenchScreen data={{ ...data, breakQueue: [...data.breakQueue, importedBreak] }} />,
      `/accounting/reconciliation/match?${query}`
    );

    expect(within(screen.getByRole("region", { name: "Case inspector" })).getByRole("heading", { name: importedBreak.reason })).toBeInTheDocument();
    expect(screen.queryByText(priorBreak.reason)).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Retained evidence" })).toHaveAttribute(
      "href", "/reporting/evidence?subjectKind=reconciliation-break&subjectId=statement%3Aqueue-break"
    );
    expect(screen.getByRole("link", { name: "Open reconciliation casework" })).toHaveAttribute(
      "href", "/accounting/reconciliation?reconciliationBreak=statement%3Aqueue-break"
    );
  });

  it("reads the current queue when the imported case is absent from the workspace snapshot", async () => {
    const importedBreak = {
      ...requireFirst(data.breakQueue, "prior reconciliation break"),
      breakId: "statement:queue-break",
      runId: "statement-reconciliation",
      sourceBreakId: "source-break",
      sourceImportId: "import-run",
      fundAccountId: "fund-alpha",
      reason: "Newly published statement break."
    };
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce([importedBreak]);
    await renderPage(
      <ReconciliationMatchWorkbenchScreen data={data} />,
      "/accounting/reconciliation/match?runId=import-run&breakId=source-break&fundAccountId=fund-alpha"
    );

    expect(api.getReconciliationBreakQueue).toHaveBeenCalledWith(
      undefined, "fund-alpha", { signal: expect.any(AbortSignal), allowDevelopmentFallback: false }
    );
    expect(within(screen.getByRole("region", { name: "Case inspector" })).getByRole("heading", { name: importedBreak.reason })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open reconciliation casework" })).toHaveAttribute(
      "href", "/accounting/reconciliation?reconciliationBreak=statement%3Aqueue-break&fundAccountId=fund-alpha"
    );
  });

  it("reports an unavailable case without selecting a different break from the same run", async () => {
    vi.mocked(api.getReconciliationBreakQueue).mockResolvedValueOnce(data.breakQueue);
    await renderPage(
      <ReconciliationMatchWorkbenchScreen data={data} />,
      "/accounting/reconciliation/match?runId=run-42&caseId=case%3Amissing-break&breakId=missing-break"
    );

    expect(screen.getByText("Requested reconciliation break unavailable")).toBeInTheDocument();
    expect(screen.queryByText(requireFirst(data.breakQueue, "prior reconciliation break").reason)).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Retained evidence" })).not.toBeInTheDocument();
  });

  it("renders close calendar tasks", async () => {
    vi.mocked(api.getOperationsCloseCalendar).mockResolvedValueOnce({
      generatedAtUtc: "2026-06-30T02:00:00Z",
      items: [{
        workflowId: "workflow-close-1",
        fundAccountId: "fund-alpha",
        periodId: "2026-06",
        status: "LedgerPostingDraft",
        version: 1,
        nextDueDate: "2026-07-03",
        nextDueTaskId: "trial-balance",
        nextDueLabel: "Run trial balance",
        nextDueOwner: "Controller",
        readinessSeverity: "Warning",
        readinessScore: 68,
        isReadyToClose: false,
        blockerCount: 1,
        openChecklistCount: 2,
        requiredApprovalCount: 2,
        completedApprovalCount: 1,
        route: "/accounting/operations-continuity"
      }]
    });

    await renderPage(<CloseCalendarScreen data={data} />, "/accounting/close-calendar");

    expect(screen.getByRole("heading", { name: "Close Calendar" })).toBeInTheDocument();
    expect(await screen.findByText(/June 2026: Run trial balance · Ledger Posting Draft · owner Controller · due Jul 3, 2026/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open close workflow for June 2026" })).toHaveAttribute("href", "/accounting/operations-continuity");
    expect(screen.getByRole("link", { name: "Open Operations Continuity" })).toHaveAttribute("href", "/accounting/operations-continuity");
    // The month grid shows the workflow on the day its next task is due, above the list view.
    const calendar = screen.getByRole("region", { name: "Close calendar" });
    expect(within(calendar).getByRole("grid", { name: "July 2026" })).toBeInTheDocument();
    const dueDay = within(calendar).getByRole("gridcell", { name: /^3 July 2026/ });
    expect(within(dueDay).getByRole("link", { name: /June 2026: Run trial balance/ })).toHaveAttribute("href", "/accounting/operations-continuity");
    expect(screen.getByRole("heading", { name: "List view" })).toBeInTheDocument();
  });

  describe("close calendar fund narrowing", () => {
    const closeItem = (workflowId: string, fundAccountId: string, periodId: string) => ({
      workflowId,
      fundAccountId,
      periodId,
      status: "LedgerPostingDraft",
      version: 1,
      nextDueDate: "2026-07-03",
      nextDueTaskId: "trial-balance",
      nextDueLabel: `Close ${fundAccountId}`,
      nextDueOwner: "Controller",
      readinessSeverity: "Warning",
      readinessScore: 68,
      isReadyToClose: false,
      blockerCount: 0,
      openChecklistCount: 0,
      requiredApprovalCount: 1,
      completedApprovalCount: 0,
      route: "/accounting/operations-continuity"
    });
    const structure = collectScopeStructureOptions({
      entities: [{ entityId: "E-A", name: "Entity A" }],
      funds: [{ fundId: "F-1", name: "Fund One", entityIds: ["E-A"] }, { fundId: "F-2", name: "Fund Two", entityIds: ["E-A"] }],
      accounts: [
        { accountId: "acct-1", displayName: "Fund one brokerage", fundId: "F-1", entityId: "E-A" },
        { accountId: "acct-2", displayName: "Fund two brokerage", fundId: "F-2", entityId: "E-A" }
      ]
    });
    const mockCalendar = () => vi.mocked(api.getOperationsCloseCalendar).mockResolvedValueOnce({
      generatedAtUtc: "2026-06-30T02:00:00Z",
      items: [
        closeItem("wf-1", "acct-1", "2026-06"),
        closeItem("wf-2", "acct-2", "2026-06"),
        closeItem("wf-3", "acct-unfiled", "2026-06")
      ]
    } as never);
    const renderWithFundScope = (value: FundScopeNarrowingContextValue) => renderPage(
      <FundScopeNarrowingProvider value={value}>
        <CloseCalendarScreen data={data} />
      </FundScopeNarrowingProvider>,
      "/accounting/close-calendar"
    );

    it("lists only the chosen fund's close workflows and counts the ones with no recorded fund", async () => {
      mockCalendar();
      await renderWithFundScope({ structure, loading: false, entityId: null, fundId: "F-1", names: { fundId: "Fund One" } });

      const queue = screen.getByRole("list", { name: "Close workflow queue" });
      expect(within(queue).getAllByRole("listitem")).toHaveLength(1);
      expect(within(queue).getByText(/Close acct-1/)).toBeInTheDocument();
      expect(screen.getByRole("status", { name: "Close calendar fund scope" })).toHaveTextContent(
        "Narrowed to fund Fund One: showing 1 of 3 close workflows. 1 with no recorded fund not shown."
      );
    });

    it("lists every close workflow, with an honest note, when the organization graph is unavailable", async () => {
      mockCalendar();
      await renderWithFundScope({ structure: UNAVAILABLE_SCOPE_STRUCTURE, loading: false, entityId: null, fundId: "F-1", names: { fundId: "F-1" } });

      expect(within(screen.getByRole("list", { name: "Close workflow queue" })).getAllByRole("listitem")).toHaveLength(3);
      expect(screen.getByRole("status", { name: "Close calendar fund scope" })).toHaveTextContent(
        "Not narrowed by entity or fund: the organization structure could not be loaded, so all authorized close workflows are shown."
      );
    });
  });

  it("renders approval inbox rows with per-approval decision links", async () => {
    await renderPage(<ApprovalInboxScreen data={data} />, "/accounting/approvals/inbox");

    expect(screen.getByRole("heading", { name: "Close plan approvals" })).toBeInTheDocument();
    expect(screen.getByText("Journal entry approval")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Review and decide Journal entry approval" })).toHaveAttribute(
      "href",
      "/accounting/approvals?approvalId=approval-je-1"
    );
    expect(screen.getByText("What evidence supports it?")).toBeInTheDocument();
  });

  it("counts and lists only submitted approvals awaiting a reviewer decision", async () => {
    const approvals = ["Pending", "Submitted", "ReviewerAssigned", "Approved", "Rejected"].map((status) => ({
      approvalId: `approval-${status}`,
      label: `${status} close approval`,
      status
    }));
    const mixedStatuses = { ...data, closePlans: [{ approvals }] };

    await renderPage(<ApprovalInboxScreen data={mixedStatuses} />, "/accounting/approvals/inbox");

    expect(screen.getByText("Pending approvals", { selector: "div" }).parentElement).toHaveTextContent("Pending approvals2");
    const queue = screen.getByRole("list", { name: "Pending approvals" });
    expect(within(queue).getAllByRole("listitem")).toHaveLength(2);
    for (const status of ["Submitted", "ReviewerAssigned"]) {
      expect(within(queue).getByRole("link", { name: `Review and decide ${status} close approval` })).toHaveAttribute(
        "href", `/accounting/approvals?approvalId=approval-${status}`
      );
    }
    for (const status of ["Pending", "Approved", "Rejected"]) {
      expect(screen.queryByText(`${status} close approval`)).not.toBeInTheDocument();
    }
  });

  it.each([
    { approvals: [] },
    { approvals: [{ approvalId: "approved", label: "Completed approval", status: "Approved" }] },
    { approvals: [{ approvalId: "pending", label: "Unsubmitted approval", status: "Pending" }] }
  ])("shows a confirmed zero for a supplied queue with no pending decisions (%j)", async ({ approvals }) => {
    await renderPage(<ApprovalInboxScreen data={{ ...data, closePlans: [{ approvals }] } as AccountingWorkspaceResponse} />, "/accounting/approvals/inbox");

    expect(screen.getByText("Pending approvals", { selector: "div" }).parentElement).toHaveTextContent("Pending approvals0");
    expect(screen.getByText("Accounting workspace")).toBeInTheDocument();
    expect(screen.getByText("No pending approvals in the supplied accounting scope")).toBeInTheDocument();
    expect(screen.queryByRole("list", { name: "Pending approvals" })).not.toBeInTheDocument();
  });

  it.each([
    { closePlans: undefined },
    { closePlans: null }
  ])("does not treat an absent approval feed as zero (%j)", async ({ closePlans }) => {
    await renderPage(<ApprovalInboxScreen data={{ ...data, closePlans } as AccountingWorkspaceResponse} />, "/accounting/approvals/inbox");

    expect(screen.getByText("Pending approvals", { selector: "div" }).parentElement).toHaveTextContent("Pending approvalsNot available");
    expect(screen.getByText("No approval feed supplied")).toBeInTheDocument();
    expect(screen.getByText("Approval queue not supplied")).toBeInTheDocument();
    expect(screen.queryByRole("list", { name: "Pending approvals" })).not.toBeInTheDocument();
  });

  it("distinguishes a malformed close-plan feed from an absent or empty approval queue", async () => {
    await renderPage(<ApprovalInboxScreen data={{ ...data, closePlans: "unavailable" } as AccountingWorkspaceResponse} />, "/accounting/approvals/inbox");

    expect(screen.getByText("Pending approvals", { selector: "div" }).parentElement).toHaveTextContent("Pending approvalsNot available");
    expect(screen.getByText("Accounting workspace (unavailable)")).toBeInTheDocument();
    expect(screen.getByText("Approval queue incomplete")).toBeInTheDocument();
    expect(screen.getByText(/close-plan approval feed is malformed/)).toBeInTheDocument();
    expect(screen.queryByText("Approval queue not supplied")).not.toBeInTheDocument();
    expect(screen.queryByText("No pending approvals in the supplied accounting scope")).not.toBeInTheDocument();
  });

  it("counts pending decisions across every supplied close plan and retains workflow identity in links", async () => {
    const closePlans = [
      { workflowId: "workflow-empty", approvals: [] },
      { workflowId: "workflow-june", approvals: [{ approvalId: "june-review", label: "June close", status: "Submitted" }] },
      { workflowId: "workflow-july", approvals: [
        { approvalId: "july-review", label: "July close", status: "ReviewerAssigned" },
        { approvalId: "july-complete", label: "July approved", status: "Approved" }
      ] }
    ];
    await renderPage(<ApprovalInboxScreen data={{ ...data, closePlans } as AccountingWorkspaceResponse} />, "/accounting/approvals/inbox");

    expect(screen.getByText("Pending approvals", { selector: "div" }).parentElement).toHaveTextContent("Pending approvals2");
    expect(within(screen.getByRole("list", { name: "Pending approvals" })).getAllByRole("listitem")).toHaveLength(2);
    expect(screen.getByRole("link", { name: "Review and decide June close" })).toHaveAttribute("href", "/accounting/approvals?approvalId=june-review&workflowId=workflow-june");
    expect(screen.getByRole("link", { name: "Review and decide July close" })).toHaveAttribute("href", "/accounting/approvals?approvalId=july-review&workflowId=workflow-july");
    expect(screen.queryByText("July approved")).not.toBeInTheDocument();
  });

  it("marks a partial multi-plan feed without hiding its known pending decisions", async () => {
    const closePlans = [
      null,
      { workflowId: "workflow-missing", approvals: null },
      { workflowId: "workflow-known", approvals: [{ approvalId: "known-review", label: "Known pending decision", status: "Submitted" }] }
    ];
    await renderPage(<ApprovalInboxScreen data={{ ...data, closePlans } as AccountingWorkspaceResponse} />, "/accounting/approvals/inbox");

    expect(screen.getByText("Pending approvals", { selector: "div" }).parentElement).toHaveTextContent("Pending approvals1 confirmed");
    expect(screen.getByText("Accounting workspace (partial)")).toBeInTheDocument();
    expect(screen.getByText("Approval queue incomplete")).toBeInTheDocument();
    expect(screen.getByText(/missing or malformed for 2 of 3 close plans/)).toBeInTheDocument();
    expect(within(screen.getByRole("list", { name: "Pending approvals" })).getAllByRole("listitem")).toHaveLength(1);
    expect(screen.queryByText("No pending approvals in the supplied accounting scope")).not.toBeInTheDocument();
  });

  it.each([undefined, "workflow-known"])("offers queue navigation rather than a specific decision when an approval reference is missing (%s)", async (workflowId) => {
    const closePlans = [{ workflowId, approvals: [{ label: "Unreferenced review", status: "Submitted" }] }];
    await renderPage(<ApprovalInboxScreen data={{ ...data, closePlans } as AccountingWorkspaceResponse} />, "/accounting/approvals/inbox");

    const link = screen.getByRole("link", { name: "Open approvals for Unreferenced review" });
    expect(link).toHaveTextContent("Open approvals");
    expect(link).toHaveAttribute("href", workflowId ? `/accounting/approvals?workflowId=${workflowId}` : "/accounting/approvals");
    expect(screen.queryByRole("link", { name: "Review and decide Unreferenced review" })).not.toBeInTheDocument();
  });

  it("does not report zero when every supplied close plan is missing its approval feed", async () => {
    await renderPage(<ApprovalInboxScreen data={{ ...data, closePlans: [{ periodId: "2026-06" }] } as AccountingWorkspaceResponse} />, "/accounting/approvals/inbox");

    expect(screen.getByText("Pending approvals", { selector: "div" }).parentElement).toHaveTextContent("Pending approvalsNot available");
    expect(screen.getByText("Approval queue incomplete")).toBeInTheDocument();
    expect(screen.queryByText("No pending approvals in the supplied accounting scope")).not.toBeInTheDocument();
  });

  it("does not invent pending approvals for missing, unrecognized, or malformed statuses", async () => {
    const approvals = [
      { approvalId: "submitted", label: "Submitted review", status: "Submitted" },
      { approvalId: "unknown", label: "Unknown review", status: "Pending review" },
      { approvalId: "missing", label: "Missing status" },
      null
    ];
    await renderPage(<ApprovalInboxScreen data={{ ...data, closePlans: [{ approvals }] } as AccountingWorkspaceResponse} />, "/accounting/approvals/inbox");

    expect(screen.getByText("Pending approvals", { selector: "div" }).parentElement).toHaveTextContent("Pending approvals1 confirmed");
    expect(within(screen.getByRole("list", { name: "Pending approvals" })).getAllByRole("listitem")).toHaveLength(1);
    expect(screen.getByText("Approval statuses need review")).toBeInTheDocument();
    expect(screen.getByText(/3 approvals with an unavailable or unrecognized status/)).toBeInTheDocument();
    expect(screen.queryByText("Unknown review")).not.toBeInTheDocument();
    expect(screen.queryByText("Missing status")).not.toBeInTheDocument();
  });

});
