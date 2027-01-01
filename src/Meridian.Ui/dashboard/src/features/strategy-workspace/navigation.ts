import { workspaceSearch, type ContextPatch } from "@/lib/strategy-investigation";
export { workspaceSearch, type ContextPatch } from "@/lib/strategy-investigation";
import type { ResearchExperiment } from "@/types";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";

export const sections = {
  overview: "Overview", rules: "Rules", backtest: "Backtest", explore: "Explore",
  robustness: "Robustness", experiments: "Experiments", history: "History", deploy: "Deploy", monitor: "Monitor"
} as const;
export type Section = keyof typeof sections;
export type Source = "builder" | "designer" | "engine" | "history";
export type Selection = { source: Source; strategyId: string; revision?: string };
export function openStrategy(selection: Selection, patch: ContextPatch = {}) {
  return routes.strategyLibrary + "?" + workspaceSearch(new URLSearchParams(), { ...selection, ...patch });
}

export function revisionPatch(revision: string): ContextPatch {
  return { revision, experimentId: null, attemptId: null, evidenceId: null, selectedRun: null,
    instrument: null, timestamp: null, compare: null };
}

export function experimentPatch(row: ResearchExperiment) {
  return { ...revisionPatch(row.definitionRevision), projectId: row.projectId, experimentId: row.experimentId,
    dataset: row.dataset.workingSetId, benchmark: row.assumptions.benchmarkSymbol ?? null,
    researchFrom: row.assumptions.from, researchTo: row.assumptions.to };
}

export function runPath(search: URLSearchParams, runId: string, compare?: string) {
  const params = workspaceSearch(search, { selectedRun: runId, compare: compare ?? null });
  // Promotions opens the detail review for runId and the comparison for compare.
  // Asking for both opens two different investigations at once.
  if (!compare) params.set("runId", runId);
  params.set("returnStrategy", "1");
  return routes.strategyPromotions + "?" + params;
}

export function handoff(search: URLSearchParams, route: string, extra: Record<string, string> = {}) {
  const params = workspaceSearch(search);
  params.set("returnStrategy", "1");
  for (const [key, value] of Object.entries(extra)) params.set(key, value);
  return route + "?" + params;
}
