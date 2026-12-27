import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { StrategyPaperReplay } from "./strategy-paper-replay";

afterEach(() => vi.restoreAllMocks());

it("compares on demand, shows the broker explanation and clears stale outcomes", async () => {
  const user = userEvent.setup();
  const row = {
    rules: { symbol: "DEMO", latency: "00:00:00", displayedFraction: 1, tick: 0.01, lot: 1, commissionPerShare: 0, slippageBps: 0 },
    decisions: [], evidence: [], netPnl: 0, position: 0, executedShares: 200, spreadCost: 0, explicitCosts: 0 };
  const get = vi.spyOn(api, "apiGetJson").mockResolvedValue({
    scenario: "spread", mark: 100, pnlDifference: -202, idealized: row,
    constrained: {
      ...row, netPnl: -202, spreadCost: 200, explicitCosts: 2, evidence: ["Venue Closed"],
      decisions: [{ execution: { orderId: "entry", timestamp: "2025-01-06T15:00:01.123Z", filledQuantity: 100, orderQuantity: 100 },
        reason: "Filled", averagePrice: 101 }]
    }
  });
  render(<StrategyPaperReplay />);
  expect(get).not.toHaveBeenCalled();
  await user.selectOptions(screen.getByLabelText("Scenario"), "spread");
  await user.click(screen.getByRole("button", { name: "Compare execution" }));
  expect(get).toHaveBeenCalledWith("/api/workstation/strategy/paper-replay?scenario=spread&latencyMs=0&participationPercent=100");
  expect(await screen.findByRole("status")).toHaveTextContent(/[-−]202\.00 USD/);
  await user.click(screen.getByText("Constrained order history and evidence"));
  expect(screen.getByText("Venue Closed")).toBeVisible();
  expect(screen.getByText(/15:00:01\.123 UTC/)).toHaveAttribute("datetime", "2025-01-06T15:00:01.123Z");
  await user.selectOptions(screen.getByLabelText("Scenario"), "depth");
  expect(screen.queryByRole("status")).toBeNull();
});

it("shows a retry message when the host is unavailable", async () => {
  vi.spyOn(api, "apiGetJson").mockRejectedValue(new Error("Unavailable"));
  render(<StrategyPaperReplay />);
  await userEvent.click(screen.getByRole("button", { name: "Compare execution" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("Replay unavailable");
});

it("reads SDK reports locally and refuses malformed input without retaining stale results", async () => {
  const user = userEvent.setup();
  const get = vi.spyOn(api, "apiGetJson");
  const row = {
    rules: { symbol: "XYZ", latency: "00:00:00", displayedFraction: 1, tick: 0.01, lot: 1, commissionPerShare: 0, slippageBps: 0 },
    netPnl: 0, position: 0, executedShares: 0, spreadCost: 0, explicitCosts: 0, decisions: [], evidence: []
  };
  render(<StrategyPaperReplay />);
  await user.click(screen.getByRole("button", { name: "SDK report" }));
  const input = screen.getByLabelText(/Open a USD paper comparison/);
  const report = { scenario: "Custom history", mark: 15, pnlDifference: 0, idealized: row, constrained: row };
  await user.upload(input, new File([JSON.stringify(report)], "run.json", { type: "application/json" }));
  expect(await screen.findByText(/Custom history/)).toBeVisible();
  await user.upload(input, new File(["{}"], "bad.json", { type: "application/json" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("Cannot read");
  expect(screen.queryByRole("status")).toBeNull();
  expect(get).not.toHaveBeenCalled();
});

it("keeps the existing depth report's positive shortfall convention and cash breakdown", async () => {
  const user = userEvent.setup();
  render(<StrategyPaperReplay />);
  await user.click(screen.getByRole("button", { name: "SDK report" }));
  const report = {
    scenario: { symbol: "XYZ", mark: 105, reserved: 0 },
    assumptions: { latency: "00:00:00", participation: 1, queueAhead: 0, levels: 2 },
    idealProfit: 50, simulatedProfit: 24, shortfall: 26, availableCash: 1184,
    endingShares: 8, unsettled: 0,
    decisions: [{ signedFill: 8, fees: 0, tradingCost: 16, missedProfit: 10, decision: { shares: 10, reference: 100 } }]
  };
  await user.upload(screen.getByLabelText(/Open a USD paper comparison/),
    new File([JSON.stringify(report)], "depth.json", { type: "application/json" }));
  expect(await screen.findByRole("status")).toHaveTextContent(/Shortfall.*26\.00 USD/);
  expect(screen.getByText(/Available /)).toHaveTextContent("1,184.00 USD");
  expect(screen.queryByText(/unlimited size/)).toBeNull();
});
