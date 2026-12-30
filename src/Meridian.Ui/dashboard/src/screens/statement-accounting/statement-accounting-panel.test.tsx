import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api/statement-accounting.api";
import { StatementAccountingPanel } from "./statement-accounting-panel";
import { statementPath } from "./statement-commands";

vi.mock("@/lib/api/statement-accounting.api", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/api/statement-accounting.api")>(),
  getStatementAccounting: vi.fn(), simulateStatementAccounting: vi.fn(), executeStatementAccounting: vi.fn()
}));
vi.mock("@/lib/operating-scope/use-scope-structure", () => ({ useScopeStructure: () => ({ structure: { accounts: [] } }) }));
const scope = {
  fundProfileId: "fund", ledgerBookId: "book", entityId: "entity", periodId: "period", fundAccountId: "account"
};
const event = { economicId: "interest-1", revisionId: "v1", fingerprint: "server-fingerprint" };
const exact = "100000000000001.001";
const transaction: api.StatementRow = {
  event, institution: "Example Bank", runId: "run", amount: exact, currency: "KWD", transactionType: "INTEREST",
  date: "2026-03-15", symbol: "", status: "Classified", treatment: "CashInterest", description: "Interest credit",
  externalTransactionId: "B-123", explanation: "Verified interest"
};
const workspace: api.StatementWorkspace = {
  scope, period: "March", currency: "KWD", open: true, version: 4, policyId: "primary", policyVersion: "2", actor: "Alice",
  canManage: true, canApprove: true, includesLegacy: false, unenrolledFiles: 2, coverageIssues: [], audit: [], rules: [], rows: [transaction]
};
const simulation: api.AccountingSimulation = {
  version: 4, currency: "KWD", scanned: 1, matches: 1, proposable: 1, changed: 0, conflicts: 0, debits: exact, credits: exact,
  rows: [{ economicId: "interest-1", priorStatus: "Classified", status: "Classified", treatment: "CashInterest", changed: false,
    explanation: "Verified interest", lines: [{ accountPath: "Assets:Cash", debit: exact, credit: "0" }] }]
};
const get = vi.mocked(api.getStatementAccounting);
const post = vi.mocked(api.executeStatementAccounting);
const simulate = vi.mocked(api.simulateStatementAccounting);
const path = statementPath(scope) + "&closeReturn=1&workflowId=workflow&workflowVersion=7&workflowPeriodId=2026-Q1&recordScope=1&asOfDate=2026-03-31";
function panel(url = path) {
  return <MemoryRouter initialEntries={[url]}><StatementAccountingPanel key={url} search={url.split("?")[1] || ""} defaults={{}} /></MemoryRouter>;
}
function evidence() {
  fireEvent.change(screen.getByLabelText("Decision rationale"), { target: { value: "Reviewed interest" } });
  fireEvent.change(screen.getByLabelText("Supporting evidence ID"), { target: { value: "stmt-123" } });
}

