import { act, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { FundScopeNarrowingProvider } from "@/lib/operating-scope/fund-scope-context";
import { UNAVAILABLE_SCOPE_STRUCTURE } from "@/lib/operating-scope/structure-options";
import { integrityPortfolio } from "@/test/financial-integrity-fixtures";
import { installViewportMatchMedia } from "@/test/narrow-workbench";
import { renderWithRouter, TestMemoryRouter, waitForAsyncEffects } from "@/test/render";
import { PortfolioScreen } from "./portfolio-screen";

const run = {
  runId: "run-a", strategyName: "Reversion", mode: "Paper", engine: "Native",
  status: "Completed", pnl: "", sharpe: "", dataset: "", window: "", lastUpdated: "", notes: "", promotionState: null
};
const portfolio = {
  ...integrityPortfolio(),
  runs: [run, { ...run, runId: "run-b", strategyName: "Momentum" }]
};
const attribution = {
  runId: run.runId, mode: "Paper" as const, totalRealizedPnl: 928, totalUnrealizedPnl: 0,
  totalCommissions: 0, bySymbol: []
};
const equity = {
  runId: run.runId, initialEquity: 100, finalEquity: 120, maxDrawdown: 1, maxDrawdownPercent: 0.01,
  maxDrawdownRecoveryDays: 1, sharpeRatio: 1, sortinoRatio: 1, points: []
};
const cashFlow = {
  runId: run.runId, asOf: "2026-05-07T12:00:00Z", currency: "USD",
  totalEntries: 0, totalInflows: 0, totalOutflows: 0, netCashFlow: 0, entries: [],
  ladder: {
    asOf: "2026-05-07T12:00:00Z", currency: "USD", bucketDays: 7, totalProjectedInflows: 0,
    totalProjectedOutflows: 0, netPosition: 0, buckets: []
  }
};
const fills = {
  runId: run.runId, mode: "Paper" as const, totalFills: 0, totalCommissions: 0,
  fillRowsRetained: true, retainedFillCount: 0, fills: []
};
const initialEntries = ["/portfolio/attribution"];
function view(fundId = "fund-1", fundAccountId = "account-1") {
  return (
    <FundScopeNarrowingProvider value={{ fundId, entityId: null, names: {}, structure: UNAVAILABLE_SCOPE_STRUCTURE, loading: false }}>
      <PortfolioScreen portfolio={{ ...portfolio, fundAccountId }} strategy={null} accounting={null} trading={null} />
    </FundScopeNarrowingProvider>
  );
}
const panel = () => screen.getByLabelText("Selected run portfolio drill-in evidence");
const load = () => within(panel()).getByRole("button", { name: /load portfolio drill-in evidence for Reversion/i });

describe("Portfolio run evidence identity", () => {
  beforeEach(() => {
    installViewportMatchMedia();
    vi.spyOn(api, "getFinancialRecordExplorer").mockRejectedValue(new Error("No explorer"));
    vi.spyOn(api, "getRunAttribution").mockResolvedValue(attribution);
    vi.spyOn(api, "getRunEquityCurve").mockResolvedValue(equity);
    vi.spyOn(api, "getRunCashFlows").mockResolvedValue(cashFlow);
    vi.spyOn(api, "getRunFills").mockResolvedValue(fills);
  });
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("withholds a mismatched attribution but preserves matching panels and can retry", async () => {
    vi.mocked(api.getRunAttribution).mockResolvedValueOnce({ ...attribution, runId: "run-b" });
    const user = userEvent.setup();
    renderWithRouter(view(), { initialEntries });
    await user.click(load());
    expect(panel()).not.toHaveTextContent("928");
    expect(panel()).toHaveTextContent("3/4");
    expect(panel()).toHaveTextContent("Attribution did not match the selected run");
    expect(panel()).toHaveTextContent("1%");
    await user.click(within(panel()).getByRole("button", { name: /Retry portfolio drill-in evidence for Reversion/ }));
    expect(panel()).toHaveTextContent("4/4");
    expect(panel()).toHaveTextContent("928");
    expect(panel()).not.toHaveTextContent("did not match");
  });

  it("rejects mismatched equity, cash and fills even alongside a network failure", async () => {
    vi.mocked(api.getRunEquityCurve).mockResolvedValue({ ...equity, runId: "run-b" });
    vi.mocked(api.getRunCashFlows).mockResolvedValue({ ...cashFlow, runId: "" });
    vi.mocked(api.getRunFills).mockResolvedValue({ ...fills, runId: "run-b" });
    vi.mocked(api.getRunAttribution).mockRejectedValue(new Error("Internal diagnostic"));
    const user = userEvent.setup();
    renderWithRouter(view(), { initialEntries });
    await user.click(load());
    expect(panel()).toHaveTextContent("0/4");
    expect(panel()).toHaveTextContent("Attribution could not be loaded");
    expect(panel()).toHaveTextContent("Equity curve, cash flow and fills did not match the selected run");
    expect(panel()).not.toHaveTextContent(/Internal diagnostic|1%/);
    expect(screen.queryByLabelText("Figure comparison note")).not.toBeInTheDocument();
    expect(screen.queryByLabelText("Selected run realized unrealized bridge")).not.toBeInTheDocument();
  });

  it("ignores an old response even after returning to its run without another load", async () => {
    let finish!: (value: typeof attribution) => void;
    vi.mocked(api.getRunAttribution).mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    const user = userEvent.setup();
    renderWithRouter(view(), { initialEntries });
    await user.click(load());
    await user.click(screen.getByRole("row", { name: /inspect momentum run evidence/i }));
    await user.click(screen.getByRole("row", { name: /inspect reversion run evidence/i }));
    await act(async () => finish(attribution));
    expect(panel()).not.toHaveTextContent("928");
    expect(panel()).toHaveTextContent("Load shared drill-in evidence");
    expect(load()).toBeEnabled();
  });

  it("cancels every outstanding evidence request when the screen closes", async () => {
    vi.mocked(api.getRunAttribution).mockReturnValueOnce(new Promise(() => {}));
    const user = userEvent.setup();
    const { unmount } = renderWithRouter(view(), { initialEntries });
    await user.click(load());
    const signal = vi.mocked(api.getRunAttribution).mock.calls[0][1];
    expect(signal?.aborted).toBe(false);
    expect(vi.mocked(api.getRunEquityCurve).mock.calls[0][1]).toBe(signal);
    expect(vi.mocked(api.getRunCashFlows).mock.calls[0][1]).toBe(signal);
    expect(vi.mocked(api.getRunFills).mock.calls[0][2]).toBe(signal);
    unmount();
    expect(signal?.aborted).toBe(true);
  });

  it.each([["fund-2", "account-1"], ["fund-1", "account-2"]])("clears evidence for the same run after changing scope to %s and %s", async (fund, account) => {
    const user = userEvent.setup();
    const { rerender } = renderWithRouter(view(), { initialEntries });
    await user.click(load());
    expect(panel()).toHaveTextContent("928");
    rerender(<TestMemoryRouter initialEntries={initialEntries}>{view(fund, account)}</TestMemoryRouter>);
    await waitForAsyncEffects();
    expect(panel()).not.toHaveTextContent("928");
    expect(panel()).toHaveTextContent("Load shared drill-in evidence");
  });
});
