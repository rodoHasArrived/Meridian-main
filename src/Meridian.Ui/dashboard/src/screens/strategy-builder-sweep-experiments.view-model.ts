// Pure logic for reopening the parameter sweeps kept for a saved definition: reading a kept sweep
// back into the shape the live sweep's heatmap and assessments already use, what to say about its
// dataset and luck checks, and a side-by-side comparison of two of them. Nothing here touches
// React, the DOM or the network.
import { formatCount, formatRatioAsPercent, formatTimestamp } from "@/lib/format";
import type {
  StrategyBuilderSweepExperiment,
  StrategyBuilderSweepExperimentSummary,
  StrategyBuilderSweepResponse
} from "@/types";
import {
  buildSweepGrid,
  buildSweepRows,
  describeOverfitting,
  describeSelection,
  describeStability,
  formatObjective,
  formatParameterSet,
  formatParameterValue,
  objectiveLabel,
  SELECTION_CONFIDENCE,
  type SelectionView,
  type SweepGrid
} from "@/screens/strategy-builder-studies.view-model";

/** Dataset identity of a sweep that was not pinned to one verified sealed dataset. */
export const UNPINNED_DATASET = "unpinned";

/** Most kept sweeps compared at once. */
export const MAX_COMPARED_EXPERIMENTS = 2;

const NOT_COMPUTED = "Not computed";

/** A kept sweep in the shape the live sweep's rows, grid and assessments are built from. */
export function experimentAsSweep(
  experiment: StrategyBuilderSweepExperiment
): Pick<StrategyBuilderSweepResponse, "objective" | "runs" | "bestRun" | "selection" | "stability" | "overfitting"> {
  return {
    objective: experiment.objective,
    runs: experiment.runs,
    bestRun: experiment.bestRun ?? null,
    selection: experiment.selection ?? null,
    stability: experiment.stability ?? null,
    overfitting: experiment.overfitting ?? null
  };
}

/** The objective by two parameters, or null unless exactly two were varied. */
export function buildExperimentGrid(experiment: StrategyBuilderSweepExperiment): SweepGrid | null {
  return buildSweepGrid(buildSweepRows(experiment));
}

/** One sentence on the dataset the sweep read. */
export function describeExperimentDataset(experiment: Pick<StrategyBuilderSweepExperiment, "datasetIdentity" | "workingSetId">): string {
  if (!experiment.datasetIdentity || experiment.datasetIdentity === UNPINNED_DATASET) {
    return experiment.workingSetId
      ? `Unpinned: the runs did not all verify one sealed dataset of working set ${experiment.workingSetId}. A rerun may read different history.`
      : "Unpinned: the sweep read stored history as it stood, not a sealed working set. A rerun may read revised history.";
  }
  return `Sealed dataset ${experiment.datasetIdentity}${experiment.workingSetId ? ` (working set ${experiment.workingSetId})` : ""}.`;
}

/** What a kept sweep's luck and stability checks say, ready to annotate its heatmap. */
export interface ExperimentAnnotations {
  /** One sentence on the runs one step from the best; null when no parameter had a neighbour. */
  stability: string | null;
  /** The deflated Sharpe ratio as a probability, or "Not computed". */
  deflatedSharpe: string;
  deflatedTone: "neutral" | "success" | "warning";
  selection: SelectionView | null;
  overfitting: SelectionView | null;
}

export function annotateExperiment(experiment: StrategyBuilderSweepExperiment): ExperimentAnnotations {
  const deflated = experiment.selection?.deflatedSharpe;
  const hasDeflated = typeof deflated === "number";
  return {
    stability: describeStability(experiment.stability),
    deflatedSharpe: hasDeflated ? probability(deflated) : NOT_COMPUTED,
    deflatedTone: !hasDeflated ? "neutral" : deflated >= SELECTION_CONFIDENCE && !experiment.selection?.earlierCountUnreadable ? "success" : "warning",
    selection: describeSelection(experiment.selection),
    overfitting: describeOverfitting(experiment.overfitting)
  };
}

/** A kept sweep as one line in the list, e.g. "Rule contribution over threshold × size, 4 combinations". */
export function describeExperimentSummary(summary: StrategyBuilderSweepExperimentSummary): string {
  const axes = summary.parameters.map((range) => range.name).join(" × ") || "the definition as it is";
  return `${objectiveLabel(summary.objective)} over ${axes}, ${formatCount(summary.combinations)} ${summary.combinations === 1 ? "combination" : "combinations"}`;
}

