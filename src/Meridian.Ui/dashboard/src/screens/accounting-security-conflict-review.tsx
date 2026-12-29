import { useEffect, useState } from "react";
import { DecisionReviewDialog } from "@/components/meridian/decision-review";
import {
  classifyDecisionFailure,
  IDLE_DECISION_REVIEW,
  type DecisionReviewOutcome
} from "@/components/meridian/decision-review.view-model";
import type { DetailField } from "@/components/meridian/detail-pane.view-model";
import type {
  SecurityConflictActionViewModel,
  SecurityConflictResolutionResult,
  SecurityConflictRowViewModel
} from "@/screens/accounting-screen.security-master";
import type { SecurityMasterConflict } from "@/types";

export interface SecurityConflictDecision {
  conflict: SecurityConflictRowViewModel;
  action: SecurityConflictActionViewModel;
}

export function buildConflictSubjectFields({ conflict, action }: SecurityConflictDecision): DetailField[] {
  return [
    { label: "Field", value: conflict.fieldLabel, kind: "text" },
    { label: "Provider A", value: conflict.providerASummary, kind: "text" },
    { label: "Provider B", value: conflict.providerBSummary, kind: "text" },
    { label: "Your choice", value: action.label, kind: "text" },
    { label: "Detected", value: conflict.detectedLabel.replace(/^Detected\s+/, ""), kind: "date" },
    { label: "Security ID", value: conflict.securityId, kind: "id" },
    { label: "Conflict ID", value: conflict.conflictId, kind: "id" }
  ];
}

export function buildConflictConsequence({ conflict, action }: SecurityConflictDecision): string[] {
  if (action.resolution === "Dismiss") {
    return [
      "Only equivalent values can be dismissed. A dismissal records no provider winner.",
      `The retained value for ${conflict.fieldLabel} does not change.`
    ];
  }
  const provider = action.resolution === "AcceptA" ? conflict.providerA : conflict.providerB;
  return [
    `The ${provider} value becomes the retained value for ${conflict.fieldLabel} only after any required draft is approved and published.`,
    "If the value already matches the record, the conflict closes immediately. Otherwise it stays open for review.",
    "The server refuses a choice that departs from the source-priority policy."
  ];
}

export function buildConflictReceiptFields(
  { conflict, action }: SecurityConflictDecision,
  updated: SecurityMasterConflict,
  reason: string
): DetailField[] {
  return [
    { label: "Decision", value: action.label, kind: "text" },
    { label: "Field", value: conflict.fieldLabel, kind: "text" },
    { label: "Conflict status", value: updated.status, kind: "text" },
    ...(updated.pendingRevisionId ? [{ label: "Pending revision", value: updated.pendingRevisionId, kind: "id" as const }] : []),
    { label: "Reason sent", value: reason, kind: "text" },
    { label: "Conflict ID", value: updated.conflictId, kind: "id" }
  ];
}

/**
 * Review step for a Security Master conflict decision. The reason sent is the text typed here.
 * A conflict carries no version, so a concurrent change is reported as a failure that asks for
 * a refreshed queue instead of as a version comparison.
 */
export function SecurityConflictReview({
  decision,
  resolve,
  onClose
}: {
  decision: SecurityConflictDecision | null;
  resolve: (
    conflictId: string,
    resolution: SecurityConflictActionViewModel["resolution"],
    reason: string
  ) => Promise<SecurityConflictResolutionResult>;
  onClose: () => void;
}) {
  const [reason, setReason] = useState("");
  const [outcome, setOutcome] = useState<DecisionReviewOutcome>(IDLE_DECISION_REVIEW);
  const decisionKey = decision ? `${decision.conflict.conflictId}:${decision.action.resolution}` : null;

  useEffect(() => {
    setReason("");
    setOutcome(IDLE_DECISION_REVIEW);
  }, [decisionKey]);

  if (!decision) {
    return null;
  }

  const confirm = () => {
    const typed = reason.trim();
    if (!typed || outcome.kind === "pending" || outcome.kind === "recorded") return;
    setOutcome({ kind: "pending" });
    void resolve(decision.conflict.conflictId, decision.action.resolution, typed).then((result) => {
      if ("conflict" in result) {
        setOutcome({
          kind: "recorded",
          summary: result.conflict.pendingRevisionId
            ? "A draft was staged. The conflict stays open until an independent reviewer approves it and the change is published."
            : result.conflict.status === "Open"
            ? "The conflict remains open. Check the workbench for a pending draft before submitting another decision."
            : `The conflict on ${decision.conflict.fieldLabel} is now ${result.conflict.status.toLowerCase()}.`,
          receipt: buildConflictReceiptFields(decision, result.conflict, typed)
        });
        return;
      }
      // 400 is how this route reports a policy refusal, so it is shown as a refusal, not a fault.
      const failure = classifyDecisionFailure(result.error, {
        fallback: "Conflict resolution failed.",
        deniedStatuses: [400, 403]
      });
      setOutcome(failure.kind === "stale"
        ? { kind: "failed", message: `${failure.detail} Close this review and refresh the conflict queue before deciding again.` }
        : failure);
    });
  };

  return (
    <DecisionReviewDialog
      open
      onClose={onClose}
      title={decision.action.resolution === "Dismiss" ? "Dismiss identifier conflict" : "Resolve identifier conflict"}
      description="Check both provider values before deciding. Your reason is kept with the conflict's resolution."
      subject={buildConflictSubjectFields(decision)}
      consequence={{ statements: buildConflictConsequence(decision) }}
      rationale={{
        label: "Reason",
        value: reason,
        onChange: setReason,
        required: true,
        hint: "Say why this value is right, or why the conflict does not need a decision. This text is recorded as written."
      }}
      confirmLabel={decision.action.label}
      onConfirm={confirm}
      outcome={outcome}
    />
  );
}
