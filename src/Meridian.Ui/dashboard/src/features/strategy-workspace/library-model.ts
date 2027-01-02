import type {
  ResearchExperiment, ResearchProject, StrategyBuilderDefinitionSummary, StrategyBuilderResearchFile,
  StrategyDesignDocument, StrategyDesignDraftSummary
} from "@/types";
import { newest, researchOnly, runRevision, runtime, type EngineDefinition, type RetainedRun } from "./catalog";
import type { ContextPatch, Selection } from "./navigation";
import { resultFindings } from "./findings";
import { formatEnumLabel } from "@/lib/display-labels";

export const fields = {
  name: "Strategy", description: "Description", type: "Strategy type", route: "Authoring route",
  lifecycle: "Lifecycle", revision: "Revision", asset: "Asset class", symbols: "Instruments",
  research: "Research status", compatibility: "Compatibility", paper: "Paper status", live: "Live status",
  backtest: "Last backtest", activity: "Last activity", freshness: "Data freshness", blockers: "Outstanding blockers",
  tags: "Tags", archive: "Project archive"
};
export type Field = keyof typeof fields;
export type Row = Selection & Record<Exclude<Field, "revision">, string> & { revisions: string[]; runId?: string; result?: ContextPatch; review?: ContextPatch };
export const fieldNames = Object.keys(fields) as Field[];

export function short(id?: string | null) {
  return id && id.length > 18 ? id.slice(0, 10) + "…" + id.slice(-4) : id || "Unknown";
}

export function words(text?: string | null) {
  return formatEnumLabel(text ?? "", "Unknown");
}

export function findings(file: StrategyBuilderResearchFile) {
  return file.review.requirements.filter(item => ["ReviewRequired", "Missing", "Stale"].includes(item.status));
}

export function engineRoute(definition: EngineDefinition) {
  switch (definition.type) {
    case "VisualDesigner": return "Designer template";
    case "QuantScript": return "QuantScript";
    case "CoveredCall": return "Covered call";
    default: return "Code";
  }
}

const unknown = {
  description: "", asset: "Unknown", symbols: "", research: "Unknown", compatibility: "Unknown",
  paper: "Unknown", live: "Unknown", backtest: "", activity: "", freshness: "Unknown",
  blockers: "", tags: "", archive: "Not applicable", revisions: []
};

export function engineRow(definition: EngineDefinition): Row {
  return {
    ...unknown, source: "engine", strategyId: definition.strategyId, revision: definition.version,
    name: definition.name, description: definition.description, type: words(definition.type),
    route: engineRoute(definition), lifecycle: "Registered", symbols: definition.assetUniverse.join(", "),
    asset: [...new Set(definition.requiredDataInputs.map(item => item.assetClass).filter(Boolean))].join(", ") || "Unknown",
    compatibility: definition.supportedModes.map(words).join(", ") || "Unknown"
  };
}

export function designerRow(draft: StrategyDesignDraftSummary, document?: StrategyDesignDocument): Row {
  return {
    ...unknown, source: "designer", strategyId: draft.documentId, name: draft.name, type: "Cell design",
    route: "Designer", revision: draft.revision ?? undefined, lifecycle: "Draft", activity: draft.updatedAt,
    description: document?.description ?? "", symbols: document?.universe.join(", ") ?? "",
    research: draft.validationSummary, compatibility: "Check template"
  };
}

