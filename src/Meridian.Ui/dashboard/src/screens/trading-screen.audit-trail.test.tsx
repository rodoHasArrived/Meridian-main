import { act, screen, waitFor, within } from "@testing-library/react";
import { renderWithRouter as render, TestMemoryRouter } from "@/test/render";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as executionAuditApi from "@/lib/api/execution-audit.api";
import { exportTableQuery } from "@/lib/table-workbench";
import { ExecutionAuditTrailPanel } from "@/screens/trading-screen.audit-trail";
import type { AuditTrailExplorerResult } from "@/types/execution-audit.types";

vi.mock("@/lib/api/execution-audit.api", () => ({
  searchExecutionAuditTrail: vi.fn()
}));
vi.mock("@/lib/table-workbench", async () => ({
  ...await vi.importActual<typeof import("@/lib/table-workbench")>("@/lib/table-workbench"),
  exportTableQuery: vi.fn().mockResolvedValue(undefined)
}));

const searchExecutionAuditTrail = vi.mocked(executionAuditApi.searchExecutionAuditTrail);

const result: AuditTrailExplorerResult = {
  asOf: "2026-05-29T14:05:00Z",
  totalMatched: 2,
  returned: 2,
  entries: [
    {
      auditId: "audit-1",
      occurredAt: "2026-05-29T14:03:11Z",
      objectKind: "Order",
      objectId: "ord-991",
      category: "Execution",
      action: "Submit",
      outcome: "Accepted",
      actor: "trader@example.com",
      runId: "run-7",
      symbol: "SPY",
      correlationId: "corr-42",
      evidenceRoute: null,
      actionLedgerSource: "execution",
      actionLedgerSequence: 118,
      previousActionHash: "aaa",
      currentActionHash: "bbb",
      actionLedgerStatus: "Verified"
    },
    {
      auditId: "audit-2",
      occurredAt: "2026-05-29T14:04:02Z",
      objectKind: "ExecutionControl",
      objectId: "circuit-breaker",
      category: "Control",
      action: "Trip",
      outcome: "Rejected",
      actor: null,
      message: "Circuit breaker tripped",
      evidenceRoute: null,
      currentActionHash: null,
      actionLedgerStatus: null,
      actionLedgerSequence: null
    }
  ]
};

afterEach(() => {
  vi.resetAllMocks();
  vi.unstubAllGlobals();
});