/**
 * Why two kept sweeps cannot be set side by side, or null when they can. Only sweeps of the same
 * saved definition are compared.
 */
export function compareBlocker(experiments: readonly StrategyBuilderSweepExperiment[]): string | null {
  if (experiments.length !== MAX_COMPARED_EXPERIMENTS) return `Choose ${MAX_COMPARED_EXPERIMENTS} kept sweeps to compare.`;
  const [left, right] = experiments as [StrategyBuilderSweepExperiment, StrategyBuilderSweepExperiment];
  if (left.definitionId !== right.definitionId) return "Only sweeps of the same saved definition can be compared.";
  return null;
}

export interface ExperimentComparisonRow {
  id: string;
  label: string;
  left: string;
  right: string;
  /** True when the two sweeps differ on this line. */
  differs: boolean;
}

/** Two kept sweeps of one definition, line by line. */
export function buildExperimentComparison(
  left: StrategyBuilderSweepExperiment,
  right: StrategyBuilderSweepExperiment
): ExperimentComparisonRow[] {
  const lines: Array<[string, string, (experiment: StrategyBuilderSweepExperiment) => string]> = [
    ["created", "Kept", (experiment) => formatTimestamp(experiment.createdAt)],
    ["revision", "Definition revision", (experiment) => experiment.definitionRevision.slice(0, 12)],
    ["window", "Window", (experiment) => `${experiment.assumptions.from} to ${experiment.assumptions.to}`],
    ["dataset", "Dataset", (experiment) => experiment.datasetIdentity === UNPINNED_DATASET ? "Unpinned" : experiment.datasetIdentity],
    ["objective", "Ranked by", (experiment) => objectiveLabel(experiment.objective)],
    ["axes", "Values tried", (experiment) => experiment.parameters
      .map((range) => `${range.name}: ${range.values.map(formatParameterValue).join(", ")}`).join("; ") || "None"],
    ["combinations", "Combinations", (experiment) => {
      const failed = experiment.runs.filter((run) => !run.summary).length;
      return `${formatCount(experiment.runs.length)}${failed > 0 ? ` (${formatCount(failed)} failed)` : ""}`;
    }],
    ["best", "Best combination", (experiment) => {
      const best = bestRun(experiment);
      return best ? formatParameterSet(best.parameters) || "Definition as it is" : "None ranked";
    }],
    ["bestObjective", "Best objective", (experiment) => formatObjective(experiment.objective, bestRun(experiment)?.objective ?? null)],
    ["deflated", "Chance the best Sharpe beats luck (deflated)", (experiment) => annotateExperiment(experiment).deflatedSharpe],
    ["overfitting", "Chosen run at or below the median elsewhere", (experiment) =>
      typeof experiment.overfitting?.probabilityOfOverfitting === "number" ? probability(experiment.overfitting.probabilityOfOverfitting) : NOT_COMPUTED],
    ["retention", "Weakest neighbour's share of the best", (experiment) =>
      typeof experiment.stability?.worstRetention === "number"
        ? formatRatioAsPercent(experiment.stability.worstRetention, { maximumFractionDigits: 0 })
        : NOT_COMPUTED],
    ["trials", "Variants on record", (experiment) => typeof experiment.trials.distinctTrialsOnRecord === "number"
      ? formatCount(experiment.trials.distinctTrialsOnRecord)
      : "Unknown: the count could not be read"]
  ];
  return lines.map(([id, label, read]) => {
    const leftText = read(left);
    const rightText = read(right);
    return { id, label, left: leftText, right: rightText, differs: leftText !== rightText };
  });
}

function bestRun(experiment: StrategyBuilderSweepExperiment) {
  return typeof experiment.bestRun === "number" ? experiment.runs[experiment.bestRun] ?? null : null;
}

function probability(value: number): string {
  return formatRatioAsPercent(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
}

/** The best objective of a kept sweep's headline, in the unit of what it measures. */
export function formatSummaryBest(summary: StrategyBuilderSweepExperimentSummary): string {
  return typeof summary.bestObjective === "number" ? formatObjective(summary.objective, summary.bestObjective) : "None ranked";
}

/** The deflated Sharpe ratio of a kept sweep's headline. */
export function formatSummaryDeflated(summary: StrategyBuilderSweepExperimentSummary): string {
  return typeof summary.deflatedSharpe === "number" ? probability(summary.deflatedSharpe) : NOT_COMPUTED;
}
