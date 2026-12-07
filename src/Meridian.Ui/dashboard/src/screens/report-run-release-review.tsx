import { useEffect, useRef, useState } from "react";
import { DecisionReviewDialog } from "@/components/meridian/decision-review";
import {
  classifyDecisionFailure,
  IDLE_DECISION_REVIEW,
  type DecisionReviewOutcome
} from "@/components/meridian/decision-review.view-model";
import type { DetailField } from "@/components/meridian/detail-pane.view-model";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { redactReportingCredentialText } from "@/lib/reporting-link-safety";
import type { ReportRunReview } from "@/lib/report-run-review-api";
import type { GovernedReportingRun } from "@/types/reporting-governance";
import { describeApprovedMateriality } from "@/lib/report-run-review-api";

export type ReportRunReleaseResult =
  | { kind: "recorded"; message: string }
  | { kind: "stale" | "denied" | "failed"; message: string };

export interface ReportRunReleaseReviewProps {
  run: GovernedReportingRun;
  /** The run version the operator opened the review on, or null while the review is closed. */
  reviewedVersion: number | null;
  onClose: () => void;
  /** The server's current answer on whether this operator may release this version. */
  decision: { allowed: boolean; reason: string };
  /** The retained review evidence for this exact run version, when it has loaded. */
  review: ReportRunReview | null;
  /** Access grants already issued for the run; null when that history could not be read. */
  grantCount: number | null;
  /** True while the page is re-reading the run, so the current version is not yet known. */
  refreshing: boolean;
  release: (expectedVersion: number, signal: AbortSignal) => Promise<GovernedReportingRun>;
  /** Lets the page refresh and mirror the result in its own status line. */
  onSettled: (result: ReportRunReleaseResult) => void;
}

const versionLabel = (version: number) => `v${version}`;

export function buildReleaseSubjectFields(run: GovernedReportingRun, reviewedVersion: number): DetailField[] {
  return [
    { label: "Report", value: `${run.templateId} · ${run.templateVersion}`, kind: "text" },
    { label: "Revision", value: String(run.revision), kind: "number" },
    { label: "Version reviewed", value: versionLabel(reviewedVersion), kind: "code" },
    { label: "Fund", value: run.scope.fundId ?? "All funds in the book", kind: "text" },
    { label: "Book", value: run.scope.bookId, kind: "text" },
    { label: "Period", value: run.scope.periodId, kind: "text" },
    { label: "Run ID", value: run.runId, kind: "id" }
  ];
}

export function buildReleaseConsequenceFields(
  run: GovernedReportingRun,
  review: ReportRunReview | null,
  grantCount: number | null
): DetailField[] {
  return [
    { label: "Audience", value: run.access.mode, kind: "text" },
    { label: "Principals in audience", value: String(run.access.principals.length), kind: "number" },
    {
      label: "Access grants issued",
      value: grantCount === null ? VALUE_STATE_LABELS.unavailable : String(grantCount),
      kind: grantCount === null ? "text" : "number"
    },
    { label: "Approved by", value: run.approval?.authority.actorId ?? "Not approved", kind: "text" },
    {
      label: "Approval note",
      value: run.approval ? redactReportingCredentialText(run.approval.operatorNote ?? run.approval.decisionNote) || "None retained" : "None retained",
      kind: "text"
    },
    {
      label: "Approved review evidence",
      value: !run.approval ? "Not approved"
        : !run.approval.reviewEvidence ? "No review evidence bound to the approval"
        : `Version ${run.approval.reviewEvidence.reviewedVersion} · ${describeApprovedMateriality(run.approval.reviewEvidence.materialityOutcome)}`,
      kind: "text"
    },
    ...(run.approval?.reviewEvidence ? [{ label: "Approved review ID", value: run.approval.reviewEvidence.reviewId, kind: "id" } satisfies DetailField] : []),
    {
      label: "Material line changes now",
      value: !review ? "Review evidence not loaded"
        : review.materialChangeCount === null ? "Not assessed" : String(review.materialChangeCount),
      kind: review && review.materialChangeCount !== null ? "number" : "text"
    }
  ];
}

