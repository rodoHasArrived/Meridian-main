import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import type { StrategyBuilderWalkForwardDiagnostics, StrategyBuilderWalkForwardEvidence, StrategyBuilderWalkForwardObservation } from "@/types";
import { WalkForwardAnalysis, WalkForwardResults } from "./strategy-builder-study-results";

const window: StrategyBuilderWalkForwardObservation = {
  index: 0, trainFrom: "2025-01-01", trainTo: "2025-01-31", testFrom: "2025-02-01", testTo: "2025-02-28",
  selectedParameters: {}, trainRunsFailed: 0, trainObjective: 30, testObjective: 12,
  tradingDays: 20, netPnl: 12, ruleContribution: 5, status: "Measured", result: 5, withoutWindow: null
};

const saved: StrategyBuilderWalkForwardEvidence = {
  trainingDays: 31, testDays: 28, stepDays: 0, anchoredTraining: true, objective: "NetPnl",
  parameters: [], windows: 1, windowsScored: 1, outOfSampleClosedTrades: 0,
  outOfSampleNetPnl: 12, outOfSampleRuleContribution: 5, meanTrainObjective: 30, meanTestObjective: 12
};

describe("Walk-forward coverage", () => {
  it("reports a missing baseline separately from a measured zero and keeps matched objective scores", () => {
    const diagnostics: StrategyBuilderWalkForwardDiagnostics = {
      basis: "RuleContribution", datasetIdentity: null, complete: false, measuredWindows: 1, positiveWindows: 0, pairedObjectives: 2,
      total: null, strongestIndex: null, withoutStrongest: null, dependsOnStrongest: false,
      windows: [
        { ...window, ruleContribution: 0, result: 0 },
        { ...window, index: 1, trainTo: "2025-02-28", testFrom: "2025-03-01", testTo: "2025-03-28",
          ruleContribution: null, status: "MissingBaseline", result: null }
      ]
    };
    render(<WalkForwardResults stale result={{
      validation: { isRunnable: true, diagnostics: [] }, objective: "NetPnl", diagnostics, windows: diagnostics.windows,
      meanTrainObjective: 30, meanTestObjective: 12, outOfSampleNetPnl: 24, outOfSampleRuleContribution: 0, outOfSampleClosedTrades: 0
    }} />);
    const coverage = screen.getByRole("region", { name: "Test window coverage" });
    expect(coverage).toHaveTextContent("1 of 2 windows measured · 0 positive");
    expect(coverage).toHaveTextContent("Incomplete coverage");
    expect(coverage).toHaveTextContent("No sealed dataset identity recorded");
    expect(coverage).not.toHaveTextContent("Without the strongest");
    expect(screen.getByRole("region", { name: "Training against out of sample" })).toHaveTextContent("2 of 2 windows");
    const rows = within(screen.getByRole("table", { name: "Walk-forward windows" })).getAllByRole("row");
    expect(rows[1]).toHaveTextContent("0.00");
    expect(rows[2]).toHaveTextContent("Rules-off baseline missing");
    expect(rows[2]).not.toHaveTextContent(/\b0\.00\b/);
  });

  it("retains the old figures without inferring coverage, selected values or an omission result", () => {
    render(<WalkForwardAnalysis result={saved} />);
    expect(screen.getByText(/Recorded net P&L/)).toHaveTextContent("Recorded net P&L +12.00 · Rule contribution +5.00");
    expect(screen.getByText(/lacks per-window evidence/)).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("uses the net basis for buy-and-hold and pages matched scores independently of the full-run totals", async () => {
    const user = userEvent.setup();
    const windows = Array.from({ length: 13 }, (_, index) => {
      const day = String(index + 2).padStart(2, "0");
      return {
        ...window, index, trainTo: `2025-02-${String(index + 1).padStart(2, "0")}`, testFrom: `2025-02-${day}`,
        testTo: `2025-02-${day}`, tradingDays: 1, ruleContribution: null, result: 12, withoutWindow: 144
      };
    });
    render(<WalkForwardAnalysis result={{
      ...saved, windows: 13, windowsScored: 13, testDays: 1, trainingDays: 32, objective: "RuleContribution",
      outOfSampleNetPnl: 156, outOfSampleRuleContribution: null, diagnostics: {
        windows, basis: "NetPnl", datasetIdentity: null, complete: true, measuredWindows: 13, positiveWindows: 13,
        pairedObjectives: 13, total: 156, strongestIndex: 0, withoutStrongest: 144, dependsOnStrongest: false
      }
    }} />);
    const chart = () => screen.getByRole("table", { name: "Net P&L by window, training against test" });
    expect(chart()).not.toHaveTextContent("2025-02-14");
    await user.click(screen.getByRole("button", { name: "Next score pairs" }));
    expect(chart()).toHaveTextContent("2025-02-14");
    expect(screen.getByRole("button", { name: "Next score pairs" })).toBeDisabled();
    expect(screen.getByRole("region", { name: "Test window coverage" })).toHaveTextContent("Total +156.00.");
    await user.click(screen.getByRole("button", { name: "Previous score pairs" }));
    expect(chart()).toHaveTextContent("2025-02-02");
  });
});
