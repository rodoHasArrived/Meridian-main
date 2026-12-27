import type { RunPortfolioDrillInSummary } from "@/types/run-portfolio-drill-in";
import { act, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, it, vi } from "vitest";
import { renderWithRouter, TestMemoryRouter } from "@/test/render";
import * as api from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import { RunInvestigation } from "./run-investigation";

function evidence(id: string): RunPortfolioDrillInSummary {
  return {
    runId: id, schemaVersion: "v1", asOf: "2026-01-01", mode: "Paper", currency: "", currencySource: null,
    summary: {
      runId: id, strategyId: "s", strategyName: "Strategy " + id, mode: "Paper",
      engine: "BrokerPaper", status: "Completed", startedAt: "2026-01-01", completedAt: null,
      datasetReference: null, feedReference: null, portfolioId: "p", ledgerReference: null,
      netPnl: 0, totalReturn: 0, finalEquity: null, fillCount: 0, lastUpdatedAt: "2026-01-01", auditReference: null
    },
    portfolio: null, cashFlow: null, drawdownProfile: null, trades: null, attribution: null,
    failedSections: []
  };
}

const panel = (id: string) => <RunInvestigation key={id} runId={id} chart={() => null} />;
afterEach(() => vi.restoreAllMocks());

it("drops obsolete evidence even when an aborted response resolves after the replacement", async () => {
  let finish!: (result: RunPortfolioDrillInSummary) => void;
  const slow = new Promise<RunPortfolioDrillInSummary>(resolve => { finish = resolve; });
  const read = vi.spyOn(api, "getRunPortfolioDrillIn").mockReturnValueOnce(slow).mockResolvedValue(evidence("B"));
  const view = renderWithRouter(panel("A"));
  view.rerender(<TestMemoryRouter>{panel("B")}</TestMemoryRouter>);
  expect(read.mock.calls[0][1]?.aborted).toBe(true);
  await screen.findByRole("heading", { name: "Strategy B" });
  await act(async () => { finish(evidence("A")); await slow; });
  expect(screen.queryByText("Strategy A")).toBeNull();
  expect(screen.getByText("Strategy B")).toBeVisible();
});

it("keeps measured zero distinct from missing slices and clears evidence after permission loss", async () => {
  const user = userEvent.setup();
  vi.spyOn(api, "getRunPortfolioDrillIn")
    .mockResolvedValueOnce({ ...evidence("A"), failedSections: ["trades"] })
    .mockRejectedValueOnce(new ApiError({ path: "test", status: 403, title: "Denied" }));
  renderWithRouter(panel("A"));
  expect(await screen.findByText("0")).toBeVisible();
  expect(screen.getByRole("alert")).toHaveTextContent("trades");
  expect(screen.getByText("Attribution unavailable.")).toBeVisible();
  await user.click(screen.getByRole("button", { name: "Retry evidence" }));
  expect(await screen.findByText(/Run unavailable in this operating scope/)).toBeVisible();
  expect(screen.queryByText("Strategy A")).toBeNull();
});

it("rejects a nested fill set belonging to another run", async () => {
  vi.spyOn(api, "getRunPortfolioDrillIn").mockResolvedValue({
    ...evidence("A"), trades: { runId: "B", mode: "Paper", totalFills: 0, fills: [], totalCommissions: 0, retainedFillCount: 0, fillRowsRetained: true }
  });
  renderWithRouter(panel("A"));
  expect(await screen.findByRole("alert")).toHaveTextContent("Could not verify");
  expect(screen.queryByText("Strategy A")).toBeNull();
});
