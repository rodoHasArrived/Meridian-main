export const contextKeys = [
  "source", "strategyId", "revision", "workspace", "projectId", "experimentId", "attemptId", "evidenceId",
  "dataset", "researchFrom", "researchTo", "benchmark", "compare", "instrument", "timestamp", "inspector", "selectedRun"
] as const;
export type ContextPatch = Partial<Record<typeof contextKeys[number], string | null>>;

// Only portable research selectors cross into another tool. Never forward arbitrary search,
// account details, project text or private investigation notes.
export function workspaceSearch(input: URLSearchParams, patch: ContextPatch = {}) {
  const params = new URLSearchParams();
  for (const key of contextKeys) {
    const value = key in patch ? patch[key] : input.get(key);
    if (value) params.set(key, value);
  }
  return params;
}
