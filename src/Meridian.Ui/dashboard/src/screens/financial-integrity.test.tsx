import { render, screen, within } from "@testing-library/react";
import { beforeAll, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { DataQualityWatch } from "@/screens/data-quality-watch";
import { PortfolioScreen } from "@/screens/portfolio-screen";
import { buildPortfolioScreenViewModel } from "@/screens/portfolio-screen.view-model";
import { buildStrategyRunLibraryState } from "@/screens/strategy-screen.view-model";
import { mixedCurrencyAccounts } from "@/test/financial-integrity-fixtures";
import { renderWithRouter, waitForAsyncEffects } from "@/test/render";
import { installScenario } from "@/test/scenarios";

// Task 0.01 captures known defects. Remove each .fails when its numbered fix lands.
// Keep setup, API calls and rendering outside expected failures so unrelated errors fail the suite.
describe("0.03 · Exposure across two large positions", () => {
  let headline: string | null;
  beforeAll(async () => {
    const scenario = installScenario("integrity.large");
    const explorer = vi.spyOn(api, "getFinancialRecordExplorer").mockRejectedValue(new Error("No explorer"));
    try {
      const portfolio = await api.getPortfolioWorkspace();
      expect(portfolio.positions.map(row => row.exposure)).toEqual(["+$1.25M", "+$25K"]);
      const view = renderWithRouter(
        <PortfolioScreen portfolio={portfolio} trading={null} accounting={null} strategy={null} />,
        { initialEntries: ["/portfolio"] }
      );
      await waitForAsyncEffects();
      headline = screen.getByLabelText("Portfolio headline metrics").textContent;
      expect(headline).toMatch(/Total exposure\$(?:26|1,275,000\.00)(?![0-9])/);
      view.unmount();
    } finally {
      explorer.mockRestore();
      scenario.restore();
    }
  });

  it.fails("shows the authoritative total for $1,250,000 plus $25,000", () => {
    expect(headline).toContain("$1,275,000.00");
  });
});

describe("0.04 · Household without FX evidence", () => {
  const portfolio = buildPortfolioScreenViewModel({
    trading: null, accounting: null, strategy: null,
    brokeragePortfolio: {
      providerId: "synthetic", asOf: "2026-11-30T21:00:00Z", accounts: mixedCurrencyAccounts,
      positions: [], warnings: [], currency: "USD",
      // Legacy payload incorrectly sums EUR into USD using the first account's currency.
      totalCash: -12500.75, totalEquity: 35000, totalBuyingPower: 0
    }
  });

  it.fails("withholds the unsupported mixed-currency equity total", () => {
    const balances = portfolio.selectedBrokerageAccount.fields.map(field => field.value);
    expect(balances).not.toContainEqual(expect.stringMatching(/35,?000/));
  });

  it.fails("retains the euro overdraft in visible and accessible cash labels", () => {
    const account = portfolio.brokerageAccountRows[1];
    const overdraft = expect.stringMatching(/(?=.*(?:€|EUR))(?=.*[-−]).*12,500\.75/);
    expect([account.cash, account.ariaLabel]).toEqual([overdraft, overdraft]);
  });
});

describe("0.05–0.06 · Retained backtest with return only, chart inputs empty", () => {
  const state = buildStrategyRunLibraryState({
    runs: [{
      id: "synthetic", strategyName: "Carry", engine: "Native", mode: "backtest", status: "Completed",
      dataset: "Synthetic", window: "30d", pnl: "+5%", totalReturn: 0.05, netPnl: null, sharpe: "—",
      lastUpdated: "2026-11-30T21:00:00Z", notes: ""
    }],
    plotToolFromApi: {
      studies: [], tabs: [], workspace: { points: [] }, statistics: { distributionBars: [] }
    },
    selectedIds: [], selectedRun: null, comparison: [], runDiff: null, promotionHistory: [],
    activeCommand: null, actionError: null
  });

  it("preserves run history even without chart observations", () => {
    expect(state.runTable.rows[0].strategyName).toBe("Carry");
  });

  it.fails("keeps return out of monetary P&L in the row and its accessible name", () => {
    const row = state.runTable.rows[0];
    expect([row.pnlText, row.rowAriaLabel]).toEqual([
      expect.not.stringContaining("%"), expect.not.stringMatching(/P&L [^,]*%/)
    ]);
  });

  it.fails("introduces no samples or histogram bars", () => {
    expect([state.plotTool.workspace.points, state.plotTool.statistics.distributionBars]).toEqual([[], []]);
  });
});

describe("0.10 · Data Assurance during a quality-service outage", () => {
  let allClear: string[];
  let zeros: number;
  beforeAll(async () => {
    const scenario = installScenario("integrity.quality-failed");
    const view = render(<DataQualityWatch />);
    try {
      const alert = await screen.findByRole("alert");
      expect(alert).toHaveTextContent("Quality watch unavailable");
      expect(within(alert).getAllByRole("listitem")).toHaveLength(9);
      allClear = screen.queryAllByText(/^No symbol |^Every tracked symbol |^Every detected anomaly /)
        .map(node => node.textContent ?? "");
      zeros = screen.queryAllByText("0").length;
    } finally {
      view.unmount();
      scenario.restore();
    }
  });

  it.fails("makes no all-clear claims after 503 responses", () => {
    expect(allClear).toEqual([]);
  });

  it.fails("does not present verified zero counts after 503 responses", () => {
    expect(zeros).toBe(0);
  });
});
