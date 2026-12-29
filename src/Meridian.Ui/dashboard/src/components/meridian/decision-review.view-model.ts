// The review step shared by consequential decisions: subject and scope, consequence, rationale,
// approver separation, receipt. Screens own the command and hand this module its result; nothing
// here retries, predicts an authorization result, or fills in text the operator did not write.
import { describeApiError, isApiError, isVersionConflict } from "@/lib/api-errors";
import type { DetailField } from "@/components/meridian/detail-pane.view-model";

export interface DecisionReviewConsequence {
  /** Plain sentences describing what the decision changes, locks or releases. */
  statements: readonly string[];
  fields?: readonly DetailField[];
  /** A reason the decision cannot be confirmed as reviewed (for example a missing prerequisite). */
  blockedReason?: string | null;
}

export interface DecisionReviewRationale {
  label: string;
  value: string;
  onChange: (value: string) => void;
  required: boolean;
  hint?: string;
  maxLength?: number;
}

/** The server's answer on whether this operator may take the decision. */
export interface DecisionReviewSeparation {
  allowed: boolean;
  reason: string;
}

export type DecisionReviewOutcome =
  | { kind: "idle" }
  | { kind: "pending" }
  /** The record changed after the review opened; the reviewed version can no longer be confirmed. */
  | { kind: "stale"; reviewedVersion: string; currentVersion: string | null; detail: string }
  /** The server refused this operator. Retrying the same decision cannot succeed. */
  | { kind: "denied"; reason: string }
  | { kind: "failed"; message: string }
  | { kind: "recorded"; summary: string; receipt: readonly DetailField[] };

export const IDLE_DECISION_REVIEW: DecisionReviewOutcome = { kind: "idle" };

export interface DecisionReviewGate {
  /** Why confirm is disabled, or null when the decision can be confirmed. */
  blockedReason: string | null;
  /** True when the block is the server's separation result, so confirm points at that text. */
  blockedBySeparation: boolean;
}

export function resolveDecisionReviewGate(input: {
  outcome: DecisionReviewOutcome;
  consequence: DecisionReviewConsequence;
  rationale?: DecisionReviewRationale | null;
  separation?: DecisionReviewSeparation | null;
}): DecisionReviewGate {
  const { outcome, consequence, rationale, separation } = input;
  if (outcome.kind === "pending") {
    return { blockedReason: "The decision is being recorded.", blockedBySeparation: false };
  }
  if (outcome.kind === "stale") {
    return { blockedReason: "The record changed. Review the current version before deciding.", blockedBySeparation: false };
  }
  if (outcome.kind === "denied") {
    return { blockedReason: outcome.reason, blockedBySeparation: false };
  }
  if (separation && !separation.allowed) {
    return { blockedReason: separation.reason, blockedBySeparation: true };
  }
  if (consequence.blockedReason?.trim()) {
    return { blockedReason: consequence.blockedReason.trim(), blockedBySeparation: false };
  }
  if (rationale?.required && !rationale.value.trim()) {
    return { blockedReason: `Enter a ${lowerFirst(rationale.label)} before confirming.`, blockedBySeparation: false };
  }
  return { blockedReason: null, blockedBySeparation: false };
}

/**
 * Sorts a failed decision into the state the review shows. A 409 means the reviewed version is
 * gone; a 403 means this operator may not decide; anything else is an ordinary failure. Extra
 * statuses can be named as refusals where a route reports a policy refusal another way.
 */
export function classifyDecisionFailure(
  error: unknown,
  options: {
    fallback: string;
    reviewedVersion?: string | null;
    deniedStatuses?: readonly number[];
    redact?: (text: string) => string;
  }
): DecisionReviewOutcome {
  const redact = options.redact ?? ((text: string) => text);
  // An ApiError's message is already operator copy: the reason the service gave, or a plain
  // sentence for the status. Anything else goes through the shared description for its fallback.
  const message = redact(isApiError(error)
    ? error.message.trim() || options.fallback
    : describeApiError(error, options.fallback).summary);

  if (isVersionConflict(error)) {
    return {
      kind: "stale",
      reviewedVersion: options.reviewedVersion?.trim() || "the loaded version",
      currentVersion: null,
      detail: message
    };
  }
  const deniedStatuses = options.deniedStatuses ?? [403];
  if (isApiError(error) && deniedStatuses.includes(error.status)) {
    return { kind: "denied", reason: message };
  }
  return { kind: "failed", message };
}

/** "Reviewed v3, current v4", or the reviewed version alone while the current one is unknown. */
export function describeStaleVersions(outcome: Extract<DecisionReviewOutcome, { kind: "stale" }>): string {
  return outcome.currentVersion
    ? `Reviewed ${outcome.reviewedVersion}, current ${outcome.currentVersion}.`
    : `Reviewed ${outcome.reviewedVersion}. The current version is being read.`;
}

function lowerFirst(text: string): string {
  return text ? `${text.charAt(0).toLowerCase()}${text.slice(1)}` : text;
}
