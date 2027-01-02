import type { StrategyRunSummary, StrategyRunPromotionState } from "@/types";
import { apiGetJson } from "@/lib/api/http-client";
import { STRATEGY_ENGINE_API_ENDPOINTS, workstationRunHistoryEndpoint } from "@/lib/workstation-endpoints";
import { listResearchExperiments, listResearchProjects } from "@/lib/api/research-projects.api";
import { authoritative, pages, verify } from "./resource";

// Read projections of StrategyEngineContracts.cs and StrategyRunReadModels.cs.
// A registry version, a Designer document revision and a run hash are distinct identities.
export interface EngineDefinition {
  strategyId: string;
  version: string;
  name: string;
  description: string;
  type: string;
  source: string;
  supportedModes: string[];
  assetUniverse: string[];
  requiredDataInputs: Array<{ dependencyId: string; kind: string; description: string; assetClass?: string | null; missingDataPolicy: string }>;
  parameterSchema: Array<{ name: string; defaultValue: string | null; currentValue?: string | null }>;
}

export interface RetainedRun extends StrategyRunSummary {
  strategyVersionSha256?: string | null;
  promotion?: {
    state: StrategyRunPromotionState;
    reason: string;
    approvalStatus?: string | null;
    suggestedNextMode?: string | null;
    requiresReview: boolean;
  } | null;
  liveStatus?: { isSessionActive: boolean; lastBrokerPollAt: string | null } | null;
  paperStatus?: { isActive: boolean; lastMarketEventAt: string | null } | null;
}

export function registry(signal: AbortSignal) {
  return apiGetJson<EngineDefinition[]>(STRATEGY_ENGINE_API_ENDPOINTS.definitions, authoritative(signal));
}

export async function history(signal: AbortSignal, account?: string | null, strategyId?: string) {
  const runs = await apiGetJson<RetainedRun[]>(workstationRunHistoryEndpoint({ limit: 500, strategyId }), authoritative(signal));
  return newest(runs.filter(run => !account || run.fundAccountId === account), run => run.lastUpdatedAt);
}

export function projects(signal: AbortSignal) {
  return pages(offset => listResearchProjects({ includeArchived: true, offset, limit: 100 }, { signal }), signal);
}

export async function experiments(id: string, signal: AbortSignal) {
  const rows = await pages(offset => listResearchExperiments(id, { offset, limit: 100 }, { signal }), signal);
  verify(rows.every(row => row.projectId === id));
  return newest(rows, row => row.createdAt);
}

export function newest<T>(rows: T[], time: (row: T) => string) {
  return [...rows].sort((a, b) => Date.parse(time(b)) - Date.parse(time(a)));
}

export function runRevision(run: RetainedRun) {
  return run.strategyVersionSha256 || run.parameters?.["strategyBuilder.definitionRevision"] || null;
}

export function researchOnly(run: RetainedRun) {
  // StrategyRunEntry.IsResearchOnly reserves this namespace even for a missing publication.
  return run.strategyId.startsWith("composed-research-");
}

export function runtime(run?: RetainedRun) {
  if (!run) return "Unknown";
  if (run.status === "Paused") return "Paused";
  if (run.status !== "Running") return run.status;
  const active = run.mode === "Paper" ? run.paperStatus?.isActive : run.liveStatus?.isSessionActive;
  return active === false ? "Recorded running · inactive session" : active ? "Running" : "Recorded running · activity unverified";
}