export function runRow(runs: RetainedRun[]): Row {
  const run = runs[0]!;
  const backtest = newest(runs.filter(row => row.mode === "Backtest"), row => row.startedAt)[0];
  const live = runs.find(row => row.mode === "Live");
  const paper = runs.find(row => row.mode === "Paper");
  const lifecycle = run.status === "Paused" ? "Paused" : run.status === "Failed" ? "Failed"
    : researchOnly(run) ? "Research only"
    : run.mode === "Paper" && run.promotion?.state === "CandidateForLive" ? "Live review"
    : run.mode !== "Backtest" ? run.mode + " " + runtime(run).toLowerCase()
    : run.promotion?.state === "CandidateForPaper" ? "Paper preparation" : "Research";
  return {
    ...unknown, source: "history", strategyId: run.strategyId, name: run.strategyName, runId: run.runId,
    revision: runRevision(run) ?? undefined, revisions: runs.flatMap(row => runRevision(row) ?? []),
    type: words(run.engine), route: researchOnly(run) ? "Builder publication" : "Run history",
    result: backtest ? { workspace: "history", selectedRun: backtest.runId, revision: runRevision(backtest) } : undefined,
    lifecycle, research: backtest?.status ?? "Unknown", backtest: backtest?.startedAt ?? "",
    compatibility: researchOnly(run) ? "Research only" : "Review run",
    paper: runtime(paper), live: runtime(live), activity: run.lastUpdatedAt,
    freshness: paper?.paperStatus?.lastMarketEventAt ?? "Unknown",
    blockers: run.promotion?.requiresReview ? run.promotion.reason : ""
  };
}

export function builderRow(definition: Pick<StrategyBuilderDefinitionSummary,
  "definitionId" | "revision" | "updatedAt" | "name" | "description" | "symbols">, linked: ResearchProject[],
  file?: StrategyBuilderResearchFile, experiments: ResearchExperiment[] = []): Row {
  const review = file?.currentRevision === definition.revision ? file : undefined;
  const evidence = (file?.evidence ?? []).map(entry => entry.record);
  const timestamps = [definition.updatedAt, ...linked.map(p => p.updatedAt), ...experiments.map(e => e.createdAt),
    ...evidence.map(e => e.recordedAt), ...(file?.thesisHistory ?? []).map(t => t.recordedAt)];
  const last = newest(evidence.filter(item => item.backtest), item => item.recordedAt)[0];
  const recorded = evidence.find(e => e.definitionRevision === definition.revision && e.backtest);
  const blockers = [...review ? findings(review).map(item => item.title) : [], ...resultFindings(recorded)];
  return {
    ...unknown, source: "builder", strategyId: definition.definitionId, name: definition.name || definition.definitionId,
    description: definition.description, type: "Rule definition", route: "Builder", revision: definition.revision,
    revisions: [...experiments.map(e => e.definitionRevision), ...evidence.map(e => e.definitionRevision)],
    symbols: definition.symbols.join(", "), lifecycle: "Research only", compatibility: "Research only",
    research: review ? words(review.review.outcome) : "Unknown", blockers: blockers.join(" · "),
    result: last ? { workspace: "history", revision: last.definitionRevision, evidenceId: last.evidenceId, timestamp: last.recordedAt } : undefined,
    activity: newest(timestamps, value => value)[0]!, backtest: last?.recordedAt ?? "",
    tags: [...new Set(linked.flatMap(project => project.tags))].join(", "),
    archive: !linked.length ? "Unlinked" : linked.every(p => p.archived) ? "Archived"
      : linked.some(p => p.archived) ? "Active and archived" : "Active"
  };
}

export type Filters = Partial<Record<Field, string>>;

export function filterRows(rows: Row[], search: string, filters: Filters, sort: Field, descending: boolean) {
  const terms = search.toLowerCase().trim().split(/\s+/);
  return rows.filter(row => {
    const all = [row.strategyId, ...fieldNames.map(field => row[field]), ...row.revisions].join(" ").toLowerCase();
    return terms.every(term => all.includes(term)) && fieldNames.every(field => {
      const query = filters[field]?.trim().toLowerCase();
      const value = field === "revision" ? [row.revision, ...row.revisions].join(" ") : row[field];
      return !query || (value || "Unknown").toLowerCase().includes(query);
    });
  }).sort((a, b) => {
    const left = a[sort], right = b[sort];
    if (!left || !right) return Number(!left) - Number(!right);
    if (sort === "freshness" && (left === "Unknown" || right === "Unknown")) return Number(left === "Unknown") - Number(right === "Unknown");
    const order = sort === "backtest" || sort === "activity" || (sort === "freshness" && Number.isFinite(Date.parse(left)) && Number.isFinite(Date.parse(right))) ? Date.parse(left) - Date.parse(right)
      : left.localeCompare(right, undefined, { numeric: true });
    return descending ? -order : order;
  });
}
