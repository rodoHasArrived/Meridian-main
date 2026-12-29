// Approval of a posting-rule promotion as one review step: who requested it, the approver's
// required notes, the server's reason when this operator may not approve, then a receipt.
import { useId, useState } from "react";

import { DetailFields } from "@/components/meridian/detail-pane";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { RULE_PROMOTION_NOTES_MAX_LENGTH, type RulePromotionReceipt } from "./accounting-screen.rule-promotion-review";

export interface RulePromotionReviewProps {
  requestedBy: string | null;
  canApprove: boolean;
  disabledReason: string | null;
  busy: boolean;
  buttonLabel: string;
  receipt: RulePromotionReceipt | null;
  /** Resolves true when the server recorded the approval; the notes are kept otherwise. */
  onApprove: (notes: string) => Promise<boolean> | boolean;
}

export function RulePromotionReview({ requestedBy, canApprove, disabledReason, busy, buttonLabel, receipt, onApprove }: RulePromotionReviewProps) {
  const id = useId();
  const [notes, setNotes] = useState("");
  return (
    <div className="flex flex-wrap items-end gap-2" data-testid="rule-promotion-review">
      <span className="text-xs text-muted-foreground">Requested by {requestedBy ?? "not recorded"}</span>
      <label htmlFor={`${id}-notes`} className="sr-only">Promotion approval notes</label>
      <Input
        id={`${id}-notes`}
        className="h-8 w-64"
        value={notes}
        maxLength={RULE_PROMOTION_NOTES_MAX_LENGTH}
        placeholder="Required: why this rule version is right"
        disabled={busy}
        onChange={(event) => setNotes(event.target.value)}
      />
      <Button
        size="sm"
        variant="secondary"
        disabled={!canApprove || !notes.trim()}
        disabledReason={disabledReason ?? (notes.trim() ? null : "Write approval notes; they are retained with the promotion.")}
        busy={busy}
        busyLabel={buttonLabel}
        onClick={() => void Promise.resolve(onApprove(notes)).then((recorded) => { if (recorded) setNotes(""); })}
      >
        {buttonLabel}
      </Button>
      {disabledReason ? <span className="w-full text-xs text-warning">{disabledReason}</span> : null}
      {receipt ? (
        <section aria-label="Rule promotion receipt" className="w-full space-y-1 rounded-md border border-border/70 bg-muted/30 px-3 py-2 text-sm" data-testid="rule-promotion-receipt">
          <h3 className="text-sm font-medium">Receipt</h3>
          <DetailFields
            label="Recorded promotion approval"
            columns="auto"
            fields={[
              { label: "Rule", value: `${receipt.displayName} ${receipt.ruleVersion}`, kind: "text" },
              { label: "Requested by", value: receipt.requestedBy, kind: "text" },
              { label: "Approved by", value: receipt.approvedBy, kind: "text" },
              { label: "Approved at", value: receipt.approvedAtUtc && !Number.isNaN(Date.parse(receipt.approvedAtUtc)) ? formatTimestamp(receipt.approvedAtUtc, { precision: "second" }) : VALUE_STATE_LABELS.unavailable, kind: "text" },
              { label: "Notes", value: receipt.notes, kind: "text" },
              { label: "Approval ID", value: receipt.approvalId, kind: "id" }
            ]}
          />
        </section>
      ) : null}
    </div>
  );
}
