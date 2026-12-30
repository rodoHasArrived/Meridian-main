import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as casework from "@/lib/api";
import * as detail from "@/lib/api/statement-run-detail.api";
import type { ReconciliationBreakQueueItem } from "@/types";
import type { StatementManualMatchWorkspace, StatementMatchCandidate } from "@/types/statement-run-detail.types";
import { StatementManualMatch } from "./statement-manual-match";

vi.mock("@/lib/api/statement-run-detail.api", () => ({
  getStatementManualMatch: vi.fn(), recordStatementManualMatch: vi.fn(), reconcileStatementRun: vi.fn()
}));
vi.mock("@/lib/api", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/lib/api")>(),
  dryRunReconciliationBreakBulkAction: vi.fn(), executeReconciliationBreakBulkAction: vi.fn()
}));
const api = vi.mocked(detail);
const bulk = vi.mocked(casework);
afterEach(() => { vi.resetAllMocks(); localStorage.clear(); });

function candidate(breakId: string, amount: string, isStatement = false): StatementMatchCandidate {
  return { breakId, amount, currency: "USD", isStatement, recordId: breakId, reference: breakId, version: 2,
    quantity: "0", activity: "settlement", tradeDate: "2026-05-08" };
}

const workspace: StatementManualMatchWorkspace = {
  runId: "imp", fundAccountId: "fund", externalAccountId: "custody", canMatch: true, groups: [],
  candidates: [candidate("row", "120500.00", true), candidate("leg1", "120000"), candidate("leg2", "500.00")]
};

