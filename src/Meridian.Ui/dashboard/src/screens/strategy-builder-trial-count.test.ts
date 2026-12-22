import { describe, expect, it } from "vitest";
import { describeTrialCount } from "@/screens/strategy-builder-trial-count";
import type { StrategyBuilderTrialSummary } from "@/types";

const summary = (patch: Partial<StrategyBuilderTrialSummary>): StrategyBuilderTrialSummary => ({
  definitionId: "weekly-dip", readable: true, distinctTrials: 0, unremembered: 0, notes: [], ...patch
});

describe("the count of variants tried on a saved definition", () => {
  it("tells a researcher with an unsaved definition that nothing is counting for them", () => {
    const view = describeTrialCount({ status: "unsaved" });
    expect(view.label).toBe("Runs already tried on this data (optional)");
    expect(view.hint).toMatch(/not saved, so nothing counts them for you/);
    expect(view.warning).toBe(false);
  });

  it("states the count and asks only for what it cannot know", () => {
    const view = describeTrialCount({ status: "ready", summary: summary({ distinctTrials: 37 }) });
    expect(view.label).toBe("Runs tried that Meridian has not counted (optional)");
    expect(view.hint).toMatch(/^37 distinct variants have been run against this saved definition\./);
    expect(view.hint).toMatch(/work in other tools, walk-forward training runs, and runs made before the definition was saved/);
    expect(describeTrialCount({ status: "ready", summary: summary({ distinctTrials: 1 }) }).hint).toMatch(/^1 distinct variant has been run/);
    expect(describeTrialCount({ status: "ready", summary: summary({ distinctTrials: 0 }) }).hint).toMatch(/^No variant has been run against this saved definition yet/);
  });

  it("never presents an unreadable count as zero", () => {
    const view = describeTrialCount({ status: "ready", summary: summary({ readable: false, distinctTrials: null }) });
    expect(view.warning).toBe(true);
    expect(view.hint).toMatch(/unknown, not zero/);
    expect(view.hint).not.toMatch(/No variant has been run/);
  });

  it("makes no claim about the number while it is loading or could not be fetched", () => {
    expect(describeTrialCount({ status: "loading" }).hint).toMatch(/^Variants run against this saved definition are counted and added automatically/);
    expect(describeTrialCount({ status: "unavailable" }).hint).toMatch(/^The count for this saved definition could not be loaded/);
    for (const state of [{ status: "loading" } as const, { status: "unavailable" } as const]) {
      expect(describeTrialCount(state).hint).not.toMatch(/\d/);
    }
  });

  it("says counting has stopped when the server no longer holds the definition", () => {
    const view = describeTrialCount({ status: "missing" });
    expect(view.warning).toBe(true);
    expect(view.hint).toMatch(/are not being counted\. Save it again/);
  });
});
