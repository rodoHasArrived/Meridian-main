import { describe, expect, it } from "vitest";
import { buildCommandPaletteViewModel } from "@/components/meridian/command-palette.view-model";
import { WORKSTATION_SEARCH_FEATURES } from "@/lib/workstation-features";
import { WORKSTATION_TASK_WORDS, findTaskFeatureIds } from "@/lib/workstation-task-words";
import { PORTFOLIO_LOSS_STUDY_SECTION_ID } from "@/screens/portfolio-loss-study.form";
import { RISK_STUDY_QUERY_KEY } from "@/screens/portfolio-risk-study-key";
import { PORTFOLIO_SCENARIO_SECTION_ID } from "@/screens/portfolio-scenario.form";

const results = (query: string) => buildCommandPaletteViewModel("/", undefined, {}, query).filteredItems;

describe("command palette task words", () => {
  it.each([
    ["why did my portfolio change", "route:portfolio-attribution"],
    ["what do I owe", "route:portfolio-obligations"],
    ["is my data good", "route:data-assurance"],
    ["is my data any good?", "route:data-assurance"],
    ["connect my broker", "route:settings-providers"],
    ["close the month", "route:accounting-operations-continuity"],
    ["closing the books", "route:accounting-operations-continuity"],
    ["compare two backtests", "route:strategy-promotions"],
    ["what could I lose", "route:portfolio-loss-study"],
    ["what's blocked", "route:operational-readiness"],
    ["what is blocked", "route:operational-readiness"],
    ["where did this number come from", "route:reporting-evidence"]
  ])("answers %s first with %s", (query, id) => {
    expect(results(query)[0]?.id).toBe(id);
  });

  it("finds reconciliation from the verb in any form", () => {
    for (const query of ["reconcile", "reconciling"]) {
      expect(results(query).map((item) => item.id), query).toContain("route:accounting-reconciliation");
    }
  });

  it("keeps every direct match ahead of the added answers, in the order it had", () => {
    const direct = results("evidence").map((item) => item.id);
    expect(findTaskFeatureIds("evidence")).toEqual([]);
    expect(direct.length).toBeGreaterThan(3);

    const mixed = results("reconcile");
    const answers = new Set(findTaskFeatureIds("reconcile").map((id) => `route:${id}`));
    const lastDirect = mixed.map((item) => item.description.toLowerCase().includes("reconcile") && !answers.has(item.id)).lastIndexOf(true);
    const added = mixed.findIndex((item) => item.id === "route:accounting-statement-import");
    expect(added).toBeGreaterThan(lastDirect);
  });

  it("adds nothing for words that only share part of a phrase", () => {
    for (const query of ["data", "portfolio", "AAPL", "month", "close", "zzz unknown words", ""]) {
      expect(findTaskFeatureIds(query), query).toEqual([]);
    }
    expect(results("zzz unknown words")).toEqual([]);
  });

  it("names only pages the palette offers", () => {
    const offered = new Set(WORKSTATION_SEARCH_FEATURES.map((feature) => feature.id));
    for (const { featureIds } of WORKSTATION_TASK_WORDS) {
      for (const id of featureIds) expect(offered, id).toContain(id);
    }
  });

  it("links the portfolio studies to the sections the Portfolio page opens", () => {
    const route = (id: string) => WORKSTATION_SEARCH_FEATURES.find((feature) => feature.id === id)?.route;
    for (const [id, section] of [["portfolio-loss-study", PORTFOLIO_LOSS_STUDY_SECTION_ID], ["portfolio-scenario", PORTFOLIO_SCENARIO_SECTION_ID]] as const) {
      expect(route(id)).toBe(`/portfolio?${RISK_STUDY_QUERY_KEY}=${section}#${section}`);
    }
  });
});

describe("page names", () => {
  it("gives every sidebar and palette page a name no other page uses", () => {
    const labels = WORKSTATION_SEARCH_FEATURES.map((feature) => feature.paletteLabel ?? feature.label);
    expect(labels.filter((label, index) => labels.indexOf(label) !== index)).toEqual([]);
    expect(labels).toContain("Margin control");
  });
});