describe("StatementManualMatch", () => {
  it("shows the exact residual, submits only versioned cases and rationale, then shows lineage", async () => {
    api.getStatementManualMatch.mockResolvedValue(workspace);
    api.recordStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [], groups: [{
      matchGroupId: "match", actor: "Alice", reason: "Split", matchedAtUtc: "2026-05-08T00:00:00Z", members: workspace.candidates
    }] });
    const onSaved = vi.fn();
    render(<StatementManualMatch runId="imp" accountId="fund" onSaved={onSaved} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: /Statement row/ }));
    fireEvent.click(screen.getByRole("checkbox", { name: /Ledger leg1/ }));
    const totals = screen.getByLabelText("Selection totals");
    expect(within(totals).getByText("+500.00 USD")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Match" })).toBeDisabled();
    fireEvent.click(screen.getByRole("checkbox", { name: /Ledger leg2/ }));
    expect(within(totals).getByText("0.00 USD")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Match" }));
    expect(api.recordStatementManualMatch).not.toHaveBeenCalled();
    expect(screen.queryByRole("checkbox", { name: /Statement row/ })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Confirm 1 match" })).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Match rationale"), { target: { value: "Split" } });
    fireEvent.click(screen.getByRole("button", { name: "Confirm 1 match" }));
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce());
    expect(api.recordStatementManualMatch).toHaveBeenCalledWith("imp",
      ["row", "leg1", "leg2"].map(breakId => ({ breakId, version: 2 })), "Split");
    expect(screen.getByText(/Matched by Alice/)).toBeInTheDocument();
    expect(screen.getAllByText("Locked")).toHaveLength(3);
  });

  it("returns a staged group to the panes when it is removed", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [candidate("row", "20", true), candidate("leg", "20")] });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: /Statement row/ }));
    fireEvent.click(screen.getByRole("checkbox", { name: /Ledger leg/ }));
    fireEvent.click(screen.getByRole("button", { name: "Match" }));
    fireEvent.click(screen.getByRole("button", { name: "Remove staged match 1" }));
    expect(screen.getByRole("checkbox", { name: /Statement row/ })).not.toBeChecked();
    expect(screen.queryByRole("button", { name: /^Confirm/ })).not.toBeInTheDocument();
  });

  it("keeps unrecorded groups staged when a later match in the batch is refused", async () => {
    const candidates = [candidate("a", "20", true), candidate("a2", "20"), candidate("b", "30", true), candidate("b2", "30")];
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates });
    api.recordStatementManualMatch.mockResolvedValueOnce({ ...workspace, candidates: candidates.slice(2), groups: [{
      matchGroupId: "first", actor: "Alice", reason: "Net", matchedAtUtc: "2026-05-08T00:00:00Z", members: candidates.slice(0, 2)
    }] }).mockRejectedValueOnce(new Error("Case version conflict."));
    const onSaved = vi.fn();
    render(<StatementManualMatch runId="imp" onSaved={onSaved} />);
    await screen.findByRole("checkbox", { name: /Statement a / });
    for (const [left, right] of [["a", "a2"], ["b", "b2"]]) {
      fireEvent.click(screen.getByRole("checkbox", { name: `Statement ${left} ${left === "a" ? 20 : 30} USD` }));
      fireEvent.click(screen.getByRole("checkbox", { name: `Ledger ${right} ${left === "a" ? 20 : 30} USD` }));
      fireEvent.click(screen.getByRole("button", { name: "Match" }));
    }
    fireEvent.change(screen.getByLabelText("Match rationale"), { target: { value: "Net" } });
    fireEvent.click(screen.getByRole("button", { name: "Confirm 2 matches" }));
    expect(await screen.findByText("Case version conflict.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Confirm 1 match" })).toBeInTheDocument();
    expect(onSaved).toHaveBeenCalledOnce();
  });

  it("filters a pane, sorts exact amounts and hints likely counterparts within the date tolerance", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [
      { ...candidate("row", "20", true), symbol: "AAPL" },
      { ...candidate("near", "20"), symbol: "AAPL", tradeDate: "2026-05-09" },
      { ...candidate("other", "9"), symbol: "MSFT" }] });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: /Statement row/ }));
    const row = (name: RegExp) => screen.getByRole("checkbox", { name }).closest("tr");
    expect(row(/Ledger near/)).not.toHaveClass("statement-match-row--likely");
    fireEvent.click(screen.getByRole("tab", { name: "T+1" }));
    expect(row(/Ledger near/)).toHaveClass("statement-match-row--likely");
    expect(row(/Ledger other/)).not.toHaveClass("statement-match-row--likely");

    const ledger = within(screen.getByRole("region", { name: "Ledger records" }));
    fireEvent.click(ledger.getByRole("button", { name: /Amount/ }));
    expect(ledger.getAllByRole("checkbox", { name: /^Ledger/ }).map(box => box.getAttribute("aria-label")))
      .toEqual(["Ledger near 20 USD", "Ledger other 9 USD"]);
    fireEvent.change(ledger.getByRole("searchbox"), { target: { value: "msft" } });
    expect(ledger.getByText("1 / 2")).toBeInTheDocument();
    expect(ledger.queryByRole("checkbox", { name: /Ledger near/ })).not.toBeInTheDocument();
  });

  it("flags the selected case through the reviewed bulk casework path and keeps its owner", async () => {
    api.getStatementManualMatch.mockResolvedValue(workspace);
    const item = { breakId: "row", version: 2, lifecycleState: "Open", assignedTo: "Bea" } as ReconciliationBreakQueueItem;
    const result = { bulkActionId: "preview", results: [{ breakId: "row", succeeded: true, wouldSucceed: true, item }] };
    bulk.dryRunReconciliationBreakBulkAction.mockResolvedValue({ ...result, dryRun: true } as never);
    bulk.executeReconciliationBreakBulkAction.mockResolvedValue({ ...result, dryRun: false } as never);
    const onSaved = vi.fn();
    render(<StatementManualMatch runId="imp" operatorId="Alice" cases={[item]} onSaved={onSaved} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: /Statement row/ }));
    fireEvent.click(screen.getByRole("button", { name: "Flag break" }));
    fireEvent.change(screen.getByLabelText("Break reason"), { target: { value: "No ledger entry" } });
    fireEvent.click(screen.getByRole("button", { name: "Flag 1 case" }));
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce());
    const request = bulk.executeReconciliationBreakBulkAction.mock.calls[0]?.[0];
    expect(request).toMatchObject({ breakIds: ["row"], action: "TransitionStatus", status: "Investigating",
      reason: "No ledger entry", previewBulkActionId: "preview", dryRun: false });
    expect(request).not.toHaveProperty("assignee");
    expect(await screen.findByText("1 break flagged for investigation.")).toBeInTheDocument();
  });

  it("does not flag a case that changed after it was selected", async () => {
    api.getStatementManualMatch.mockResolvedValue(workspace);
    const item = { breakId: "row", version: 3, lifecycleState: "Open", assignedTo: null } as ReconciliationBreakQueueItem;
    bulk.dryRunReconciliationBreakBulkAction.mockResolvedValue({ bulkActionId: "preview", dryRun: true,
      results: [{ breakId: "row", succeeded: false, wouldSucceed: true, item }] } as never);
    render(<StatementManualMatch runId="imp" operatorId="Alice" cases={[item]} onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: /Statement row/ }));
    fireEvent.click(screen.getByRole("button", { name: "Flag break" }));
    fireEvent.change(screen.getByLabelText("Break reason"), { target: { value: "No ledger entry" } });
    fireEvent.click(screen.getByRole("button", { name: "Flag 1 case" }));
    expect(await screen.findByText(/A selected case changed/)).toBeInTheDocument();
    expect(bulk.dryRunReconciliationBreakBulkAction).toHaveBeenCalledWith(expect.objectContaining({ assignee: "Alice" }));
    expect(bulk.executeReconciliationBreakBulkAction).not.toHaveBeenCalled();
  });

  it("preserves linked cases, rejects mixed currency and previews a re-run separately", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace,
      candidates: [candidate("row", "20", true), { ...candidate("row", "20"), currency: "GBP" }] });
    api.reconcileStatementRun.mockResolvedValue({ matchingPreview: { matchCount: 1, breakCount: 2, agreesWithRetainedRun: false } });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: /Statement row/ }));
    expect(screen.getByRole("checkbox", { name: /Ledger row/ })).toBeChecked();
    expect(screen.getByText("Select a single currency and instrument.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Re-run matching" }));
    expect(await screen.findByText(/Existing cases are unchanged/)).toBeInTheDocument();
    expect(api.recordStatementManualMatch).not.toHaveBeenCalled();
  });

  it("matches one security the two sides name differently, by the label they were compared under", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [
      { ...candidate("row", "20", true), symbol: "037833100", comparedAs: "AAPL" }, { ...candidate("leg", "20"), symbol: "AAPL" }] });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: /Statement row/ }));
    fireEvent.click(screen.getByRole("checkbox", { name: /Ledger leg/ }));
    expect(screen.queryByText("Select a single currency and instrument.")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Match" })).toBeEnabled();
    expect(screen.getByText("037833100")).toBeInTheDocument();
  });

  it("retries a pending handoff with the original versions and rationale after reload", async () => {
    const group = { matchGroupId: "retained", actor: "Alice", matchedAtUtc: "2026-05-08T00:00:00Z",
      reason: "Retained rationale", members: workspace.candidates };
    const saved = { ...workspace, candidates: [], groups: [group] };
    api.getStatementManualMatch.mockResolvedValue({ ...saved, pendingGroupIds: ["retained"], retryableGroupIds: ["retained"] });
    api.recordStatementManualMatch.mockResolvedValue(saved);
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("button", { name: "Retry handoff" }));
    await waitFor(() => expect(screen.queryByText("Statement evidence handoff pending")).not.toBeInTheDocument());
    expect(api.recordStatementManualMatch).toHaveBeenCalledWith("imp",
      ["row", "leg1", "leg2"].map(breakId => ({ breakId, version: 2 })), "Retained rationale");
  });

  it("stages only unambiguous exact pairs", async () => {
    const aapl = { symbol: "AAPL" }; const msft = { symbol: "MSFT" }; const tsla = { symbol: "TSLA" };
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [
      { ...candidate("a", "20", true), ...aapl }, { ...candidate("a2", "20.00"), ...aapl },
      { ...candidate("m", "30", true), ...msft }, { ...candidate("m2", "30"), ...msft }, { ...candidate("m3", "30"), ...msft },
      { ...candidate("t", "40", true), ...tsla }, { ...candidate("t2", "40"), ...tsla, tradeDate: "2026-05-09" },
      candidate("cash", "50", true), candidate("cash2", "50")] });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("button", { name: "Stage 1 exact pair" }));
    expect(within(screen.getByRole("list", { name: "Staged matches" })).getAllByRole("listitem")).toHaveLength(1);
    expect(screen.queryByRole("checkbox", { name: /Statement a / })).not.toBeInTheDocument();
    expect(screen.getByRole("checkbox", { name: /Statement m / })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Stage exact pairs" })).toBeDisabled();
    fireEvent.click(screen.getByRole("tab", { name: "T+1" }));
    expect(screen.getByRole("button", { name: "Stage 1 exact pair" })).toBeEnabled();
    expect(api.recordStatementManualMatch).not.toHaveBeenCalled();
  });

  it("does not stage a flagged case as an exact pair", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [
      { ...candidate("a", "20", true), symbol: "AAPL" }, { ...candidate("a2", "20"), symbol: "AAPL" }] });
    const item = { breakId: "a", version: 2, lifecycleState: "Investigating" } as ReconciliationBreakQueueItem;
    render(<StatementManualMatch runId="imp" cases={[item]} onSaved={vi.fn()} />);
    expect(await screen.findByRole("button", { name: "Stage exact pairs" })).toBeDisabled();
  });

  it("treats a flagged record as another candidate, so its alternatives are not staged", async () => {
    const aapl = { symbol: "AAPL" };
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [
      { ...candidate("a", "20", true), ...aapl }, { ...candidate("open", "20"), ...aapl }, { ...candidate("flagged", "20"), ...aapl }] });
    const item = { breakId: "flagged", version: 2, lifecycleState: "Investigating" } as ReconciliationBreakQueueItem;
    render(<StatementManualMatch runId="imp" cases={[item]} onSaved={vi.fn()} />);
    expect(await screen.findByRole("button", { name: "Stage exact pairs" })).toBeDisabled();
  });

  it("keeps staged groups and rationale through a refresh, and releases groups whose cases changed", async () => {
    const candidates = [candidate("a", "20", true), candidate("a2", "20")];
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: /Statement a / }));
    fireEvent.click(screen.getByRole("checkbox", { name: /Ledger a2/ }));
    fireEvent.click(screen.getByRole("button", { name: "Match" }));
    fireEvent.change(screen.getByLabelText("Match rationale"), { target: { value: "Net" } });
    fireEvent.click(screen.getByRole("button", { name: "Refresh cases" }));
    expect(await screen.findByRole("button", { name: "Confirm 1 match" })).toBeEnabled();
    expect(screen.getByLabelText("Match rationale")).toHaveValue("Net");

    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [candidates[0], { ...candidates[1], version: 3 }] });
    fireEvent.click(screen.getByRole("button", { name: "Refresh cases" }));
    expect(await screen.findByText(/1 staged match released because the cases changed/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /^Confirm/ })).not.toBeInTheDocument();
    expect(screen.getByRole("checkbox", { name: /Statement a / })).toBeInTheDocument();
  });

  it("starts with the arriving case selected, follows a case change and keeps staged groups", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [
      candidate("a", "20", true), candidate("a2", "20"), candidate("b", "30", true)] });
    const view = render(<StatementManualMatch runId="imp" focusBreakId="a" onSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByRole("checkbox", { name: /Statement a / })).toBeChecked());
    fireEvent.click(screen.getByRole("checkbox", { name: /Ledger a2/ }));
    fireEvent.click(screen.getByRole("button", { name: "Match" }));
    view.rerender(<StatementManualMatch runId="imp" focusBreakId="b" onSaved={vi.fn()} />);
    expect(screen.getByRole("checkbox", { name: /Statement b / })).toBeChecked();
    expect(screen.getByRole("button", { name: "Confirm 1 match" })).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Clear selection" }));
    expect(screen.getByRole("checkbox", { name: /Statement b / })).not.toBeChecked();
    expect(api.getStatementManualMatch).toHaveBeenCalledOnce();
  });

  it("narrows the other pane to likely counterparts", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [
      { ...candidate("row", "20", true), symbol: "AAPL" }, { ...candidate("near", "9"), symbol: "AAPL" },
      { ...candidate("other", "9"), symbol: "MSFT" }] });
    render(<StatementManualMatch runId="imp" focusBreakId="row" onSaved={vi.fn()} />);
    fireEvent.click(await screen.findByRole("button", { name: "Only likely counterparts (1)" }));
    expect(screen.getByRole("checkbox", { name: /Ledger near/ })).toBeInTheDocument();
    expect(screen.queryByRole("checkbox", { name: /Ledger other/ })).not.toBeInTheDocument();
  });

  it("shows and filters by settlement date and external transaction ID, and says when they are missing", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, candidates: [
      { ...candidate("row", "20", true), settlementDate: "2026-05-11", externalTransactionId: "BRK-778" }, candidate("other", "9", true)] });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    const row = (await screen.findByRole("checkbox", { name: /Statement row/ })).closest("tr")!;
    expect(row).toHaveTextContent("Settles May 11, 2026");
    expect(row).toHaveTextContent("ID BRK-778");
    const other = screen.getByRole("checkbox", { name: /Statement other/ }).closest("tr")!;
    expect(other).toHaveTextContent("No settle date");
    expect(within(other).getByTitle("other")).toBeInTheDocument();
    const filter = within(screen.getByRole("region", { name: "Statement records" })).getByRole("searchbox");
    for (const query of ["brk-778", "2026-05-11"]) {
      fireEvent.change(filter, { target: { value: query } });
      expect(screen.getByRole("checkbox", { name: /Statement row/ })).toBeInTheDocument();
      expect(screen.queryByRole("checkbox", { name: /Statement other/ })).not.toBeInTheDocument();
    }
  });

  it("does not permit view-only operators to submit", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, canMatch: false });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    expect(await screen.findByRole("checkbox", { name: /Statement row/ })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Match" })).toBeDisabled();
  });
});
