import { useEffect, useId, useRef, type ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { DetailFields } from "@/components/meridian/detail-pane";
import type { DetailField } from "@/components/meridian/detail-pane.view-model";
import {
  describeStaleVersions,
  resolveDecisionReviewGate,
  type DecisionReviewConsequence,
  type DecisionReviewOutcome,
  type DecisionReviewRationale,
  type DecisionReviewSeparation
} from "@/components/meridian/decision-review.view-model";

export interface DecisionReviewDialogProps {
  open: boolean;
  onClose: () => void;
  title: string;
  description: string;
  /** What is being decided, under which scope, and the version the decision binds to. */
  subject: readonly DetailField[];
  consequence: DecisionReviewConsequence;
  /** Omit where the server records no operator-written rationale for this decision. */
  rationale?: DecisionReviewRationale | null;
  separation?: DecisionReviewSeparation | null;
  confirmLabel: string;
  onConfirm: () => void;
  outcome: DecisionReviewOutcome;
  /** Restarts the review against the record as it now stands. Typed rationale is the host's to keep. */
  onReviewCurrent?: () => void;
  /** Follow-up shown under the receipt, such as a link to the resulting record. */
  receiptFooter?: ReactNode;
}

/**
 * Review step for a consequential decision. The parts appear in one fixed order (subject,
 * consequence, approver separation, rationale) and a receipt replaces them once the server has
 * recorded the decision. The dialog never sends a command by itself: confirm calls the host,
 * and the host reports back through `outcome`.
 */
export function DecisionReviewDialog({
  open,
  onClose,
  title,
  description,
  subject,
  consequence,
  rationale = null,
  separation = null,
  confirmLabel,
  onConfirm,
  outcome,
  onReviewCurrent,
  receiptFooter
}: DecisionReviewDialogProps) {
  const id = useId();
  const titleId = `${id}-title`;
  const descriptionId = `${id}-description`;
  const rationaleId = `${id}-rationale`;
  const rationaleHintId = `${id}-rationale-hint`;
  const separationId = `${id}-separation`;
  const blockId = `${id}-block`;
  const receiptRef = useRef<HTMLElement | null>(null);
  const recorded = outcome.kind === "recorded";

  useEffect(() => {
    if (open && recorded) {
      receiptRef.current?.focus();
    }
  }, [open, recorded]);

  const gate = resolveDecisionReviewGate({ outcome, consequence, rationale, separation });
  const pending = outcome.kind === "pending";
  // The separation and denial texts are already on screen; repeating them under the buttons
  // would announce the same sentence twice.
  const showBlock = gate.blockedReason !== null && !gate.blockedBySeparation
    && outcome.kind !== "denied" && outcome.kind !== "stale" && !pending;

  return (
    <Dialog open={open} onOpenChange={(next) => { if (!next && !pending) onClose(); }}>
      <DialogContent aria-labelledby={titleId} aria-describedby={descriptionId} className="max-h-[85vh] overflow-y-auto">
        <DialogHeader>
          <DialogTitle id={titleId}>{title}</DialogTitle>
          <DialogDescription id={descriptionId}>{description}</DialogDescription>
        </DialogHeader>

        {outcome.kind === "recorded" ? (
          <>
            <section
              ref={receiptRef}
              tabIndex={-1}
              aria-label="Decision receipt"
              className="space-y-2 rounded-lg border border-border/60 bg-muted/30 px-4 py-3 outline-none"
              data-testid="decision-review-receipt"
            >
              <h3 className="text-sm font-medium">Receipt</h3>
              <p role="status" className="text-sm">{outcome.summary}</p>
              <DetailFields fields={outcome.receipt} label="Recorded decision" columns="auto" />
              {receiptFooter ? <div className="text-sm">{receiptFooter}</div> : null}
            </section>
            <div className="mt-4 flex justify-end">
              <Button onClick={onClose}>Close</Button>
            </div>
          </>
        ) : (
          <>
            <section aria-label="Subject and scope" className="space-y-2" data-testid="decision-review-subject">
              <h3 className="text-sm font-medium">What you are deciding</h3>
              <DetailFields fields={subject} label="Subject and scope" columns="auto" />
            </section>

            <section aria-label="Consequence" className="mt-4 space-y-2" data-testid="decision-review-consequence">
              <h3 className="text-sm font-medium">What this does</h3>
              <ul className="list-disc space-y-1 pl-5 text-sm">
                {consequence.statements.map((statement) => <li key={statement}>{statement}</li>)}
              </ul>
              {consequence.fields ? <DetailFields fields={consequence.fields} label="Consequence details" columns="auto" /> : null}
            </section>

            {separation ? (
              <p
                id={separationId}
                className={separation.allowed ? "mt-4 text-sm text-muted-foreground" : "mt-4 text-sm text-warning"}
                data-testid="decision-review-separation"
              >
                {separation.reason}
              </p>
            ) : null}

            {rationale ? (
              <div className="mt-4">
                <label className="block text-sm font-medium" htmlFor={rationaleId}>
                  {rationale.label} {rationale.required ? "(required)" : "(optional)"}
                </label>
                <textarea
                  id={rationaleId}
                  className="mt-1 w-full rounded border border-border bg-background p-2 text-sm"
                  rows={3}
                  value={rationale.value}
                  required={rationale.required}
                  maxLength={rationale.maxLength}
                  disabled={pending}
                  aria-describedby={rationale.hint ? rationaleHintId : undefined}
                  onChange={(event) => rationale.onChange(event.target.value)}
                />
                {rationale.hint ? <p id={rationaleHintId} className="mt-1 text-xs text-muted-foreground">{rationale.hint}</p> : null}
              </div>
            ) : null}

            {outcome.kind === "stale" ? (
              <div role="alert" className="mt-4 rounded border border-warning/50 p-3 text-sm" data-testid="decision-review-stale">
                <p className="font-semibold">Changed since you opened this review</p>
                <p className="mt-1">{describeStaleVersions(outcome)} Nothing was recorded and the decision was not retried.</p>
                {outcome.detail ? <p className="mt-1 text-muted-foreground">{outcome.detail}</p> : null}
                {onReviewCurrent ? (
                  <Button className="mt-2" size="sm" variant="outline" disabled={outcome.currentVersion === null} onClick={onReviewCurrent}>
                    Review current version
                  </Button>
                ) : null}
              </div>
            ) : null}
            {outcome.kind === "denied" ? (
              <p role="alert" className="mt-4 text-sm text-warning" data-testid="decision-review-denied">{outcome.reason}</p>
            ) : null}
            {outcome.kind === "failed" ? (
              <p role="alert" className="mt-4 text-sm text-destructive" data-testid="decision-review-failed">
                {outcome.message} Nothing was confirmed as recorded.
              </p>
            ) : null}
            {showBlock ? <p id={blockId} role="status" className="mt-3 text-sm">{gate.blockedReason}</p> : null}

            <div className="mt-4 flex justify-end gap-2">
              <Button variant="outline" disabled={pending} onClick={onClose}>Cancel</Button>
              <Button
                busy={pending}
                disabled={gate.blockedReason !== null}
                disabledReason={gate.blockedReason}
                aria-describedby={gate.blockedBySeparation ? separationId : showBlock ? blockId : undefined}
                onClick={onConfirm}
              >
                {confirmLabel}
              </Button>
            </div>
          </>
        )}
      </DialogContent>
    </Dialog>
  );
}
