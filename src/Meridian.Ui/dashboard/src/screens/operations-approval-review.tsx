// The review-step parts shared by the two operations-continuity approval surfaces (Accounting
// approvals workstream and the Operations continuity screen): the server's eligibility result,
// the decision rationale the operator writes, and a receipt from the retained approval record.
import { useId } from "react";

import { Input } from "@/components/ui/input";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { SELF_ATTESTED_LABEL, withAttestation } from "@/lib/self-attested";
import type { OperationsApproval, OperationsContinuityWorkflow } from "@/types";

export const OPERATIONS_RATIONALE_MAX_LENGTH = 1000;

/** The server's reason this session may not decide the pending approval, or null when it may. */
export function operationsSeparationReason(workflow: OperationsContinuityWorkflow | null | undefined): string | null {
  return workflow?.approverSeparation?.canDecide === false
    ? workflow.approverSeparation.reason ?? "A different reviewer is required."
    : null;
}

/** Said before the operator decides work they submitted themselves, or null when someone else submitted it. */
export function operationsSelfAttestationNotice(workflow: OperationsContinuityWorkflow | null | undefined): string | null {
  return workflow?.approverSeparation?.canDecide && workflow.approverSeparation.selfAttested
    ? `You submitted this approval. Deciding it yourself records it as "${SELF_ATTESTED_LABEL}".`
    : null;
}

/** Why the decision rationale cannot be sent, or null when it can. */
export function validateOperationsRationale(text: string): string | null {
  const trimmed = text.trim();
  if (!trimmed) return "Write the decision rationale; it is retained with the decision.";
  if (trimmed.length > OPERATIONS_RATIONALE_MAX_LENGTH) {
    return `Keep the rationale to ${OPERATIONS_RATIONALE_MAX_LENGTH} characters or fewer.`;
  }
  return null;
}

/** The latest decided approval on the workflow: the receipt of the last decision. */
export function latestDecidedApproval(workflow: OperationsContinuityWorkflow | null | undefined): OperationsApproval | null {
  const latest = workflow?.approvals.at(-1);
  return latest?.decidedAtUtc ? latest : null;
}

export function OperationsDecisionRationale({ value, onChange, disabled }: { value: string; onChange: (value: string) => void; disabled: boolean }) {
  const id = useId();
  return (
    <label htmlFor={id} className="flex w-full flex-col gap-1 text-xs text-muted-foreground">
      Decision rationale
      <Input id={id} value={value} maxLength={OPERATIONS_RATIONALE_MAX_LENGTH} disabled={disabled}
        placeholder="Required: why you are approving, rejecting or asking for changes"
        onChange={(event) => onChange(event.target.value)} />
    </label>
  );
}

export function OperationsDecisionReceipt({ approval }: { approval: OperationsApproval }) {
  return (
    <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 rounded-md border border-border/70 bg-muted/30 px-3 py-2 text-sm" aria-label="Approval decision receipt">
      <dt className="text-muted-foreground">Decision</dt><dd>{approval.status}</dd>
      <dt className="text-muted-foreground">Decided by</dt><dd>{approval.reviewer ? withAttestation(approval.reviewer, approval) : VALUE_STATE_LABELS.unavailable}</dd>
      <dt className="text-muted-foreground">Decided at</dt><dd>{approval.decidedAtUtc ?? VALUE_STATE_LABELS.unavailable}</dd>
      <dt className="text-muted-foreground">Rationale</dt><dd>{approval.rationale ?? VALUE_STATE_LABELS.unavailable}</dd>
    </dl>
  );
}