describe("ExecutionAuditTrailPanel", () => {
  it("loads the audit trail and renders actor, outcome, and ledger position", async () => {
    searchExecutionAuditTrail.mockResolvedValue(result);
    render(<ExecutionAuditTrailPanel />);

    const table = await screen.findByLabelText("Execution audit trail entries");
    await waitFor(() => expect(within(table).getByText("Order ord-991")).toBeInTheDocument());
    expect(within(table).getByText("Verified #118")).toBeInTheDocument();
    // An entry with no hash is reported as unchained, and an unattributed action as System.
    expect(within(table).getByText("Unchained")).toBeInTheDocument();
    expect(within(table).getByText("System")).toBeInTheDocument();
    expect(screen.getByText("Related execution events", { selector: "summary" })).toBeInTheDocument();
    expect(screen.queryByText(/Returned-event lane view/)).not.toBeInTheDocument();
    expect(searchExecutionAuditTrail).toHaveBeenCalledWith({ searchText: undefined, limit: 50 }, { signal: expect.any(AbortSignal) });
  });

  it("opens the decision behind an order row of a run below the table", async () => {
    searchExecutionAuditTrail.mockResolvedValue({
      ...result,
      entries: [{ ...result.entries[0]!, orderId: "mlt-run-7-order1" }, result.entries[1]!]
    });
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({
      runId: "run-7", mode: "Paper", traceRetained: true, totalDecisions: 0, offset: 0, limit: 25, decisions: [],
      truncated: false, truncationNote: null, unreadableLines: 0, coverageNote: "Retained evidence only."
    }), { status: 200, headers: { "Content-Type": "application/json" } }));
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup();
    render(<ExecutionAuditTrailPanel />);

    const table = await screen.findByLabelText("Execution audit trail entries");
    const link = await within(table).findByRole("button", { name: "Show decision behind order mlt-run-7-order1 in run run-7" });
    expect(within(table).getAllByRole("button", { name: /decision behind order/ })).toHaveLength(1);
    await user.click(link);

    expect(await screen.findByRole("heading", { name: "Decision behind order mlt-run-7-order1" })).toBeInTheDocument();
    expect(fetchMock.mock.calls.map((call) => String(call[0])))
      .toContainEqual(expect.stringContaining("/api/workstation/runs/run-7/decision-timeline?clientOrderId=mlt-run-7-order1"));
    await user.click(within(table).getByRole("button", { name: "Hide decision behind order mlt-run-7-order1 in run run-7" }));
    expect(screen.queryByRole("heading", { name: "Decision behind order mlt-run-7-order1" })).not.toBeInTheDocument();
  });

  it("closes the decision panel when a new search no longer lists its order, and from inside the panel", async () => {
    const withOrder = {
      ...result,
      entries: [{ ...result.entries[0]!, orderId: "mlt-run-7-order1" }, result.entries[1]!]
    };
    searchExecutionAuditTrail.mockResolvedValue(withOrder);
    vi.stubGlobal("fetch", vi.fn().mockImplementation(() => Promise.resolve(new Response(JSON.stringify({
      runId: "run-7", mode: "Paper", traceRetained: true, totalDecisions: 0, offset: 0, limit: 25, decisions: [],
      truncated: false, truncationNote: null, unreadableLines: 0, coverageNote: "Retained evidence only."
    }), { status: 200, headers: { "Content-Type": "application/json" } }))));
    const user = userEvent.setup();
    render(<ExecutionAuditTrailPanel />);

    const table = await screen.findByLabelText("Execution audit trail entries");
    await user.click(await within(table).findByRole("button", { name: "Show decision behind order mlt-run-7-order1 in run run-7" }));
    expect(await screen.findByRole("heading", { name: "Decision behind order mlt-run-7-order1" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Close decision behind order mlt-run-7-order1" }));
    expect(screen.queryByRole("heading", { name: "Decision behind order mlt-run-7-order1" })).not.toBeInTheDocument();

    await user.click(within(table).getByRole("button", { name: "Show decision behind order mlt-run-7-order1 in run run-7" }));
    expect(await screen.findByRole("heading", { name: "Decision behind order mlt-run-7-order1" })).toBeInTheDocument();
    searchExecutionAuditTrail.mockResolvedValue({ ...result, entries: [result.entries[1]!] });
    await user.type(screen.getByLabelText("Audit trail search text"), "MSFT");
    await user.click(screen.getByRole("button", { name: "Search" }));

    await waitFor(() => expect(searchExecutionAuditTrail).toHaveBeenLastCalledWith(
      { searchText: "MSFT", limit: 50 }, { signal: expect.any(AbortSignal) }));
    await waitFor(() =>
      expect(screen.queryByRole("heading", { name: "Decision behind order mlt-run-7-order1" })).not.toBeInTheDocument());
    expect(screen.queryByRole("button", { name: /Close decision behind order/ })).not.toBeInTheDocument();
  });

  it("re-queries the server with the submitted filter", async () => {
    searchExecutionAuditTrail.mockResolvedValue(result);
    const user = userEvent.setup();
    render(<ExecutionAuditTrailPanel />);

    await screen.findByLabelText("Execution audit trail entries");
    await user.type(screen.getByLabelText("Audit trail search text"), "SPY");
    await user.click(screen.getByRole("button", { name: "Search" }));

    await waitFor(() => expect(searchExecutionAuditTrail).toHaveBeenLastCalledWith({ searchText: "SPY", limit: 50 }, { signal: expect.any(AbortSignal) }));
  });

  it("warns that results are truncated instead of presenting a partial trail as complete", async () => {
    searchExecutionAuditTrail.mockResolvedValue({ ...result, totalMatched: 412, returned: 2 });
    render(<ExecutionAuditTrailPanel />);

    expect(await screen.findByText(/2 most recent of 412 matches/)).toBeInTheDocument();
  });

  it("surfaces a failed read rather than rendering an empty trail", async () => {
    searchExecutionAuditTrail.mockRejectedValue(new Error("audit service unavailable"));
    render(<ExecutionAuditTrailPanel />);

    expect(await screen.findByText("audit service unavailable")).toBeInTheDocument();
    expect(screen.getByText("Audit trail has not loaded.")).toBeInTheDocument();
  });

  it("exports all authorized matches using the submitted query, selected columns and lifetime signal", async () => {
    searchExecutionAuditTrail.mockResolvedValue({ ...result, totalMatched: 412, returned: 2 });
    vi.mocked(exportTableQuery).mockResolvedValue(undefined);
    const user = userEvent.setup();
    const view = render(<ExecutionAuditTrailPanel />);
    await screen.findByText(/2 most recent of 412 matches/);
    const exportButton = screen.getByRole("button", { name: "Export CSV" });
    expect(exportButton).toBeEnabled();
    await user.type(screen.getByLabelText("Audit trail search text"), "SPY");
    await user.click(exportButton);
    expect(exportTableQuery).toHaveBeenLastCalledWith("trading-execution-audit", ["column-1", "column-2", "column-3", "column-4", "column-5", "column-6", "column-7"], "", undefined, undefined, expect.any(AbortSignal));
    await user.click(screen.getByRole("button", { name: "Search" }));
    await waitFor(() => expect(searchExecutionAuditTrail).toHaveBeenLastCalledWith({ searchText: "SPY", limit: 50 }, { signal: expect.any(AbortSignal) }));
    await waitFor(() => expect(exportButton).toBeEnabled());
    await user.click(screen.getByText("Columns", { selector: "summary" }));
    await user.click(screen.getByRole("checkbox", { name: "Outcome" }));
    await user.click(exportButton);
    expect(exportTableQuery).toHaveBeenLastCalledWith("trading-execution-audit", ["column-1", "column-2", "column-3", "column-5", "column-6", "column-7"], "SPY", undefined, undefined, expect.any(AbortSignal));
    const signal = vi.mocked(exportTableQuery).mock.calls.at(-1)![5];
    expect(signal?.aborted).toBe(false);
    view.unmount();
    expect(signal?.aborted).toBe(true);
  });

  it("ignores an older response after a refresh so the selected trace uses the latest result", async () => {
    let finishOlder!: (value: AuditTrailExplorerResult) => void;
    searchExecutionAuditTrail.mockImplementationOnce(() => new Promise((resolve) => { finishOlder = resolve; }));
    searchExecutionAuditTrail.mockResolvedValueOnce({ ...result, entries: [{ ...result.entries[0], objectId: "new-order" }], returned: 1, totalMatched: 1 });
    const view = render(<GlobalRefreshProvider sequence={0}><ExecutionAuditTrailPanel /></GlobalRefreshProvider>);
    view.rerender(<TestMemoryRouter><GlobalRefreshProvider sequence={1}><ExecutionAuditTrailPanel /></GlobalRefreshProvider></TestMemoryRouter>);
    const table = screen.getByRole("table", { name: "Execution audit trail entries" });
    await waitFor(() => expect(within(table).getByText("Order new-order")).toBeInTheDocument());
    await act(async () => { finishOlder(result); });
    await waitFor(() => expect(searchExecutionAuditTrail.mock.calls[0][1]?.signal?.aborted).toBe(true));
    expect(within(table).queryByText("Order ord-991")).not.toBeInTheDocument();
    expect(within(table).getByText("Order new-order")).toBeInTheDocument();
  });
});
