import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { renderWithRouter, TestMemoryRouter, waitForAsyncEffects } from "@/test/render";
import { backToWorkList, expectNarrowWorkbenchViewport, inspectSelection, installViewportMatchMedia } from "@/test/narrow-workbench";
import { PortfolioScreen } from "@/screens/portfolio-screen";
import { integrityPortfolio } from "@/test/financial-integrity-fixtures";
import * as api from "@/lib/api";
import { readRecordWorkspaceContext } from "@/lib/record-workspace-context";
import type { StrategyWorkspaceResponse, TradingWorkspaceResponse } from "@/types";

function position(symbol: string, side: "Long" | "Short", current: boolean): TradingWorkspaceResponse["positions"][number] {
  return {
    symbol,
    side,
    quantity: "100",
    averagePrice: "188.10",
    markPrice: "189.00",
    dayPnl: "+$90",
    unrealizedPnl: "+$90",
    exposure: "$18,900",
    markFreshness: {
      symbol,
      status: current ? "Current" : "Stale",
      valuationDate: "2026-10-28",
      observedOn: "2026-10-27",
      ageDays: 1,
      policyVersion: "policy-1",
      blockReason: current ? null : "Recorded mark needs review."
    }
  };
}

const trading: TradingWorkspaceResponse = {
  metrics: [],
  positions: [
    position("MSFT", "Long", false),
    position("AAPL", "Short", true),
    position("MSFT", "Long", true),
    position("AAPL", "Long", false)
  ],
  openOrders: [],
  fills: [],
  risk: {
    state: "Healthy",
    summary: "Source risk posture.",
    netExposure: "$18,900",
    grossExposure: "$18,900",
    var95: "$900",
    maxDrawdown: "0%",
    buyingPowerUsed: "10%",
    activeGuardrails: []
  },
  brokerage: {
    provider: "Alpaca",
    account: "PA-DEMO",
    environment: "paper",
    connection: "Connected",
    lastHeartbeat: "1s ago",
    orderIngress: "healthy",
    fillFeed: "healthy",
    notes: ""
  }
};

function renderPortfolio(data = trading) {
  return renderWithRouter(<PortfolioScreen portfolio={portfolioFromTrading(data, null)} trading={data} strategy={null} accounting={null} />, { initialEntries: ["/portfolio"] });
}

function positionTable() {
  return screen.getByRole("treegrid", { name: "Open positions" });
}

function positionIds() {
  return Array.from(positionTable().querySelectorAll("tr[data-dense-row-id]")).map((row) => row.getAttribute("data-dense-row-id"));
}

