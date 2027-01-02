import type { ResearchExperiment, StrategyBuilderSavedDefinition } from "@/types";
import type { BuilderData } from "./builder-data";
import type { ContextPatch } from "./navigation";

export const standalone: ContextPatch = { experimentId: null, attemptId: null, timestamp: null };

// This explains known limits before submission. Only the host can validate the
// definition digest and authorize a new evidence record at the time of the run.
export function recordingLimit(experiment: ResearchExperiment, saved: StrategyBuilderSavedDefinition | null | undefined, dirty: boolean) {
  if (!saved || saved.revision !== experiment.definitionRevision || saved.definitionId !== experiment.definitionId) {
    return "Only the current saved revision can record Builder evidence.";
  }
  if (dirty) return "Save or discard rule edits before recording Builder evidence.";
  if (experiment.assumptions.benchmarkSymbol) return "Builder evidence cannot retain a benchmark. Configure a separate experiment without one.";
  const original = saved.definition.parameters;
  if (Object.keys(experiment.parameters).length !== Object.keys(original).length ||
      Object.entries(experiment.parameters).some(([key, value]) => original[key] !== value)) {
    return "Save parameter changes as a rule revision before recording Builder evidence.";
  }
  return undefined;
}

interface ActionContext {
  data: BuilderData;
  section: string;
  params: URLSearchParams;
  href: (patch: ContextPatch) => string;
  readOnly: boolean;
  interactive: boolean;
  researchEdits: boolean;
  dirty: boolean;
  warnings: number;
}

// Commands navigate to the appropriate review or input surface. Only an explicit
// gesture inside that surface may submit a job or change a research record.
export function builderActions(context: ActionContext) {
  const { data, href, params, section, readOnly, interactive, researchEdits, dirty, warnings } = context;
  const { attempts, experiment, entry, project } = data;
  const create = readOnly ? undefined : href({ ...standalone, workspace: "experiments" });
  const evidenceId = experiment ? attempts.receipt.data?.evidenceId ?? experiment.sourceEvidenceId : entry?.record.evidenceId;
  const evidence = evidenceId ? href({ workspace: "history", evidenceId }) : undefined;
  function next() {
    if (researchEdits && create && (section !== "experiments" || experiment)) return { label: "Review edits", to: create };
    if (dirty && section !== "rules") return { label: "Review edits", to: href({ workspace: "rules" }) };
    if (experiment) {
      if (attempts.active && section !== "monitor") return { label: "Monitor attempt", to: href({ workspace: "monitor" }) };
      if (section !== "experiments") return { label: "Inspect experiment", to: href({ workspace: "experiments" }) };
      if (!evidence) return { label: attempts.result.data ? "Review result" : "Review inputs", to: href({ workspace: "overview" }) };
    }
    if (section === "overview" && warnings && params.get("inspector") !== "findings") {
      return { label: "Review findings", to: href({ inspector: "findings" }) };
    }
    if (interactive && section === "rules") return { label: "Run backtest", to: href({ workspace: "backtest" }) };
    if (evidence && section !== "history") return { label: "Inspect evidence", to: evidence };
    if (interactive && section !== "backtest") return { label: "Run backtest", to: href({ workspace: "backtest" }) };
    if (create && section !== "experiments") {
      return { label: !project ? "Create project" : project.archived ? "Review project" : "Create experiment", to: create };
    }
    if (section === "overview") return { label: "Check compatibility", to: href({ workspace: "deploy" }) };
    return { label: "Review strategy", to: href({ workspace: "overview" }) };
  }
  return { action: next(), create, evidence };
}
