import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import {
  RunExecutionAssumptionsPanel,
  buildExecutionAssumptionRows,
  humanizeEnumName
} from "@/components/meridian/run-execution-assumptions-panel";
import type { StrategyRunExecutionAssumptions } from "@/types/workstation-6";

const quantLabDefaults: StrategyRunExecutionAssumptions = {
  origin: "Recorded",
  executionModel: "Auto",
  fillTiming: "NextBar",
  fillConservatism: "Conservative",
  commissionKind: "PerShare",
  commissionRate: 0.005,
  commissionMinimum: 1,
  commissionMaximum: null,
  slippageBasisPoints: 5,
  maxParticipationRate: 0,
  marketImpactCoefficient: 0.1,
  adjustForCorporateActions: true,
  delistingPolicy: "LiquidateAtLastPrice",
  delistingHaircutPercent: 0,
  delistingGraceDays: 5,
  riskFreeRate: 0.04,
  annualMarginRate: 0,
  annualShortRebateRate: 0
};

describe("RunExecutionAssumptionsPanel", () => {
  it("shows commission, slippage, and fill timing for a recorded run", () => {
    render(<RunExecutionAssumptionsPanel assumptions={quantLabDefaults} />);

    expect(screen.getByRole("region", { name: "Run assumptions" })).toHaveTextContent("Recorded with run");
    expect(screen.getByTestId("run-assumption-commission")).toHaveTextContent("$0.005 per share, $1.00 minimum");
    expect(screen.getByTestId("run-assumption-commission")).not.toHaveTextContent("maximum");
    expect(screen.getByTestId("run-assumption-slippage")).toHaveTextContent("5 bps");
    expect(screen.getByTestId("run-assumption-fill-timing")).toHaveTextContent("Next bar, conservative limit and stop fills");
  });

  it("makes a zero-cost Designer-style run visibly different from the defaults", () => {
    const designerRows = buildExecutionAssumptionRows({
      ...quantLabDefaults,
      slippageBasisPoints: 0,
      commissionKind: "Free"
    });

    expect(designerRows.find((row) => row.id === "slippage")?.value).toBe("0 bps");
    expect(designerRows.find((row) => row.id === "commission")?.value).toBe("None");
  });

  it("says how bar fills scale the stated slippage", () => {
    const slippage = (overrides: Partial<StrategyRunExecutionAssumptions>) =>
      buildExecutionAssumptionRows({ ...quantLabDefaults, ...overrides }).find((row) => row.id === "slippage")?.value;

    expect(slippage({ slippageVolatilityMultiplier: 50 })).toBe("5 bps stated; 10 bps on a bar with a 2% range (multiplier 50)");
    expect(slippage({ slippageVolatilityMultiplier: 0 })).toBe("5 bps, not scaled by bar range");
    expect(slippage({ slippageVolatilityMultiplier: 50, executionModel: "MarketImpact" })).toBe("5 bps");
    expect(slippage({ slippageVolatilityMultiplier: 50, slippageBasisPoints: 0 })).toBe("0 bps");
  });

  it("names the broker fee schedule and pinned version a run was charged with", () => {
    const rows = buildExecutionAssumptionRows({
      ...quantLabDefaults,
      commissionKind: "BrokerSchedule",
      commissionScheduleId: "lean.interactive-brokers.fixed",
      commissionScheduleVersion: "lean-0ab297a8e6fe"
    });

    expect(rows.find((row) => row.id === "commission")?.value)
      .toBe("Broker fee schedule lean.interactive-brokers.fixed (version lean-0ab297a8e6fe)");
  });

  it("names the preset and version a run used", () => {
    render(<RunExecutionAssumptionsPanel
      assumptions={{ ...quantLabDefaults, costPreset: { presetId: "default-us-equities", name: "Default US equities", version: 2 } }} />);

    expect(screen.getByTestId("run-assumption-preset")).toHaveTextContent("Preset: Default US equities (version 2)");
  });

  it("omits the preset line when the run was not launched from a preset", () => {
    render(<RunExecutionAssumptionsPanel assumptions={quantLabDefaults} />);

    expect(screen.queryByTestId("run-assumption-preset")).toBeNull();
  });

  it("labels assumptions derived from the stored request", () => {
    render(<RunExecutionAssumptionsPanel assumptions={{ ...quantLabDefaults, origin: "DerivedFromRequest" }} />);

    expect(screen.getByRole("region", { name: "Run assumptions" })).toHaveTextContent("From stored request");
  });

  it("states that nothing was recorded instead of showing defaults", () => {
    render(<RunExecutionAssumptionsPanel assumptions={null} />);

    expect(screen.getByRole("status")).toHaveTextContent("No cost or fill assumptions were recorded for this run.");
    expect(screen.queryByTestId("run-assumption-slippage")).toBeNull();
  });

  it("humanizes .NET enum names", () => {
    expect(humanizeEnumName("LiquidateAtLastPrice")).toBe("Liquidate at last price");
    expect(humanizeEnumName("")).toBe("Not recorded");
  });
});