describe("Portfolio Open positions controls", () => {
  // The test viewport is the constrained layout: the holdings workbench shows its queue or the
  // selected holding's detail, not both (see @/test/narrow-workbench).
  beforeEach(() => {
    expectNarrowWorkbenchViewport();
    installViewportMatchMedia();
    vi.spyOn(api, "getFinancialRecordExplorer").mockRejectedValue(new Error("Explorer not configured in this fixture."));
  });
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("restores only an unambiguous linked holding and carries its exact position into related work", async () => {
    const user = userEvent.setup();
    renderWithRouter(<PortfolioScreen portfolio={portfolioFromTrading(trading, null)} trading={trading} strategy={null} accounting={null} />, {
      initialEntries: ["/portfolio?positionRef=symbol%3AMSFT%3ALong"]
    });
    const table = positionTable();
    await inspectSelection(user, table);
    expect(screen.getByText("The linked holding is unavailable in the current portfolio.")).toBeVisible();
    expect(screen.queryByRole("region", { name: "Position identity" })).not.toBeInTheDocument();
    await backToWorkList(user, table);

    const aaplRow = screen.getByRole("row", { name: "Inspect AAPL Short holding" });
    await user.click(aaplRow);
    await inspectSelection(user, aaplRow);
    const identity = within(screen.getByRole("region", { name: "Position identity" }));
    expect(identity.getByText("AAPL · Short", { selector: "strong" })).toBeVisible();
    expect(identity.getByText("Mark current")).toBeVisible();
    const asset = screen.getByRole("link", { name: "Open asset detail for AAPL" });
    const href = new URL(asset.getAttribute("href")!, "https://meridian.local");
    const carried = readRecordWorkspaceContext(href.search);
    expect(carried?.origin).toBe("/portfolio?positionRef=symbol%3AAAPL%3AShort#portfolio-position-detail");
    expect(carried?.record).toMatchObject({ kind: "position", asOf: "2026-10-28", status: "Open", trust: "Mark current" });
  });

  it("combines symbol, side and server mark readiness filters and resets controls", async () => {
    const user = userEvent.setup();
    renderPortfolio();
    await waitForAsyncEffects();
    expect(screen.getByText("Showing 4 of 4 loaded positions")).toBeInTheDocument();
    await user.type(screen.getByRole("searchbox", { name: "Search positions by symbol" }), " mSf ");
    await user.selectOptions(screen.getByRole("combobox", { name: "Side" }), "Long");
    await user.selectOptions(screen.getByRole("combobox", { name: "Mark readiness" }), "current");
    expect(positionIds()).toEqual(["msft-long-2"]);
    expect(screen.getByText("Showing 1 of 4 loaded positions")).toBeInTheDocument();
    await user.selectOptions(screen.getByRole("combobox", { name: "Side" }), "Short");
    expect(screen.getByText("No positions match these controls.")).toBeInTheDocument();
    expect(screen.getByText("Showing 0 of 4 loaded positions")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Reset controls" }));
    expect(positionIds()).toEqual(["msft-long-0", "aapl-short-1", "msft-long-2", "aapl-long-3"]);
  });

  it("keeps total exposure and mark coverage over the whole portfolio while filtering rows", async () => {
    const user = userEvent.setup();
    renderWithRouter(<PortfolioScreen portfolio={integrityPortfolio(true)} trading={null} strategy={null} accounting={null} />, {
      initialEntries: ["/portfolio"]
    });
    await waitForAsyncEffects();
    const total = () => screen.getByLabelText("Portfolio headline metrics").querySelector('[data-kpi-id="portfolio.total-exposure"]');
    expect(total()).toHaveAttribute("data-kpi-display", "$1,275,000.00");
    expect(total()).toHaveTextContent("2 of 3 holdings valued");
    await user.type(screen.getByRole("searchbox", { name: "Search positions by symbol" }), "MSFT");
    await user.tab();
    await screen.findByText("Showing 1 of 3 loaded positions");
    expect(total()).toHaveAttribute("data-kpi-display", "$1,275,000.00");
    expect(total()).toHaveTextContent("2 of 3 holdings valued");
    expect(total()).toHaveTextContent("1 of 3 marks needs review");
  });

  it("keeps graphic scale anchored to all loaded positions while filters hide the largest", async () => {
    const user = userEvent.setup();
    const larger = { ...position("MSFT", "Long", false), exposure: "$37,800", unrealizedPnl: "-$180", currency: "USD" };
    const smaller = { ...position("AAPL", "Short", true), exposure: "$18,900", unrealizedPnl: "+$90", currency: "USD" };
    const otherCurrency = { ...position("SHOP", "Long", true), exposure: "$1M", unrealizedPnl: "+$1M", currency: "CAD" };
    renderPortfolio({ ...trading, positions: [larger, smaller, otherCurrency] });
    await waitForAsyncEffects();
    const table = positionTable();
    expect(within(table).getByText("Largest · mark review")).toBeInTheDocument();
    await user.type(screen.getByRole("searchbox", { name: "Search positions by symbol" }), "AAPL");
    const exposure = table.querySelector('[data-position-value-graphic="exposure"]');
    expect(exposure?.lastElementChild).toHaveStyle({ width: "50%" });
    const pnl = table.querySelector('[data-position-value-graphic="pnl"]');
    expect(pnl?.lastElementChild).toHaveStyle({ width: "25%", left: "50%" });
    expect(within(table).getByText("$18,900")).toBeInTheDocument();
    expect(within(pnl!.parentElement!).getByText("+$90")).toBeInTheDocument();
  });

  it("sorts supported columns in both directions while retaining row IDs and source-order ties", async () => {
    const user = userEvent.setup();
    renderPortfolio();
    await waitForAsyncEffects();
    await user.click(within(positionTable()).getByRole("button", { name: "Sort by Symbol" }));
    expect(positionIds()).toEqual(["aapl-short-1", "aapl-long-3", "msft-long-0", "msft-long-2"]);
    expect(within(positionTable()).getByRole("columnheader", { name: /Symbol/ })).toHaveAttribute("aria-sort", "ascending");
    await user.click(within(positionTable()).getByRole("button", { name: /Symbol sorted ascending/ }));
    expect(positionIds()).toEqual(["msft-long-0", "msft-long-2", "aapl-short-1", "aapl-long-3"]);
    expect(within(positionTable()).getByRole("columnheader", { name: /Symbol/ })).toHaveAttribute("aria-sort", "descending");
    await user.click(within(positionTable()).getByRole("button", { name: "Sort by Mark readiness" }));
    expect(positionIds()).toEqual(["aapl-short-1", "msft-long-2", "msft-long-0", "aapl-long-3"]);
    expect(within(positionTable()).queryByRole("button", { name: /Sort by.*P&L|Sort by Exposure/ })).not.toBeInTheDocument();
  });

  it("keeps selected holding evidence intact when filters hide it, then reveals the same row", async () => {
    const user = userEvent.setup();
    renderPortfolio();
    await waitForAsyncEffects();
    const table = positionTable();
    await user.click(within(table).getByRole("row", { name: "Inspect AAPL Short holding" }));
    expect(table.querySelector('[data-dense-row-id="aapl-short-1"]')).toHaveAttribute("aria-selected", "true");
    await inspectSelection(user, table);
    const evidence = screen.getByRole("link", { name: "Open asset detail for AAPL" });
    const href = evidence.getAttribute("href");
    const originalRecord = readRecordWorkspaceContext(new URL(href!, "https://meridian.local").search)?.record;
    await backToWorkList(user, table);
    await user.type(screen.getByRole("searchbox", { name: "Search positions by symbol" }), "MSFT");
    await user.tab(); // Flush the debounced query before following the retained record link.
    await waitFor(() => expect(positionIds()).toEqual(["msft-long-0", "msft-long-2"]));
    await inspectSelection(user, table);
    expect(screen.getByText("Selected holding is outside the current results.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "AAPL holding detail" })).toBeInTheDocument();
    await waitFor(() => {
      const filteredHref = new URL(screen.getByRole("link", { name: "Open asset detail for AAPL" }).getAttribute("href")!, "https://meridian.local");
      const filteredContext = readRecordWorkspaceContext(filteredHref.search);
      expect(filteredContext?.record).toEqual(originalRecord);
      const returnTo = new URL(filteredContext!.origin, "https://meridian.local");
      expect(returnTo.searchParams.get("positionRef")).toBe("symbol:AAPL:Short");
      expect(returnTo.searchParams.has("view")).toBe(true);
      expect(returnTo.hash).toBe("#portfolio-position-detail");
    });
    // Clear filters sits with the selection in the inspector; the queue then shows the row again.
    await user.click(screen.getByRole("button", { name: "Clear filters" }));
    await backToWorkList(user, table);
    expect(positionTable().querySelector('[data-dense-row-id="aapl-short-1"]')).toHaveAttribute("aria-selected", "true");
    expect(screen.queryByText("Selected holding is outside the current results.")).not.toBeInTheDocument();
  });

  it("distinguishes an empty source from a filter with no matches and keeps controls available", async () => {
    renderPortfolio({ ...trading, positions: [] });
    await waitForAsyncEffects();
    expect(screen.getByText("No open holdings")).toBeInTheDocument();
    expect(screen.queryByText("No positions match these controls.")).not.toBeInTheDocument();
    expect(screen.getByText("Showing 0 of 0 loaded positions")).toBeInTheDocument();
    expect(screen.getByRole("searchbox", { name: "Search positions by symbol" })).toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: "Side" })).toBeInTheDocument();
  });

  it("retains controls and selection when refreshed source rows change", async () => {
    const user = userEvent.setup();
    const { rerender } = renderPortfolio();
    await waitForAsyncEffects();
    await user.type(screen.getByRole("searchbox", { name: "Search positions by symbol" }), "MSFT");
    await user.selectOptions(screen.getByRole("combobox", { name: "Mark readiness" }), "current");
    const refreshed = { ...trading, positions: [...trading.positions, position("MSFT", "Short", true)] };
    rerender(<TestMemoryRouter initialEntries={["/portfolio"]}><PortfolioScreen portfolio={portfolioFromTrading(refreshed, null)} trading={refreshed} strategy={null} accounting={null} /></TestMemoryRouter>);
    expect(screen.getByRole("searchbox", { name: "Search positions by symbol" })).toHaveValue("MSFT");
    expect(screen.getByRole("combobox", { name: "Mark readiness" })).toHaveValue("current");
    expect(positionIds()).toEqual(["msft-long-2", "msft-short-4"]);
    expect(screen.getByText("Showing 2 of 5 loaded positions")).toBeInTheDocument();
    await inspectSelection(user, positionTable());
    expect(screen.getByRole("region", { name: "MSFT holding detail" })).toBeInTheDocument();
  });

  it("has no basic accessibility violations for filtered and no-match position states", async () => {
    const user = userEvent.setup();
    const { container } = renderPortfolio();
    await waitForAsyncEffects();
    await user.type(screen.getByRole("searchbox", { name: "Search positions by symbol" }), "MSFT");
    await user.tab();
    await waitForAsyncEffects();
    expect((await axe(container)).violations).toEqual([]);
    await user.clear(screen.getByRole("searchbox", { name: "Search positions by symbol" }));
    await user.type(screen.getByRole("searchbox", { name: "Search positions by symbol" }), "missing");
    await user.tab();
    await waitForAsyncEffects();
    expect(screen.getByText("No positions match these controls.")).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });
});

function portfolioFromTrading(value: TradingWorkspaceResponse | null, strategyWorkspace: StrategyWorkspaceResponse | null) {
  return value ? { metrics: [], positions: value.positions, risk: value.risk, brokerage: value.brokerage, runs: (strategyWorkspace?.runs ?? []).map(({ id, ...run }) => ({ ...run, runId: id, promotionState: run.promotionState ?? null })), cashFlow: null } : null;
}
