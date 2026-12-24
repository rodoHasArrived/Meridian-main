import { render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { CrossFundReportingConsolidation } from "@/types";
import { ConsolidationFigures } from "./reporting-screen.consolidation-figures";

const strategyRuns = {
  runCount: 2, cash: 500, grossExposure: 90, netExposure: 80, longMarketValue: 85, shortMarketValue: -5, totalPnl: 95, shadowNav: 580
};
const row: CrossFundReportingConsolidation = {
  consolidationId: "cross-fund:company", label: "Company", scope: "Company", currency: "USD", isReady: true,
  fundCount: 2, entityCount: 1, accountCount: 3, runCount: 2, grossExposure: 1200, netExposure: 1100,
  longMarketValue: 1150, shortMarketValue: -50, totalCash: 4750, pendingSettlement: 150, totalPnl: 95,
  shadowNav: 5950, shadowNavVariance: null, sourceCount: 5, asOf: "2026-04-11T16:00:00Z", route: "/", readinessSummary: "",
  tags: [], versionStamp: null, strategyRuns
};
const accounts = () => within(screen.getByRole("group", { name: "Fund accounts" }));
const runs = () => within(screen.getByRole("group", { name: "Strategy runs (not added to accounts)" }));

describe("ConsolidationFigures", () => {
  it("keeps strategy-run money apart from fund-account money", () => {
    render(<ConsolidationFigures row={row} />);
    expect(accounts().getByText("Cash").nextSibling).toHaveTextContent("$4,750");
    expect(accounts().queryByText(/P&L/)).toBeNull();
    expect(runs().getByText("Run cash").nextSibling).toHaveTextContent("$500");
    expect(runs().getByText("Run P&L").nextSibling).toHaveTextContent("$95");
  });

  it("shows account figures as not available, never zero, when the row has no account", () => {
    render(<ConsolidationFigures row={{ ...row, accountCount: 0, totalCash: 0, grossExposure: 0, netExposure: 0, shadowNav: 0, shadowNavVariance: 0 }} />);
    for (const label of ["Cash", "Gross", "Net", "Shadow NAV", "Variance"]) {
      expect(accounts().getByText(label).nextSibling).toHaveTextContent("Not available");
    }
    expect(runs().getByText("Run cash").nextSibling).toHaveTextContent("$500");
  });

  it("says a row has no strategy runs instead of showing a zero P&L", () => {
    render(<ConsolidationFigures row={{ ...row, runCount: 0, totalPnl: 0, strategyRuns: null }} />);
    expect(screen.getByText("No strategy runs in this row.")).toBeVisible();
    expect(screen.queryByText("Run P&L")).toBeNull();
  });

  it("does not call an older host's combined figures account figures", () => {
    render(<ConsolidationFigures row={{ ...row, strategyRuns: undefined }} />);
    expect(screen.queryByRole("group", { name: "Fund accounts" })).toBeNull();
    expect(screen.getByRole("group", { name: "Fund accounts and strategy runs combined" })).toHaveTextContent("adds 2 strategy runs into these figures");
  });
});
