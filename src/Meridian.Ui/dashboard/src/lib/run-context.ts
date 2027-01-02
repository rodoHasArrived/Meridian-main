import { workspaceSearch } from "./strategy-investigation";
import { WORKSTATION_ROUTE_CATALOG as routes } from "./workspace";

// Preserve only navigation identifiers. Financial state always comes from scoped reads.
export function runContext(search: string | URLSearchParams) {
  const input = new URLSearchParams(search);
  const context = new URLSearchParams();
  if (input.get("returnStrategy") === "1" && input.has("strategyId")) {
    context.set("returnStrategy", "1");
    workspaceSearch(input).forEach((value, key) => context.set(key, value));
  }
  for (const key of ["diff", "compare", "runId", "baseRunId", "comparisonRunId", "origin", "symbol", "fillId", "section", "fundAccountId", "from", "to", "date", "asOf", "strategyRun", "strategyRunSearch", "modeFilter"]) {
    const value = input.get(key);
    if (value) context.set(key, value);
  }
  return context;
}

export function investigationPath(runId: string, search: string | URLSearchParams = "") {
  const context = runContext(search);
  if (context.get("runId") !== runId) clearRunSelection(context);
  context.set("runId", runId);
  return routes.portfolioAttribution + "?" + context;
}

export function clearRunSelection(context: URLSearchParams) {
  for (const key of ["symbol", "fillId", "section"]) context.delete(key);
}

export function researchPath(search: URLSearchParams) {
  const context = runContext(search);
  clearRunSelection(context);
  const origin = context.get("origin");
  context.delete("origin");
  context.delete("runId");
  const route = origin === "library" || context.has("comparisonRunId") ? routes.strategyPromotions
    : origin === "portfolio" ? routes.portfolioAttribution : routes.strategy;
  return route + (context.size ? "?" + context : "");
}
