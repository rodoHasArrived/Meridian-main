import type { DesignSystemSeverity } from "@/design-system/status";
import { formatCount, formatTimestamp } from "@/lib/format";
import { isLivePromotionMode } from "@/lib/promotion-mode";
import type { PromotionCoolingOffStatus, PromotionEvaluationResult, PromotionThesisLink } from "@/types";
import { thesisConclusionLabel } from "./strategy-screen.thesis.format";

/**
 * Milliseconds in a .NET TimeSpan as System.Text.Json writes it ("[-][d.]hh:mm:ss[.fffffff]");
 * null when the text is not one.
 */
export function parseTimeSpan(value: string | null | undefined): number | null {
  const match = /^(-)?(?:(\d+)\.)?(\d{1,2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?$/.exec(value?.trim() ?? "");
  if (!match) return null;
  const [, negative, days, hours, minutes, seconds, fraction] = match;
  const ms = (((Number(days ?? 0) * 24 + Number(hours)) * 60 + Number(minutes)) * 60 + Number(seconds)) * 1000
    + (fraction ? Number(`0.${fraction}`) * 1000 : 0);
  return negative ? -ms : ms;
}

/** "2d 3h", "5h 07m", "12m": the shape the server's cooling-off refusal uses. Never "0m" for a wait still running. */
export function formatWait(ms: number): string {
  const minutes = Math.max(1, Math.ceil(ms / 60_000));
  const days = Math.floor(minutes / 1440);
  const hours = Math.floor((minutes % 1440) / 60);
  const rest = minutes % 60;
  if (days > 0) return `${days}d ${hours}h`;
  if (hours > 0) return `${hours}h ${String(rest).padStart(2, "0")}m`;
  return `${rest}m`;
}

export interface CoolingOffView {
  severity: DesignSystemSeverity;
  label: string;
  detail: string;
}

/** The cooling-off wait as the review shows it; null when none applies to this promotion. */
export function buildCoolingOffView(
  coolingOff: PromotionCoolingOffStatus | null | undefined,
  targetMode: unknown
): CoolingOffView | null {
  if (!coolingOff) {
    return isLivePromotionMode(targetMode)
      ? { severity: "info", label: "No cooling-off", detail: "This host applies no cooling-off wait to live promotions." }
      : null;
  }
  const period = parseTimeSpan(coolingOff.period);
  const remaining = parseTimeSpan(coolingOff.remaining);
  const revision = coolingOff.strategyArtifactId ? `Strategy revision ${coolingOff.strategyArtifactId}` : "This strategy revision";
  const wait = period !== null && period > 0 ? `Live promotions wait ${formatWait(period)} after every change of the strategy.` : "";
  const seen = `${revision} was first run ${formatTimestamp(coolingOff.revisionFirstSeenAt)}.`;
  if (coolingOff.isActive) {
    return {
      severity: "blocked",
      label: `Cooling off until ${formatTimestamp(coolingOff.endsAt)}`,
      detail: [
        `Approval is refused until then${remaining !== null && remaining > 0 ? ` (${formatWait(remaining)} remaining when evaluated)` : ""}.`,
        seen,
        wait
      ].filter(Boolean).join(" ")
    };
  }
  return {
    severity: "ready",
    label: "Cooling-off elapsed",
    detail: [`The wait ended ${formatTimestamp(coolingOff.endsAt)}.`, seen, wait].filter(Boolean).join(" ")
  };
}

const RELATIONS: Record<string, string> = {
  "candidate-version": "This run's strategy version was put forward under it",
  "candidate-descendant": "This run descends from a version put forward under it",
  "same-strategy-other-version": "Another version of this strategy was put forward under it"
};

const STATUSES: Record<string, string> = {
  open: "Open",
  concluded: "Concluded",
  "conclusion-superseded": "Conclusion out of date"
};

export interface PromotionThesisView {
  id: string;
  title: string;
  relation: string;
  status: string;
  expectation: string | null;
  invalidatedBy: string | null;
  trials: string;
  trialStatement: string;
}

/** The linked theses with how much was tried under each. A thesis informs the reviewer; it never gates. */
export function buildPromotionThesisViews(theses: readonly PromotionThesisLink[] | null | undefined): PromotionThesisView[] {
  return (theses ?? []).map((thesis) => ({
    id: thesis.thesisId,
    title: thesis.title,
    relation: RELATIONS[thesis.relation] ?? thesis.relation,
    status: thesis.latestConclusion
      ? `${STATUSES[thesis.status] ?? thesis.status}; latest conclusion: ${thesisConclusionLabel(thesis.latestConclusion)}`
      : `${STATUSES[thesis.status] ?? thesis.status}; no conclusion recorded`,
    expectation: thesis.expectedSign === "positive" ? "Expects a net return above zero"
      : thesis.expectedSign === "negative" ? "Expects a net return below zero"
        : null,
    invalidatedBy: thesis.invalidatedBy,
    trials: [
      `${formatCount(thesis.candidateCount)} version(s) put forward`,
      thesis.withdrawnCandidateCount > 0 ? `${formatCount(thesis.withdrawnCandidateCount)} withdrawn (still trials)` : null,
      `${formatCount(thesis.backtestsOfCandidateVersions)} backtest(s) of those versions`,
      `${formatCount(thesis.otherBacktestsOfCandidateStrategies)} of other versions of the same strategies`
    ].filter(Boolean).join(" · "),
    trialStatement: thesis.trialStatement
  }));
}

export interface PromotionGovernanceView {
  coolingOff: CoolingOffView | null;
  theses: PromotionThesisView[];
}

export function buildPromotionGovernanceView(evaluation: PromotionEvaluationResult): PromotionGovernanceView {
  return {
    coolingOff: buildCoolingOffView(evaluation.coolingOff, evaluation.targetMode),
    theses: buildPromotionThesisViews(evaluation.theses)
  };
}