describe("statement accounting journal workbench", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    get.mockResolvedValue(workspace);
    simulate.mockResolvedValue(simulation);
    post.mockImplementation(async command => ({ commandId: command.commandId, version: 5, replayed: false,
      outcomes: [{ economicId: "interest-1", journalEntryId: "draft-1", status: "Draft", message: "Prepared only" }] }));
  });

  it("keeps posted fill links scoped and distinguishes broker zero, absent fees and exact basis", async () => {
    get.mockResolvedValue({ ...workspace, currency: "USD", rows: [{ ...transaction, symbol: "XYZ", status: "Posted",
      amount: exact, currency: "USD", transactionType: "sell", treatment: null, explanation: "Reconciled to two fills",
      trade: { sale: true, fromOrder: true, selfAttested: false, quantity: "-5", unitPrice: "20", fees: null,
        netCash: exact, reportedNetGain: "0", netGain: "0",
        basis: exact, reliefMethod: "Fifo", policyRevision: "v2", journalIds: ["first", "second"], batchIds: ["batch-a", "batch-b"],
        lots: [{ recordId: "lot-1", lotId: "broker-lot", acquired: "2026-01-01", quantity: "5", basis: exact }] }
    }] });
    render(panel());
    expect(await screen.findByRole("region", { name: "Posted tax lots" })).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Lot quantities and basis" })).toHaveTextContent(exact + " USD");
    expect(screen.getAllByText("0 USD")).toHaveLength(2);
    expect(screen.getByText("FIFO · v2")).toBeInTheDocument();
    expect(screen.getByText("Signed shares")).toBeInTheDocument();
    expect(screen.queryByRole("checkbox", { name: "Select B-123" })).toBeNull();
    expect(screen.queryByLabelText("Reviewed treatment")).toBeNull();
    const second = new URL(screen.getByRole("link", { name: "Posted journal 2" }).getAttribute("href")!, "https://example.test");
    expect(second.searchParams.get("periodId")).toBe(scope.periodId);
    expect(second.searchParams.get("ledgerBookId")).toBe(scope.ledgerBookId);
    expect(second.searchParams.get("fundAccountId")).toBe(scope.fundAccountId);
    expect(second.searchParams.get("journalEntryId")).toBe("second");
    expect(second.searchParams.get("closeReturn")).toBe("1");
    expect(post).not.toHaveBeenCalled();
  });

  it("holds disputed trades with unresolved receipts out of the cash and exclusion workflows", async () => {
    get.mockResolvedValue({ ...workspace, rows: [{ ...transaction, status: "CorrectionRequired", isTrade: true,
      canExclude: false, transactionType: "sell", treatment: null, explanation: "The reported sale gain differs." }] });
    render(panel());
    expect(await screen.findByText("The reported sale gain differs.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Request exclusion" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Record treatment" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Reject classification" })).toBeNull();
    expect(post).not.toHaveBeenCalled();
  });

  it("links broker evidence without implying a second lot book", async () => {
    get.mockResolvedValue({ ...workspace, currency: "USD", rows: [{ ...transaction, currency: "USD", amount: "-325",
      symbol: "XYZ", transactionType: "buy", treatment: null, status: "Posted",
      trade: { sale: false, fromOrder: true, selfAttested: false, netCash: "-326", quantity: "5", unitPrice: "65",
        fees: "1", basis: "325", journalIds: ["fill", "fee"], batchIds: [], lots: [] }
    }] });
    render(panel());
    expect(await screen.findByRole("region", { name: "Broker lot evidence" })).toHaveTextContent("The broker maintains the lots");
    expect(screen.queryByRole("table", { name: "Lot quantities and basis" })).toBeNull();
    expect(screen.getByRole("link", { name: "Posted journal 2" })).toHaveAttribute("href", expect.stringContaining("journalEntryId=fee"));
  });

  it("identifies self-attestation and shows purchase costs without offering another posting", async () => {
    get.mockResolvedValue({ ...workspace, currency: "USD", rows: [{ ...transaction, currency: "USD", amount: "-100",
      symbol: "XYZ", transactionType: "buy", treatment: null, status: "Posted",
      trade: { sale: false, fromOrder: false, selfAttested: true, netCash: "-101", quantity: "1", unitPrice: "100",
        fees: "1", basis: "101", journalIds: ["posted"], batchIds: ["batch"],
        lots: [{ recordId: "record", lotId: "lot-1", acquired: "2026-01-02", quantity: "1", basis: "101" }] }
    }] });
    render(panel());
    expect(await screen.findByText("Statement trade · Self-attested")).toBeInTheDocument();
    expect(screen.getByText("-101 USD")).toBeInTheDocument();
    expect(screen.queryByText("Net gain or loss")).toBeNull();
    expect(screen.queryByRole("button", { name: "Request exclusion" })).toBeNull();
    expect(screen.queryByLabelText("Reviewed treatment")).toBeNull();
    expect(screen.queryByRole("checkbox", { name: "Select B-123" })).toBeNull();
    expect(post).not.toHaveBeenCalled();
  });

  it("routes exact evidence through preview and draft intake, preserving the return to Close", async () => {
    render(panel());
    expect(await screen.findByText(exact + " KWD")).toBeInTheDocument();
    expect(get).toHaveBeenCalledWith(scope, expect.any(AbortSignal));
    expect(screen.getByText(/2 other retained imports are outside/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("checkbox", { name: "Select B-123" }));
    evidence();
    const prepare = screen.getByRole("button", { name: "Prepare eligible drafts" });
    expect(prepare).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Preview selected (1)" }));
    expect(await screen.findByText(/Assets:Cash/)).toBeInTheDocument();
    expect(post).not.toHaveBeenCalled();
    expect(simulate).toHaveBeenCalledWith(scope, { events: [event] }, expect.any(AbortSignal));
    fireEvent.click(prepare);
    const link = await screen.findByRole("link", { name: "Open workbench" });
    const href = new URL(link.getAttribute("href")!, "https://example.test");
    expect(href.pathname).toBe("/accounting/journal-entries/detail");
    expect(href.searchParams.get("journalEntryId")).toBe("draft-1");
    expect(href.searchParams.has("periodId")).toBe(false);
    expect(href.searchParams.get("closePeriodId")).toBe(scope.periodId);
    expect(href.searchParams.get("workflowPeriodId")).toBe("2026-Q1");
    expect(href.searchParams.get("workflowVersion")).toBe("7");
    expect(href.searchParams.get("closeReturn")).toBe("1");
    expect(post).toHaveBeenCalledOnce();
    expect(post.mock.calls[0][0]).toEqual({ action: "Prepare", scope, commandId: expect.any(String),
      expectedVersion: 4, evidenceId: "stmt-123", rationale: "Reviewed interest", events: [event] });
    await waitFor(() => expect(get).toHaveBeenCalledTimes(2));
  });

  it("keeps the journal editor independent until the panel opens and withholds mutations in read-only sessions", async () => {
    get.mockResolvedValue({ ...workspace, canManage: false, canApprove: false });
    render(panel(path.replace("classification=1", "classification=0")));
    expect(get).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Review statement activity" }));
    expect(await screen.findByText(/Read-only access/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Record treatment" })).not.toBeInTheDocument();
    expect(screen.queryByLabelText("Supporting evidence ID")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Rules" }));
    expect(screen.queryByRole("button", { name: "Save draft rule" })).not.toBeInTheDocument();
  });

  it("reuses the exact command after losing its receipt and prevents self-approval", async () => {
    get.mockResolvedValue({ ...workspace, rows: [{ ...transaction, status: "ExclusionPending", reviewer: "alice" }] });
    post.mockRejectedValueOnce(new Error("Response lost"));
    render(panel());
    await screen.findByText(exact + " KWD");
    evidence();
    expect(screen.getByRole("button", { name: "Approve exclusion" })).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Reject classification" }));
    await screen.findByText("Response lost");
    expect(screen.getByRole("button", { name: "Record treatment" })).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Retry same command" }));
    await screen.findByText(/Command processed/);
    expect(post.mock.calls[1][0]).toEqual(post.mock.calls[0][0]);
  });

  it("resolves a match from another import as a named copy or as separate activity", async () => {
    const held: api.StatementRow = { ...transaction, status: "PossibleDuplicate", duplicateCount: 1, duplicateFingerprint: "reviewed-set",
      duplicates: [{ economicId: "interest-2", institution: "Bank feed", runId: "file", externalTransactionId: "FEED-9",
        date: "2026-03-15", status: "PossibleDuplicate" }] };
    get.mockResolvedValue({ ...workspace, rows: [held] });
    render(panel());
    await screen.findByText(/FEED-9/);
    expect(screen.queryByRole("checkbox", { name: "Select B-123" })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Both occurred" })).toBeDisabled();
    evidence();
    fireEvent.click(screen.getByRole("button", { name: "Exclude this activity as a copy of FEED-9" }));
    await waitFor(() => expect(post).toHaveBeenCalledOnce());
    expect(post.mock.calls[0][0]).toMatchObject({ action: "RequestExclusion", events: [event], counterpartyEconomicId: "interest-2" });
    await screen.findByText(/FEED-9/);
    evidence();
    fireEvent.click(screen.getByRole("button", { name: "Both occurred" }));
    await waitFor(() => expect(post).toHaveBeenCalledTimes(2));
    expect(post.mock.calls[1][0]).toMatchObject({ action: "ConfirmSeparate", events: [event], duplicateFingerprint: "reviewed-set" });
  });

  it("ignores an obsolete account read and preserves a current failure as unavailable", async () => {
    let finish: (data: api.StatementWorkspace) => void = () => undefined;
    get.mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }));
    get.mockRejectedValueOnce(new Error("Account unavailable"));
    const view = render(panel());
    const signal = get.mock.calls[0][1];
    view.rerender(panel(statementPath({ ...scope, fundAccountId: "other" })));
    await screen.findByText("Account unavailable");
    await act(async () => finish(workspace));
    expect(signal.aborted).toBe(true);
    expect(screen.queryByText(exact + " KWD")).not.toBeInTheDocument();
    expect(screen.queryByText(/No accepted activity/)).not.toBeInTheDocument();
  });

  it("invalidates historical replay after an edit before saving a candidate", async () => {
    render(panel());
    await screen.findByText(exact + " KWD");
    fireEvent.click(screen.getByRole("button", { name: "Rules" }));
    evidence();
    for (const [field, value] of [["Institution", "Example Bank"], ["Source type", "interest"],
      ["Description", "Interest credit"], ["Effective from", "2026-03-01"]]) {
      fireEvent.change(screen.getByLabelText(field), { target: { value } });
    }
    fireEvent.click(screen.getByRole("button", { name: "Simulate rule" }));
    await screen.findByText(/Assets:Cash/);
    expect(screen.getByRole("button", { name: "Save draft rule" })).toBeEnabled();
    fireEvent.change(screen.getByLabelText("Description"), { target: { value: "Different" } });
    expect(screen.queryByText(/Assets:Cash/)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Save draft rule" })).toBeDisabled();
    expect(post).not.toHaveBeenCalled();
  });
});
