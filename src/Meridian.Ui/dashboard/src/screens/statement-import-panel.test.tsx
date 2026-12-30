import { listStatementInbox } from "@/lib/api/statement-inbox.api";
import { useLocation } from "react-router-dom";
import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import { reconcileStatementRun } from "@/lib/api/statement-run-detail.api";
import { StatementImportPanel } from "@/screens/statement-import-panel";
import { StatementImportPreviewDetails } from "@/screens/statement-import-preview";
import { buildStatementMappingProfileDraft, statementMappingProfileFromDraft } from "@/screens/statement-import-panel.view-model";
import type { StatementImportPanelServices } from "@/screens/statement-import-panel.view-model";
import type { StatementFetchPanelServices } from "@/screens/statement-fetch-panel.view-model";
import { renderWithRouter } from "@/test/render";
import type {
  StatementConnectorDescriptor,
  StatementImportCommitResult,
  StatementImportPreview,
  StatementFetchSchedule,
  StatementMappingProfile
} from "@/types";

vi.mock("@/lib/api/statement-inbox.api", () => ({ listStatementInbox: vi.fn() }));
vi.mock("@/lib/api/statement-run-detail.api", () => ({ reconcileStatementRun: vi.fn() }));

const connectors: StatementConnectorDescriptor[] = [
  {
    connectorId: "generic-csv",
    displayName: "Generic CSV",
    fileExtensions: [".csv"],
    supportsFileImport: true,
    supportsRemoteFetch: false,
    requiresMappingProfile: false,
    defaultProfileId: null
  }
];

const profiles: StatementMappingProfile[] = [
  {
    schemaVersion: 1,
    profileId: "builtin-generic",
    displayName: "Built-in generic",
    format: "csv",
    csv: { delimiter: ",", quote: "\"", hasHeader: true },
    culture: null,
    dateFormats: null,
    fields: [],
    activityCodes: [],
    lastAcceptedFingerprint: null,
    isBuiltIn: true,
    notes: null
  }
];

const preview: StatementImportPreview = {
  reviewId: "review-synthetic-1",
  connectorId: "generic-csv",
  connectorDisplayName: "Generic CSV",
  profileId: "builtin-generic",
  fileName: "statement.csv",
  fileSizeBytes: 64,
  detectedColumns: ["Symbol"],
  columnMappings: [
    { sourceColumn: "Symbol", canonicalField: "symbol", confidence: "Exact", score: 1, rationale: "Exact header match." },
    { sourceColumn: "Mystery", canonicalField: null, confidence: "Unmapped", score: 0, rationale: "No candidate field." }
  ],
  recordCount: 1,
  kindSummaries: [
    {
      kind: "Transaction",
      recordCount: 1,
      sampleRecords: [
        {
          kind: "Transaction",
          account: "U-100",
          symbol: "AAPL",
          quantity: 10,
          price: 187.25,
          cashAmount: -1872.5,
          activityType: "Buy",
          tradeDate: "2026-06-01",
          settlementDate: null,
          currency: "USD",
          feesCommission: null,
          externalTransactionId: "TXN-1"
        }
      ]
    }
  ],
  issues: [
    { code: "FORMAT_DRIFT", severity: "Warning", rowNumber: null, field: null, message: "Header layout drifted." }
  ],
  profileSuggestions: [{ profileId: "builtin-generic", displayName: "Built-in generic", score: 0.9 }],
  status: "ReadyToImport",
  nextAction: "Commit the import to create a reconciliation run."
};

