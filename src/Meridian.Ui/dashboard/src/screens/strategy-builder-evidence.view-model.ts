// Decisions and wording for the Strategy Builder's retained research: which request a "Record"
// button sends, why it cannot be sent, and how a record, a re-run and the readiness review read.
// Pure; state lives in `useStrategyBuilderEvidence`.
import { formatDecimal, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderEvidenceApplicability,
  StrategyBuilderEvidenceEntry,
  StrategyBuilderEvidenceKind,
  StrategyBuilderObjective,
  StrategyBuilderParameterRange,
  StrategyBuilderReadinessOutcome,
  StrategyBuilderReadinessStatus,
  StrategyBuilderRecordEvidenceRequest,
  StrategyBuilderReproductionCheck,
  StrategyBuilderSourceEvidence,
  StrategyBuilderThesis
} from "@/types";
import { NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import { formatBasisPoints, objectiveLabel, reviewAmount } from "@/screens/strategy-builder-studies.view-model";

export const SAVE_FIRST_EMPTY_STATE = "Save the definition to keep research for it.";
export const DIRTY_RECORD_REASON = "Save your changes first: evidence is recorded for the saved revision.";
export const MAX_THESIS_FIELD_LENGTH = 4000;
export const MAX_NOTE_LENGTH = 2000;

export const EVIDENCE_KINDS: readonly StrategyBuilderEvidenceKind[] = ["Backtest", "WalkForward", "CostSensitivity", "Sweep", "SourceAgreement"];
/** Why a source comparison cannot be recorded while the tolerance entered for that study is not a usable number. */
export const TOLERANCE_RECORD_REASON = "Fix the price tolerance on the Data sources tab.";

const KIND_LABELS: Record<StrategyBuilderEvidenceKind, string> = {
  Backtest: "Backtest",
  WalkForward: "Walk-forward",
  CostSensitivity: "Cost study",
  Sweep: "Sweep",
  SourceAgreement: "Source comparison"
};

const RECORD_LABELS: Record<StrategyBuilderEvidenceKind, string> = {
  Backtest: "Record backtest",
  WalkForward: "Record walk-forward",
  CostSensitivity: "Record cost study",
  Sweep: "Record sweep",
  SourceAgreement: "Record source comparison"
};

export const evidenceKindLabel = (kind: StrategyBuilderEvidenceKind | string) =>
  KIND_LABELS[kind as StrategyBuilderEvidenceKind] ?? String(kind);
export const recordButtonLabel = (kind: StrategyBuilderEvidenceKind) => RECORD_LABELS[kind];

// --- Thesis ---

export interface ThesisForm {
  rationale: string;
  expectedEdge: string;
  falsificationCriterion: string;
  benchmark: string;
  horizon: string;
}

export function createThesisForm(thesis?: StrategyBuilderThesis | null): ThesisForm {
  return {
    rationale: thesis?.rationale ?? "",
    expectedEdge: thesis?.expectedEdge ?? "",
    falsificationCriterion: thesis?.falsificationCriterion ?? "",
    benchmark: thesis?.benchmark ?? "",
    horizon: thesis?.horizon ?? ""
  };
}

export type ThesisPlan =
  | { ok: true; thesis: StrategyBuilderThesis; errors: Record<string, never> }
  | { ok: false; errors: Partial<Record<keyof ThesisForm, string>> };

/** The thesis the form describes, or what is missing from it. */
export function planThesis(form: ThesisForm): ThesisPlan {
  const errors: Partial<Record<keyof ThesisForm, string>> = {};
  const rationale = form.rationale.trim();
  const expectedEdge = form.expectedEdge.trim();
  const falsificationCriterion = form.falsificationCriterion.trim();
  if (!rationale) errors.rationale = "Say why the strategy should earn a return.";
  if (!expectedEdge) errors.expectedEdge = "Say where the return is expected to come from.";
  if (!falsificationCriterion) errors.falsificationCriterion = "Say what result would mean the idea is wrong.";
  for (const key of Object.keys(form) as Array<keyof ThesisForm>) {
    if (form[key].trim().length > MAX_THESIS_FIELD_LENGTH) errors[key] = `Use at most ${MAX_THESIS_FIELD_LENGTH} characters.`;
  }
  if (Object.keys(errors).length > 0) return { ok: false, errors };
  const benchmark = form.benchmark.trim();
  const horizon = form.horizon.trim();
  return {
    ok: true,
    errors: {},
    thesis: { rationale, expectedEdge, falsificationCriterion, ...(benchmark ? { benchmark } : {}), ...(horizon ? { horizon } : {}) }
  };
}

/** "2 earlier versions are kept." or null when the thesis has never been rewritten. */
export function describeThesisHistory(versions: number): string | null {
  const earlier = versions - 1;
  if (earlier < 1) return null;
  return `${pluralizeCount(earlier, "earlier version")} ${earlier === 1 ? "is" : "are"} kept.`;
}

// --- Recording ---

/** What the studies panel has entered, as far as recording needs it. */
export interface StudyInputs {
  ranges: StrategyBuilderParameterRange[];
  sweepObjective: StrategyBuilderObjective;
  priorTrials: number;
  walkForwardSettings: { trainingDays: number; testDays: number; stepDays: number; anchoredTraining: boolean } | null;
  walkForwardObjective: StrategyBuilderObjective;
  slippageLevels: number[];
  /** The tolerance entered on the Data sources tab; null while that text is not a usable number. */
  priceToleranceBasisPoints: number | null;
  sources?: string[];
}

/** Why one kind of research cannot be recorded right now, or null. Each study gives the reason its own Run button gives. */
export function recordBlocker(kind: StrategyBuilderEvidenceKind, context: {
  dirty: boolean;
  sharedBlocker: string | null;
  sweepBlocker: string | null;
  walkForwardBlocker: string | null;
  slippageError: string | null;
  toleranceError: string | null;
  sourceError?: string | null;
  noteError: string | null;
}): string | null {
  if (context.dirty) return DIRTY_RECORD_REASON;
  if (context.sharedBlocker) return context.sharedBlocker;
  if (context.noteError) return context.noteError;
  switch (kind) {
    case "Sweep": return context.sweepBlocker;
    case "WalkForward": return context.walkForwardBlocker;
    case "CostSensitivity": return context.slippageError;
    case "SourceAgreement": return context.toleranceError ? TOLERANCE_RECORD_REASON : context.sourceError ?? null;
    default: return null;
  }
}

export function noteError(note: string): string | null {
  return note.trim().length > MAX_NOTE_LENGTH ? `A note can be at most ${MAX_NOTE_LENGTH} characters.` : null;
}

/**
 * The request that asks the server to run and keep research on the saved revision. The backtest
 * settings travel without their definition: the server uses the saved one and refuses a body
 * that carries its own.
 */
export function buildRecordEvidenceRequest(
  kind: StrategyBuilderEvidenceKind,
  expectedRevision: string,
  backtestRequest: StrategyBuilderBacktestRequest,
  inputs: StudyInputs,
  note: string
): StrategyBuilderRecordEvidenceRequest | null {
  const { definition: _definition, ...backtest } = backtestRequest;
  const trimmed = note.trim();
  const base = { kind, expectedRevision, backtest, ...(trimmed ? { note: trimmed } : {}) };
  switch (kind) {
    case "Backtest":
      return base;
    case "Sweep":
      return {
        ...base, parameters: inputs.ranges, objective: inputs.sweepObjective,
        ...(inputs.priorTrials > 0 ? { priorTrials: inputs.priorTrials } : {})
      };
    case "WalkForward":
      return inputs.walkForwardSettings
        ? { ...base, parameters: inputs.ranges, objective: inputs.walkForwardObjective, ...inputs.walkForwardSettings }
        : null;
    case "CostSensitivity":
      return { ...base, slippageBasisPoints: inputs.slippageLevels };
    case "SourceAgreement":
      return inputs.priceToleranceBasisPoints === null ? null : { ...base, priceToleranceBasisPoints: inputs.priceToleranceBasisPoints, ...(inputs.sources && { sources: inputs.sources }) };
  }
}

// --- Reading what is retained ---

const signed = (value: number | null | undefined) => formatDecimal(value, 2, { signed: true });
const known = (value: number | null | undefined): value is number => typeof value === "number" && Number.isFinite(value);

const APPLICABILITY: Record<StrategyBuilderEvidenceApplicability, { label: string; status: string }> = {
  Current: { label: "Current", status: "ready" },
  LabelOnlyDifference: { label: "Label change only", status: "ready" },
  Superseded: { label: "Earlier revision", status: "action" },
  DefinitionMissing: { label: "Definition deleted", status: "info" }
};

export function describeApplicability(value: StrategyBuilderEvidenceApplicability | string) {
  return APPLICABILITY[value as StrategyBuilderEvidenceApplicability] ?? { label: String(value), status: "info" };
}

export const shortRevision = (revision: string | null | undefined) => (revision ? revision.slice(0, 8) : NOT_AVAILABLE);

/** One line saying what a retained record found. A figure the record does not hold reads as unavailable, never as zero. */
export function evidenceHeadline({ record }: Pick<StrategyBuilderEvidenceEntry, "record">): string {
  if (record.kind === "Backtest" && record.backtest) {
    const contribution = record.backtest.attribution?.ruleContribution;
    return `Net P&L ${signed(record.backtest.summary.netPnl)}; rules added ${known(contribution) ? signed(contribution) : NOT_AVAILABLE}`;
  }
  if (record.kind === "WalkForward" && record.walkForward) {
    const study = record.walkForward;
    const detail = study.diagnostics;
    if (!detail) {
      return `Out of sample, ${study.windowsScored} of ${pluralizeCount(study.windows, "window")} scored · Review coverage unknown`;
    }
    const qualifier = !detail.complete ? "Incomplete" : detail.dependsOnStrongest ? "Gain depends on one window" : reviewAmount(detail.total);
    return `${objectiveLabel(detail.basis)} · ${detail.measuredWindows} of ${pluralizeCount(study.windows, "window")} measured · ${qualifier}`;
  }
  if (record.kind === "CostSensitivity" && record.costSensitivity) {
    const breakeven = record.costSensitivity.breakevenSlippageBasisPoints;
    return known(breakeven)
      ? `Break-even at ${formatBasisPoints(breakeven)} of slippage`
      : `No break-even in range (${pluralizeCount(record.costSensitivity.levels.length, "level")} tested)`;
  }
  if (record.kind === "Sweep" && record.sweep) {
    const deflated = record.sweep.selection?.deflatedSharpe;
    // The selection evidence holds declared and counted earlier variants; the record's own figure
    // is the declared part. Use the larger so this line agrees with the readiness review.
    const tried = pluralizeCount(record.sweep.runs + Math.max(record.sweep.priorTrials, record.sweep.selection?.priorTrials ?? 0), "variant");
    return known(deflated) ? `${tried} tried; deflated Sharpe ${formatDecimal(deflated, 2)}` : `${tried} tried; deflated Sharpe ${NOT_AVAILABLE}`;
  }
  if (record.kind === "SourceAgreement" && record.sourceAgreement) return sourceEvidenceHeadline(record.sourceAgreement);
  return NOT_AVAILABLE;
}

/**
 * "2 sources · matching decisions · 3 of 250 instrument-days disputed". One source reads as a comparison that could
 * not be made, never as agreement.
 */
function sourceEvidenceHeadline(study: StrategyBuilderSourceEvidence): string {
  const ran = study.sources.filter((source) => source.status === "Ran").length;
  const notRun = study.sources.length - ran;
  const parts = [pluralizeCount(ran, "source")];
  const [only] = study.comparisons;
  if (!only) {
    parts.push("cannot be compared");
  } else {
    parts.push(study.comparisons.some((pair) => pair.agreement === "DifferentTrades") ? "different decisions" : "matching decisions");
    parts.push(study.comparisons.length === 1 && only.sharedDays === 0 ? "no shared instrument-days" : study.comparisons.length === 1
      ? `${only.disputedDays} of ${pluralizeCount(only.sharedDays, "instrument-day")} disputed`
      : `up to ${pluralizeCount(Math.max(...study.comparisons.map((pair) => pair.disputedDays)), "instrument-day")} disputed in a pair`);
    if (study.comparisons.some((pair) => pair.impact?.needsReview)) parts.push("inspect equity and fills");
    if (study.comparisons.some((pair) => pair.netPnlSignDiffers)) parts.push("result changes sign");
    else if (study.comparisons.some((pair) => pair.ruleContributionSignDiffers)) parts.push("rules' contribution changes sign");
  }
  if (notRun > 0) parts.push(`${notRun} not run`);
  return parts.join(" · ");
}

const CHECK: Record<StrategyBuilderReproductionCheck["outcome"], { label: string; status: string }> = {
  Reproduced: { label: "Reproduced", status: "ready" },
  Diverged: { label: "Diverged", status: "action" },
  CouldNotRun: { label: "Could not run", status: "blocked" }
};

/** The latest re-run of a record, or null when it has never been run again. */
export function describeCheck(check: StrategyBuilderReproductionCheck | null | undefined) {
  if (!check) return null;
  const view = CHECK[check.outcome] ?? { label: String(check.outcome), status: "info" };
  const figures = check.outcome === "Diverged"
    ? `Net P&L ${known(check.recordedNetPnl) ? signed(check.recordedNetPnl) : NOT_AVAILABLE} then, ${known(check.observedNetPnl) ? signed(check.observedNetPnl) : NOT_AVAILABLE} now.`
    : null;
  return { ...view, figures, detail: check.detail, checkedAt: check.checkedAt };
}

const OUTCOME: Record<StrategyBuilderReadinessOutcome, { label: string; status: string }> = {
  EvidenceComplete: { label: "Evidence complete", status: "ready" },
  FindingsToReview: { label: "Findings to review", status: "review" },
  EvidenceIncomplete: { label: "Evidence incomplete", status: "action" },
  DefinitionMissing: { label: "Definition deleted", status: "info" }
};

export function describeOutcome(outcome: StrategyBuilderReadinessOutcome | string) {
  return OUTCOME[outcome as StrategyBuilderReadinessOutcome] ?? { label: String(outcome), status: "info" };
}

const REQUIREMENT: Record<StrategyBuilderReadinessStatus, { label: string; status: string }> = {
  Satisfied: { label: "Satisfied", status: "ready" },
  Missing: { label: "Missing", status: "info" },
  Stale: { label: "Stale", status: "action" },
  ReviewRequired: { label: "Review", status: "review" },
  NotApplicable: { label: "Not applicable", status: "info" }
};

export function describeRequirementStatus(status: StrategyBuilderReadinessStatus | string) {
  return REQUIREMENT[status as StrategyBuilderReadinessStatus] ?? { label: String(status), status: "info" };
}

/** "3 records were run on an earlier revision and do not count." or null when none were. */
export function describeSuperseded(count: number): string | null {
  if (count < 1) return null;
  return `${pluralizeCount(count, "record")} ${count === 1 ? "was" : "were"} run on an earlier revision and ${count === 1 ? "does" : "do"} not count.`;
}

export function describeUnreadable(count: number): string | null {
  if (count < 1) return null;
  return `${pluralizeCount(count, "stored record")} could not be read and ${count === 1 ? "is" : "are"} not counted.`;
}
