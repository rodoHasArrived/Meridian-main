import { render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { PromotionEvaluationResult } from "@/types";
import { CrossEngineReproductionPanel } from "@/screens/trading-screen.cross-engine-reproduction-panel";
import { describeCrossEngineReproduction, MAX_LISTED_DIFFERENCES } from "@/screens/trading-screen.cross-engine-reproduction";

const evaluation = (crossEngineReproduction?: PromotionEvaluationResult["crossEngineReproduction"]) =>
  ({ runId: "run-1", found: true, ready: true, isEligible: true, crossEngineReproduction }) as unknown as PromotionEvaluationResult;

describe("cross-engine reproduction badge", () => {
  it("is absent before a run is evaluated", () => {
    expect(describeCrossEngineReproduction(null)).toBeNull();
  });

  it("reads a missing or not-checked reading as not checked", () => {
    expect(describeCrossEngineReproduction(evaluation())).toMatchObject({ label: "Not checked", tone: "outline" });
    expect(describeCrossEngineReproduction(evaluation({ status: "NotChecked", statement: "Not checked: the retained cross-engine reconciliations could not be read." })))
      .toMatchObject({ label: "Not checked", statement: "Not checked: the retained cross-engine reconciliations could not be read." });
  });

  it("names the engine a run reproduces in", () => {
    const badge = describeCrossEngineReproduction(evaluation({
      status: "Reproduces", statement: "Reproduces in NautilusTrader backtest engine within tolerance.", engine: "NautilusTrader backtest engine",
      recordedAt: "2026-12-01T12:00:00Z", differenceCount: 0, differences: []
    }))!;

    expect(badge).toMatchObject({ label: "Reproduces in NautilusTrader backtest engine", tone: "success", differences: [], moreDifferences: 0 });
  });

  it("lists the named differences and counts the rest", () => {
    const differences = Array.from({ length: MAX_LISTED_DIFFERENCES + 2 }, (_, index) => ({
      category: "FillPrice", subject: `order at bar ${index} (buy)`, left: "100.5", right: "101.2", attributedTo: index === 0 ? "fill_convention" : null
    }));
    const badge = describeCrossEngineReproduction(evaluation({
      status: "Differs", statement: "Differs from NautilusTrader backtest engine: …", engine: "NautilusTrader backtest engine",
      differenceCount: 9, differences
    }))!;

    expect(badge.label).toBe("Differs from NautilusTrader backtest engine");
    expect(badge.tone).toBe("warning");
    expect(badge.differences).toHaveLength(MAX_LISTED_DIFFERENCES);
    expect(badge.differences[0]).toBe("FillPrice: order at bar 0 (buy) (100.5 against 101.2), explained by fill_convention");
    expect(badge.moreDifferences).toBe(9 - MAX_LISTED_DIFFERENCES);
  });

  it("renders as evidence beside the gate", () => {
    render(<CrossEngineReproductionPanel evaluation={evaluation({
      status: "Differs", statement: "Differs from NautilusTrader backtest engine: FillPrice order at bar 2 (sell).",
      engine: "NautilusTrader backtest engine", differenceCount: 1,
      differences: [{ category: "FillPrice", subject: "order at bar 2 (sell)", left: "102.4", right: "101.7", attributedTo: null }]
    })} />);

    const panel = screen.getByRole("region", { name: "Cross-engine reproduction" });
    expect(within(panel).getByText("Differs from NautilusTrader backtest engine")).toBeVisible();
    expect(within(panel).getByRole("list", { name: "Differences between the engines" })).toHaveTextContent("FillPrice: order at bar 2 (sell) (102.4 against 101.7)");
    expect(panel).toHaveTextContent("Evidence only: it does not gate this promotion.");
  });
});