export function buildReleaseReceiptFields(released: GovernedReportingRun): DetailField[] {
  const release = released.release;
  return [
    { label: "Decision", value: "Released", kind: "text" },
    { label: "State", value: released.governanceState, kind: "text" },
    { label: "Version", value: versionLabel(released.version), kind: "code" },
    { label: "Released by", value: release?.authority.actorId ?? VALUE_STATE_LABELS.unavailable, kind: "text" },
    { label: "Released at", value: release ? formatTimestamp(release.releasedAtUtc, { precision: "second" }) : VALUE_STATE_LABELS.unavailable, kind: "date" },
    { label: "Artifacts", value: release ? String(release.artifacts.length) : VALUE_STATE_LABELS.unavailable, kind: release ? "number" : "text" },
    { label: "Manifest ID", value: release?.manifestId ?? "", kind: "id" },
    { label: "Manifest hash", value: release?.manifestHash ?? "", kind: "id" },
    ...(release?.artifacts ?? []).map((artifact, index): DetailField => ({
      label: `Artifact ${index + 1} hash${artifact.fileName ? ` (${artifact.fileName})` : ""}`,
      value: artifact.artifactHash,
      kind: "id"
    })),
    { label: "Run ID", value: released.runId, kind: "id" }
  ];
}

/**
 * Review step for releasing a report run. Release sends only the reviewed version: the server
 * writes the audit note, so there is no rationale to type, and it refuses the run's approver.
 * A run that moves on while the review is open has to be reviewed again.
 */
export function ReportRunReleaseReview({
  run,
  reviewedVersion,
  onClose,
  decision,
  review,
  grantCount,
  refreshing,
  release,
  onSettled
}: ReportRunReleaseReviewProps) {
  const [outcome, setOutcome] = useState<DecisionReviewOutcome>(IDLE_DECISION_REVIEW);
  const [reviewing, setReviewing] = useState<number | null>(reviewedVersion);
  const controllerRef = useRef<AbortController | null>(null);

  // A newly opened review starts clean; a closed one drops any earlier result.
  useEffect(() => {
    setReviewing(reviewedVersion);
    setOutcome(IDLE_DECISION_REVIEW);
  }, [reviewedVersion]);
  useEffect(() => () => controllerRef.current?.abort(), []);

  if (reviewedVersion === null || reviewing === null) {
    return null;
  }

  const currentVersion = refreshing ? null : versionLabel(run.version);
  // The page can re-read the run under an open review; a moved version is stale even before a 409.
  const movedOn = outcome.kind === "idle" && run.version !== reviewing && run.governanceState !== "Released";
  const shownOutcome: DecisionReviewOutcome = outcome.kind === "stale"
    ? { ...outcome, currentVersion }
    : movedOn
      ? { kind: "stale", reviewedVersion: versionLabel(reviewing), currentVersion, detail: "" }
      : outcome;

  const confirm = () => {
    if (outcome.kind !== "idle" && outcome.kind !== "failed") return;
    if (!decision.allowed || run.version !== reviewing) return;
    controllerRef.current?.abort();
    const controller = new AbortController();
    controllerRef.current = controller;
    setOutcome({ kind: "pending" });
    release(reviewing, controller.signal).then((released) => {
      if (controller.signal.aborted) return;
      const summary = "The immutable report package was released and is eligible for controlled distribution.";
      setOutcome({ kind: "recorded", summary, receipt: buildReleaseReceiptFields(released) });
      onSettled({ kind: "recorded", message: summary });
    }).catch((error: unknown) => {
      if (controller.signal.aborted) return;
      const failure = classifyDecisionFailure(error, {
        fallback: "Release report run failed.",
        reviewedVersion: versionLabel(reviewing),
        redact: redactReportingCredentialText
      });
      setOutcome(failure);
      if (failure.kind === "stale") onSettled({ kind: "stale", message: failure.detail });
      else if (failure.kind === "denied") onSettled({ kind: "denied", message: failure.reason });
      else if (failure.kind === "failed") onSettled({ kind: "failed", message: failure.message });
    });
  };

  return (
    <DecisionReviewDialog
      open
      onClose={onClose}
      title="Release report run"
      description="Check the run, its audience and its approval before releasing. Release cannot be undone."
      subject={buildReleaseSubjectFields(run, reviewing)}
      consequence={{
        statements: [
          "The report package becomes immutable. A correction after release needs a restatement.",
          "The package becomes eligible for controlled distribution to its audience.",
          "Artifacts and their checksums are produced at release and listed on the receipt."
        ],
        fields: buildReleaseConsequenceFields(run, review, grantCount)
      }}
      separation={shownOutcome.kind === "recorded" ? null : decision}
      confirmLabel={`Release ${versionLabel(reviewing)}`}
      onConfirm={confirm}
      outcome={shownOutcome}
      onReviewCurrent={() => {
        setReviewing(run.version);
        setOutcome(IDLE_DECISION_REVIEW);
      }}
      receiptFooter="Queue deliveries and issue recipient access from Distribution on this page."
    />
  );
}