const commitResult: StatementImportCommitResult = {
  runId: "stmt-run-77",
  duplicate: false,
  recordCount: 1,
  kindSummaries: preview.kindSummaries,
  breakCount: 1,
  caseCount: 1,
  retainedSourcePath: "reconciliation/statement-connector-imports/sc-1/statement.csv",
  retainedCanonicalPath: "reconciliation/statement-connector-imports/sc-1/canonical.csv",
  status: "Imported",
  nextAction: "Review the reconciliation queue.",
  evidenceVaultIdentity: {
    vaultId: "ev-1234567890abcdef12345678",
    subjectKind: "statement-run",
    subjectId: "stmt-run-77",
    manifestPath: "workstation/evidence/_vault/ev-1234567890abcdef12345678/manifest.json",
    manifestRoute: "/workstation/evidence/_vault/ev-1234567890abcdef12345678/manifest.json",
    retainedAt: "2026-07-02T00:00:00Z",
    contentHashSha256: "abc123",
    schemaVersion: 1,
    storageKind: "file-bundle",
    artifacts: [],
    supportRequests: [],
    requestLists: [],
    documents: [],
    manifestSnapshot: null
  },
  evidenceWorkbenchRoute: "/accounting/evidence?subjectKind=statement-run&subjectId=stmt-run-77&documentClassification=Statement",
  reconciliationRoute: "/accounting/reconciliation/match?runId=stmt-run-77",
  breakIds: ["break-cash-1"],
  caseIds: ["case:break-cash-1"],
  reconciliationCaseLinks: [
    {
      caseId: "case:break-cash-1",
      breakId: "break-cash-1",
      route: "/accounting/reconciliation/match?runId=stmt-run-77&caseId=case%3Abreak-cash-1&breakId=break-cash-1",
      label: "Cash break case",
      status: "Open",
      priority: "High",
      reason: "Cash statement break from imported file.",
      suggestedNextAction: "Assign the case and attach cash support."
    }
  ],
  nextActions: ["Open retained statement evidence in Evidence Vault.", "Review reconciliation cases and linked statement evidence."],
  statementReconciliationReportWorkflowId: "statement-reconciliation-report-0123456789abcdef0123456789abcdef",
  statementReconciliationReportStatusRoute: "/api/workstation/reconciliation/statement-reconciliation-report/statement-reconciliation-report-0123456789abcdef0123456789abcdef",
  operationsWorkflowId: "35995e0d-4726-41c2-9b18-275129868c6a",
  accountingScope: {
    fundProfileId: "fund-profile-alpha",
    ledgerBookId: "5dca0d66-b576-44d9-a24a-9f2651bf163c",
    accountingPeriodId: "44a5b4ac-7068-4775-8978-d76138a9428e",
    asOfDate: "2026-06-30"
  }
};

const remoteConnector: StatementConnectorDescriptor = {
  connectorId: "alpaca-activity",
  displayName: "Alpaca account activity",
  fileExtensions: [".json"],
  supportsFileImport: true,
  supportsRemoteFetch: true,
  requiresMappingProfile: false,
  defaultProfileId: "builtin-generic"
};

const fetchSchedule: StatementFetchSchedule = {
  scheduleId: "alpaca-daily",
  connectorId: "alpaca-activity",
  externalAccountId: "PA3ALPACA01",
  fundAccountId: "FUND-A",
  sourceInstitution: "Alpaca",
  mappingProfileId: "builtin-generic",
  toleranceProfileId: "statement-default",
  cadenceHours: 24,
  enabled: true,
  lastRunAtUtc: null,
  lastRunStatus: null,
  nextDueAtUtc: null,
  sourceKind: "broker",
  periodStart: "2026-07-01",
  periodEnd: "2026-07-31",
  accountingScope: {
    fundProfileId: "fund-a",
    ledgerBookId: "11111111-1111-1111-1111-111111111111",
    accountingPeriodId: "22222222-2222-2222-2222-222222222222",
    asOfDate: "2026-07-31"
  }
};

function makeServices(): StatementImportPanelServices {
  return {
    getAccounts: vi.fn(async () => [{ accountId: "FUND-A", accountCode: "A-100", institution: "Interactive Brokers" }]),
    getConnectors: vi.fn(async () => connectors),
    listMappingProfiles: vi.fn(async () => profiles),
    upsertMappingProfile: vi.fn(async (profile: StatementMappingProfile) => profile),
    previewImport: vi.fn(async () => preview),
    commitImport: vi.fn(async () => commitResult)
  };
}

function makeFetchServices(): StatementFetchPanelServices {
  return {
    deleteSchedule: vi.fn(async () => undefined),
    fetchPreview: vi.fn(async () => preview),
    listSchedules: vi.fn(async () => [fetchSchedule]),
    runSchedule: vi.fn(async () => commitResult),
    upsertSchedule: vi.fn(async () => fetchSchedule)
  };
}

