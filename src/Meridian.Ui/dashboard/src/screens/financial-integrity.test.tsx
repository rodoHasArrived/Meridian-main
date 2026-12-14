import { render, screen, within } from "@testing-library/react";
import { beforeAll, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { DataQualityWatch } from "@/features/data-quality-watch/data-quality-watch";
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
      const strip = screen.getByLabelText("Portfolio headline metrics");
      const exposure = strip.querySelector('[data-kpi-id="portfolio.total-exposure"]');
      expect(exposure).toHaveAttribute("data-kpi-display");
      headline = exposure?.getAttribute("data-kpi-display") ?? null;
      expect(exposure?.querySelector("[data-kpi-rendered-value]")?.textContent).toBe(headline);
      view.unmount();
    } finally {
      explorer.mockRestore();
      scenario.restore();
    }
  });

  it("rejects the misleading $26 total from the old compact-string parser", () => {
    expect(headline).not.toBe("$26");
  });

  it.fails("shows the authoritative total for $1,250,000 plus $25,000", () => {
    expect(headline).toBe("$1,275,000.00");
  });
});

describe("0.04 · Household without FX evidence", () => {
  const portfolio = buildPortfolioScreenViewModel({
    trading: null, accounting: null, strategy: null,
    brokeragePortfolio: {
      providerId: "synthetic", asOf: "2026-11-30T21:00:00Z", accounts: mixedCurrencyAccounts,
      positions: [], warnings: [],
      currencyTotals: [
        { currency: "EUR", cash: -12500.75, equity: 10000, accountCount: 1 },
        { currency: "USD", cash: 0, equity: 25000, accountCount: 1 }
      ]
    }
  });

  it("preserves separate balances without an unsupported mixed-currency equity total", () => {
    const balances = portfolio.selectedBrokerageAccount.fields.map(field => field.value);
    expect(balances).toContain("10,000 EUR · 25,000 USD");
    expect(balances).not.toContainEqual(expect.stringMatching(/35,?000/));
  });

  it("retains the euro denomination and sign in both cash labels", () => {
    const account = portfolio.brokerageAccountRows[1];
    expect(account.cash).toMatch(/^(?:-|−)€[\d,.]+$/);
    expect(account.ariaLabel).toContain(account.cash);
  });

  it.fails("retains the euro overdraft to the cent in both cash labels", () => {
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

  it("introduces no samples or histogram bars", () => {
    expect([state.plotTool.workspace.points, state.plotTool.statistics.distributionBars]).toEqual([[], []]);
  });
});

describe("0.10 · Data Assurance during a quality-service outage", () => {
  it("names all nine failures without all-clear claims or verified zero counts", async () => {
    installScenario("integrity.quality-failed");
    render(<DataQualityWatch />);
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Quality watch unavailable");
    expect(within(alert).getAllByRole("listitem")).toHaveLength(9);
    expect(screen.queryAllByText(/^No (unhealthy symbols|symbol|unacknowledged anomalies)|^Every tracked symbol |^Every detected anomaly /)).toEqual([]);
    expect(screen.queryAllByText("0")).toEqual([]);
  });
});
