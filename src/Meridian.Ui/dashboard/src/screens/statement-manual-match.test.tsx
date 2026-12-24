import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as detail from "@/lib/api/statement-run-detail.api";
import type { StatementManualMatchWorkspace, StatementMatchCandidate } from "@/types/statement-run-detail.types";
import { StatementManualMatch } from "./statement-manual-match";

vi.mock("@/lib/api/statement-run-detail.api", () => ({
  getStatementManualMatch: vi.fn(), recordStatementManualMatch: vi.fn(), reconcileStatementRun: vi.fn()
}));
const api = vi.mocked(detail);
afterEach(() => vi.resetAllMocks());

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
    fireEvent.change(screen.getByLabelText("Match rationale"), { target: { value: "Split" } });
    expect(screen.getByText(/Residual 500.00 USD/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Review match" })).toBeDisabled();
    fireEvent.click(screen.getByRole("checkbox", { name: /Ledger leg2/ }));
    expect(screen.getByText(/Residual 0.00 USD/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Review match" }));
    expect(api.recordStatementManualMatch).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Confirm match and resolve" }));
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce());
    expect(api.recordStatementManualMatch).toHaveBeenCalledWith("imp",
      ["row", "leg1", "leg2"].map(breakId => ({ breakId, version: 2 })), "Split");
    expect(screen.getByText(/Matched by Alice/)).toBeInTheDocument();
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
    expect(screen.getByText(/20 USD · 0 units 037833100/)).toBeInTheDocument();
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

  it("does not permit view-only operators to submit", async () => {
    api.getStatementManualMatch.mockResolvedValue({ ...workspace, canMatch: false });
    render(<StatementManualMatch runId="imp" onSaved={vi.fn()} />);
    expect(await screen.findByRole("checkbox", { name: /Statement row/ })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Review match" })).toBeDisabled();
  });
});