describe("StatementImportPanel", () => {
  it("restores a prior submission without an automatic retry or editable decisions", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    const decision = { rowId: "row-1", disposition: "AcceptAsBreak" as const, reason: "Check reference" };
    vi.mocked(services.getAccounts).mockResolvedValue([
      { accountId: "FUND-A", accountCode: "A-100", institution: "Sample Bank", supportsInbox: true },
      { accountId: "FUND-B", accountCode: "B-100", institution: "Broker" }
    ]);
    vi.mocked(listStatementInbox).mockResolvedValue({
      items: [{ id: "delivery-7", sourceId: "feed", profileId: "bank-csv-v1", owner: "Pat", channel: "Local",
        name: "June cash", receivedAt: "2026-07-01T00:00:00Z", recovery: { periodStart: "2026-06-01",
          periodEnd: "2026-06-30", reviewId: preview.reviewId!, rowDispositions: [decision] } }], schedules: []
    });
    renderWithRouter(<StatementImportPanel services={services} />, {
      initialEntries: ["/accounting/statement-import?inboxAccount=FUND-A"]
    });
    await user.click(await screen.findByRole("button", { name: "Recover June cash" }, { timeout: 10000 }));
    expect(screen.getByLabelText("Period start")).toHaveAttribute("readonly");
    expect(screen.getByLabelText("Period end")).toHaveValue("2026-06-30");
    const commit = screen.getByRole("button", { name: "Commit statement import" });
    await waitFor(() => expect(commit).toBeEnabled(), { timeout: 10000 });
    expect(services.commitImport).not.toHaveBeenCalled();
    await user.click(commit);
    expect(services.commitImport).toHaveBeenCalledWith(expect.objectContaining({ rowDispositions: [decision] }));
  });

  it("binds an approved inbox delivery to the account and still requires preview and explicit commit", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    vi.mocked(services.getAccounts).mockResolvedValue([{ accountId: "FUND-A", accountCode: "A-100", institution: "Interactive Brokers", supportsInbox: true }]);
    vi.mocked(listStatementInbox).mockResolvedValue({
      items: [{ id: "delivery-7", sourceId: "feed", profileId: "bank-csv-v1", owner: "Pat", channel: "REST",
        name: "June cash", receivedAt: "2026-07-01T00:00:00Z" }],
      schedules: [{ schedule: "Daily pickup", owner: "Sam", checkedAt: "2026-07-01T12:30:00Z", outcome: "Expected file missing." }]
    });
    renderWithRouter(<StatementImportPanel services={services} />, {
      initialEntries: ["/accounting/statement-import?inboxAccount=FUND-A&delivery=delivery-7"]
    });
    await user.click(await screen.findByRole("button", { name: "Review June cash" }, { timeout: 10000 }));
    expect(screen.getByText(/Expected file missing/)).toBeInTheDocument();
    expect(screen.getByLabelText("Fund account")).toBeDisabled();
    expect(screen.getByLabelText("External account")).toHaveValue("A-100");
    expect(screen.getByLabelText("Source institution")).toHaveAttribute("readonly");
    expect(services.previewImport).not.toHaveBeenCalled();
    await user.type(screen.getByLabelText("Period start"), "2026-06-01");
    await user.type(screen.getByLabelText("Period end"), "2026-06-30");
    const commit = screen.getByRole("button", { name: "Commit statement import" });
    await waitFor(() => expect(commit).toBeEnabled());
    expect(screen.getByText("-1872.5 USD")).toBeInTheDocument();
    const scope = { sourceKind: "custodian", externalAccountId: "A-100", fundAccountId: "FUND-A",
      file: expect.objectContaining({ deliveryId: "delivery-7" }) };
    expect(services.previewImport).toHaveBeenCalledWith(expect.objectContaining(scope));
    expect(services.commitImport).not.toHaveBeenCalled();
    await user.click(commit);
    expect(services.commitImport).toHaveBeenCalledWith(expect.objectContaining({ ...scope, reviewId: preview.reviewId }));
    await user.click(screen.getByRole("button", { name: "Clear delivery" }));
    expect(screen.getByLabelText("Connector")).toBeEnabled();
    expect(screen.getByLabelText("Fund account")).toBeEnabled();
  });

  it("does not dispatch an unscoped preview and retries after the account scope is complete", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    renderWithRouter(<StatementImportPanel services={services} />, {
      initialEntries: ["/accounting/statement-import"]
    });

    await waitFor(() => expect(screen.getByLabelText("Connector")).toBeEnabled());
    const fileInput = screen.getByLabelText<HTMLInputElement>("Statement file", { selector: "input" });
    await user.upload(fileInput, new File(["Symbol\nAAPL"], "statement.csv", { type: "text/csv" }));

    expect(services.previewImport).not.toHaveBeenCalled();

    await user.type(screen.getByLabelText("Source institution"), "Interactive Brokers");
    await user.selectOptions(screen.getByLabelText("Fund account"), "FUND-A");
    await user.type(screen.getByLabelText("External account"), "U-100");
    await user.type(screen.getByLabelText("Period start"), "2026-06-01");
    expect(services.previewImport).not.toHaveBeenCalled();

    await user.type(screen.getByLabelText("Period end"), "2026-06-30");

    await waitFor(() => expect(services.previewImport).toHaveBeenCalledTimes(1));
    expect(services.previewImport).toHaveBeenCalledWith(expect.objectContaining({
      externalAccountId: "U-100",
      sourceKind: "broker",
      sourceInstitution: "Interactive Brokers",
      fundAccountId: "FUND-A",
      periodStart: "2026-06-01",
      periodEnd: "2026-06-30"
    }));
  });

  it("tells the user which commit fields the preview is waiting on", async () => {
    // The gate above is real, but it used to be silent: uploading a file cleared the preview and
    // its error and showed nothing, so there was no way to learn what was missing.
    const user = userEvent.setup();
    const services = makeServices();
    renderWithRouter(<StatementImportPanel services={services} />, {
      initialEntries: ["/accounting/statement-import"]
    });

    await waitFor(() => expect(screen.getByLabelText("Connector")).toBeEnabled());
    const fileInput = screen.getByLabelText<HTMLInputElement>("Statement file", { selector: "input" });
    await user.upload(fileInput, new File(["Symbol\nAAPL"], "june-statement.csv", { type: "text/csv" }));

    expect(await screen.findByText(/Preview is waiting on the commit details/)).toBeInTheDocument();
    // Assert on the notice's own detail line; the upload control also echoes the file name.
    const detail = screen.getByText(/Meridian reads june-statement\.csv/);
    expect(detail).toHaveTextContent("Source institution");
    expect(detail).toHaveTextContent("Fund account");
    expect(detail).toHaveTextContent("Period end");
    expect(detail).toHaveTextContent("Commit import");

    await user.type(screen.getByLabelText("Source institution"), "Interactive Brokers");
    await user.selectOptions(screen.getByLabelText("Fund account"), "FUND-A");
    await user.type(screen.getByLabelText("External account"), "U-100");
    await user.type(screen.getByLabelText("Period start"), "2026-06-01");
    await user.type(screen.getByLabelText("Period end"), "2026-06-30");

    await waitFor(() =>
      expect(screen.queryByText(/Preview is waiting on the commit details/)).not.toBeInTheDocument()
    );
  });

  it("fills Source institution from the connector the user picks", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    renderWithRouter(<StatementImportPanel services={services} />, {
      initialEntries: ["/accounting/statement-import"]
    });

    await waitFor(() => expect(screen.getByLabelText("Connector")).toBeEnabled());
    await user.selectOptions(screen.getByLabelText("Connector"), "generic-csv");

    expect(screen.getByLabelText<HTMLInputElement>("Source institution").value).toBe("Generic CSV");
  });

  it("retains bank conventions when cloning a profile and shows exact review totals", () => {
    const bank = { version: 3, encoding: "utf-16le", signConvention: "DebitPositive" };
    const draft = buildStatementMappingProfileDraft({
      ...profiles[0], csv: { delimiter: ";", quote: '"', hasHeader: true, bank }
    }, { clone: true });
    expect(statementMappingProfileFromDraft(draft).csv?.bank).toEqual({ ...bank, version: 1 });
    renderWithRouter(<StatementImportPreviewDetails selectedKind={null} onSelectKind={vi.fn()} preview={{
      ...preview, bankStatement: {
        profileId: "bank-csv-v1", profileVersion: 2, profileDigest: "rules", sourceDigest: "source", normalizedDigest: "output",
        statementDate: "2026-06-30", revision: 3, currency: "USD", received: 5, accepted: 3, rejected: 1, duplicates: 1,
        inflows: "123456789012.123456", outflows: "12", closingBalance: null, driftDetected: true
      }
    }} />);
    const summary = screen.getByRole("region", { name: "Bank statement totals" });
    expect(summary).toHaveTextContent("Received 5 · Accepted 3 · Duplicate 1 · Rejected 1");
    expect(summary).toHaveTextContent("123,456,789,012.123456");
    expect(summary).toHaveTextContent("The bank changed its columns");
  });

  it("shows missing and zero measurements separately and explains a blocked draft", () => {
    const source = { sourceTransactionId: "TXN-1", sourceRevision: 2, currency: "USD" };
    const record = { ...preview.kindSummaries[0]!.sampleRecords[0]!, journalPreview: {
      classification: "bond-purchase", ruleId: "activity.bond-purchase.v1", reviewReason: "Check accrued interest",
      cash: { ...source, sourceField: "netCash", componentId: "cash", amount: -100 },
      components: [
        { ...source, sourceField: "accruedInt", componentId: "component.accruedInterest", amount: null },
        { ...source, sourceField: "ibCommission", componentId: "component.commission", amount: 0 }
      ],
      remainingCashDifference: null, journalLines: []
    } };
    renderWithRouter(<StatementImportPreviewDetails selectedKind="Transaction" onSelectKind={vi.fn()}
      preview={{ ...preview, kindSummaries: [{ kind: "Transaction", recordCount: 1, sampleRecords: [record] }] }} />);
    const section = screen.getByLabelText("Journal preview");
    expect(section).toHaveTextContent("TXN-1 · Revision 2");
    expect(section).toHaveTextContent("Check accrued interest");
    expect(section).toHaveTextContent("Missing");
    expect(section).toHaveTextContent("0 USD");
    expect(section).toHaveTextContent("Remaining cash difference");
  });

  it("renders the source controls, previews an uploaded file, and stays accessible", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    const { container } = renderWithRouter(<StatementImportPanel services={services} />, {
      initialEntries: ["/accounting/statement-import"]
    });

    expect(screen.getByRole("heading", { name: "Upload or fetch a statement" })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByLabelText("Connector")).toBeEnabled());
    expect(screen.getByRole("option", { name: "Auto-detect connector" })).toBeInTheDocument();
    expect(screen.getByRole("option", { name: "Built-in generic (built-in)" })).toBeInTheDocument();

    await user.type(screen.getByLabelText("Source institution"), "Interactive Brokers");
    await user.selectOptions(screen.getByLabelText("Fund account"), "FUND-A");
    await user.type(screen.getByLabelText("External account"), "U-100");
    await user.type(screen.getByLabelText("Period start"), "2026-06-01");
    await user.type(screen.getByLabelText("Period end"), "2026-06-30");
    const fileInput = screen.getByLabelText<HTMLInputElement>("Statement file", { selector: "input" });
    await user.upload(fileInput, new File(["Symbol\nAAPL"], "statement.csv", { type: "text/csv" }));

    await waitFor(() => expect(screen.getByRole("heading", { name: "Preview: statement.csv" })).toBeInTheDocument());
    expect(screen.getByRole("table", { name: "Statement column mappings" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Transaction/ })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("table", { name: "Sample Transaction records" })).toBeInTheDocument();
    expect(screen.getByLabelText("Statement import issues")).toHaveTextContent("FORMAT_DRIFT");
    expect(screen.getByLabelText("Suggested mapping profiles")).toHaveTextContent("Built-in generic");
    expect(services.previewImport).toHaveBeenCalledWith(expect.objectContaining({
      externalAccountId: "U-100",
      sourceKind: "broker",
      sourceInstitution: "Interactive Brokers",
      fundAccountId: "FUND-A",
      periodStart: "2026-06-01",
      periodEnd: "2026-06-30"
    }));

    const results = await axe(container);
    expect(results.violations).toHaveLength(0);
  });

  it("commits valid rows after confirmation and matches the repaired statement without leaving the form", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    const partial = {
      ...preview,
      status: "NeedsAttention",
      recordCount: 197,
      issues: [{ code: "ROW_INVALID_DATE", severity: "Error", rowNumber: 3, field: "date", message: "Invalid date" }],
      quarantinedRows: [3, 107, 201],
      quarantineToken: "bound-review"
    } satisfies StatementImportPreview;
    services.previewImport = vi.fn(async (request) => request.mappingProfileId
      ? { ...preview, recordCount: 200, reviewId: "repaired" }
      : request.retryReviewId ? { ...partial, quarantineToken: null } : partial);
    services.commitImport = vi.fn(async (request) => request.retryReviewId
      ? { ...commitResult, recordCount: 200, retryReviewId: request.retryReviewId }
      : { ...commitResult, runId: "", recordCount: 197, quarantinedRows: partial.quarantinedRows,
        status: "Quarantined", reviewId: preview.reviewId });
    renderWithRouter(<StatementImportPanel services={services} />);
    await user.selectOptions(screen.getByLabelText("Fund account"), await screen.findByRole("option", { name: "A-100 · Interactive Brokers" }));
    expect(screen.getByLabelText("Source institution")).toHaveValue("Interactive Brokers");
    await user.type(screen.getByLabelText("External account"), "U-100");
    await user.type(screen.getByLabelText("Period start"), "2026-06-01");
    await user.type(screen.getByLabelText("Period end"), "2026-06-30");
    await user.upload(screen.getByLabelText<HTMLInputElement>("Statement file", { selector: "input" }),
      new File(["Symbol\nAAPL"], "statement.csv", { type: "text/csv" }));
    const commit = await screen.findByRole("button", { name: "Commit valid rows" });
    expect(commit).toBeDisabled();
    await user.click(screen.getByRole("checkbox", { name: /Quarantine 3 failed rows/ }));
    await user.click(commit);
    expect(await screen.findByText(/197 rows accepted/)).toBeInTheDocument();
    expect(screen.queryByText("Trusted close workflow ready")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Review statement report" })).not.toBeInTheDocument();
    expect(services.commitImport).toHaveBeenCalledWith(expect.objectContaining({ quarantineToken: "bound-review", reviewId: preview.reviewId }));
    await user.selectOptions(screen.getByLabelText("Mapping profile"), "builtin-generic");
    const retry = screen.getByRole("button", { name: "Retry quarantined rows and run matching" });
    await waitFor(() => expect(retry).toBeEnabled());
    expect(services.previewImport).toHaveBeenLastCalledWith(expect.objectContaining({ retryReviewId: preview.reviewId }));
    await user.click(retry);
    expect(services.commitImport).toHaveBeenLastCalledWith(expect.objectContaining({ reviewId: "repaired", retryReviewId: preview.reviewId }));
    vi.mocked(reconcileStatementRun).mockResolvedValue({ matchingPreview: { matchCount: 195, breakCount: 5, agreesWithRetainedRun: false } });
    await user.click(await screen.findByRole("button", { name: "Re-run matching" }));
    expect(reconcileStatementRun).toHaveBeenCalledWith("stmt-run-77");
    expect(await screen.findByText(/195 matches and 5 breaks.*differ from the retained run/)).toBeInTheDocument();
  });

  it("uses the original quarantine receipt for both preview and commit after opening a fresh form", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    renderWithRouter(<StatementImportPanel services={services} />);
    await user.click(screen.getByText("Resume a saved quarantine"));
    const receipt = "sir-" + "a".repeat(64);
    await user.type(screen.getByLabelText("Quarantine review ID"), receipt);
    await user.selectOptions(screen.getByLabelText("Fund account"), "FUND-A");
    await user.type(screen.getByLabelText("External account"), "U-100");
    await user.type(screen.getByLabelText("Period start"), "2026-06-01");
    await user.type(screen.getByLabelText("Period end"), "2026-06-30");
    await user.upload(screen.getByLabelText<HTMLInputElement>("Statement file", { selector: "input" }),
      new File(["Symbol\nAAPL"], "statement.csv", { type: "text/csv" }));
    const retry = screen.getByRole("button", { name: "Retry quarantined rows and run matching" });
    await waitFor(() => expect(retry).toBeEnabled());
    expect(services.previewImport).toHaveBeenLastCalledWith(expect.objectContaining({ retryReviewId: receipt }));
    await user.click(retry);
    expect(services.commitImport).toHaveBeenCalledWith(expect.objectContaining({
      retryReviewId: receipt, reviewId: preview.reviewId, quarantineToken: undefined
    }));
    expect(await screen.findByText("Statement import committed")).toBeInTheDocument();
    expect(screen.getByLabelText("Quarantine review ID")).toHaveValue("");
  });

  it.each([true, false])("links committed statement imports to evidence and review (complete close handoff: %s)", async (complete) => {
    const user = userEvent.setup();
    const services = makeServices();
    const handoff = {
      fundAccountId: "bc687dcc-ef22-484b-8947-6d5be877ee28",
      entityId: "2b9f5320-c7cd-4571-aa1e-1443b125914c",
      workflowVersion: 12
    };
    if (complete) services.commitImport = vi.fn(async () => ({ ...commitResult, closeHandoff: handoff }));
    const { container } = renderWithRouter(<StatementImportPanel services={services} />, {
      initialEntries: ["/accounting/statement-import"]
    });

    await waitFor(() => expect(screen.getByLabelText("Connector")).toBeEnabled());
    await user.type(screen.getByLabelText("Source institution"), "Interactive Brokers");
    await user.selectOptions(screen.getByLabelText("Fund account"), "FUND-A");
    await user.type(screen.getByLabelText("External account"), "U-100");
    await user.type(screen.getByLabelText("Period start"), "2026-06-01");
    await user.type(screen.getByLabelText("Period end"), "2026-06-30");
    const fileInput = screen.getByLabelText<HTMLInputElement>("Statement file", { selector: "input" });
    await user.upload(fileInput, new File(["Symbol\nAAPL"], "statement.csv", { type: "text/csv" }));
    await waitFor(() => expect(screen.getByRole("heading", { name: "Preview: statement.csv" })).toBeInTheDocument());

    await user.click(screen.getByRole("button", { name: "Commit statement import" }));

    await waitFor(() => expect(screen.getByText("Statement import committed")).toBeInTheDocument());
    expect(screen.getByRole("button", { name: "Review statement report" })).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByText("ev-1234567890abcdef12345678")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /Open Evidence Vault/ })).toHaveAttribute(
      "href",
      "/accounting/evidence?subjectKind=statement-run&subjectId=stmt-run-77&documentClassification=Statement"
    );
    expect(screen.getByRole("link", { name: /Open reconciliation queue/ })).toHaveAttribute(
      "href",
      "/accounting/reconciliation/match?runId=stmt-run-77"
    );
    expect(screen.getByLabelText("Trusted close next step")).toHaveTextContent("Trusted close workflow ready");
    expect(screen.getByLabelText("Trusted close scope")).toHaveTextContent("fund-profile-alpha");
    expect(screen.getByLabelText("Trusted close scope")).toHaveTextContent("5dca0d66-b576-44d9-a24a-9f2651bf163c");
    expect(screen.getByLabelText("Trusted close scope")).toHaveTextContent("44a5b4ac-7068-4775-8978-d76138a9428e");
    expect(screen.getByLabelText("Trusted close scope")).toHaveTextContent("2026-06-30");
    const link = screen.getByRole("link", { name: /Continue trusted close for accounting period/ });
    const target = new URL(link.getAttribute("href")!, "https://meridian.test");
    expect(target.pathname).toBe(complete ? "/accounting/close" : "/accounting/operations-continuity");
    expect(Object.fromEntries(target.searchParams)).toEqual({
      workflowId: commitResult.operationsWorkflowId,
      ledgerBookId: commitResult.accountingScope!.ledgerBookId,
      periodId: commitResult.accountingScope!.accountingPeriodId,
      ...(complete ? { ...handoff, workflowVersion: "12", fundProfileId: "fund-profile-alpha", asOfDate: "2026-06-30", recordScope: "1" } : {})
    });
    expect(screen.getByLabelText("Statement import reconciliation cases")).toHaveTextContent("case:break-cash-1");
    expect(screen.getByLabelText("Statement import reconciliation cases")).toHaveTextContent("Cash break case");
    expect(screen.getByLabelText("Statement import reconciliation cases")).toHaveTextContent("High");
    expect(screen.getByLabelText("Statement import reconciliation cases")).toHaveTextContent("Cash statement break from imported file.");
    expect(screen.getByLabelText("Statement import reconciliation cases")).toHaveTextContent("Assign the case and attach cash support.");
    expect(screen.getByRole("link", { name: /case:break-cash-1/ })).toHaveAttribute(
      "href",
      "/accounting/reconciliation/match?runId=stmt-run-77&caseId=case%3Abreak-cash-1&breakId=break-cash-1"
    );

    const results = await axe(container);
    expect(results.violations).toHaveLength(0);
  });

  it("does not offer a trusted-close link when the commit lacks authoritative scope", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    services.commitImport = vi.fn(async () => ({
      ...commitResult,
      operationsWorkflowId: null,
      accountingScope: null
    }));
    renderWithRouter(<StatementImportPanel services={services} />, {
      initialEntries: ["/accounting/statement-import"]
    });

    await waitFor(() => expect(screen.getByLabelText("Connector")).toBeEnabled());
    await user.type(screen.getByLabelText("Source institution"), "Interactive Brokers");
    await user.selectOptions(screen.getByLabelText("Fund account"), "FUND-A");
    await user.type(screen.getByLabelText("External account"), "U-100");
    await user.type(screen.getByLabelText("Period start"), "2026-06-01");
    await user.type(screen.getByLabelText("Period end"), "2026-06-30");
    await user.upload(
      screen.getByLabelText<HTMLInputElement>("Statement file", { selector: "input" }),
      new File(["Symbol\nAAPL"], "statement.csv", { type: "text/csv" })
    );
    await waitFor(() => expect(screen.getByRole("heading", { name: "Preview: statement.csv" })).toBeInTheDocument());

    await user.click(screen.getByRole("button", { name: "Commit statement import" }));

    expect(await screen.findByText("Trusted close workflow unavailable")).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /Continue trusted close/ })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Review statement report" })).not.toBeInTheDocument();
  });

  it("opens the scheduled-fetch operator path from the Import statement route", async () => {
    const user = userEvent.setup();
    const services = makeServices();
    services.getConnectors = vi.fn(async () => [...connectors, remoteConnector]);
    renderWithRouter(
      <StatementImportPanel services={services} fetchServices={makeFetchServices()} />,
      { initialEntries: ["/accounting/statement-import"] }
    );

    await waitFor(() => expect(screen.getByRole("tab", { name: "Scheduled fetch" })).toBeEnabled());
    await user.click(screen.getByRole("tab", { name: "Scheduled fetch" }));

    await waitFor(() => expect(screen.getByRole("heading", { name: "Remote statement preview and schedule" })).toBeInTheDocument());
    expect(screen.getByRole("table", { name: "Statement fetch schedules" })).toHaveTextContent("alpaca-daily");
  });
});


function ImportLocationProbe() {
  const location = useLocation();
  return <output aria-label="Import URL">{location.search}{location.hash}</output>;
}

it("shares source mode while preserving scope and the current anchor", async () => {
  const user = userEvent.setup();
  renderWithRouter(<><StatementImportPanel services={makeServices()} fetchServices={makeFetchServices()} /><ImportLocationProbe /></>, {
    initialEntries: ["/accounting/statement-import?fundAccountId=FUND-A#review"]
  });
  await user.click(screen.getByRole("tab", { name: "Scheduled fetch" }));
  expect(screen.getByLabelText("Import URL")).toHaveTextContent("fundAccountId=FUND-A&sourceMode=scheduled#review");
  await user.click(screen.getByRole("tab", { name: "File upload" }));
  expect(screen.getByLabelText("Import URL")).toHaveTextContent("?fundAccountId=FUND-A#review");
});
