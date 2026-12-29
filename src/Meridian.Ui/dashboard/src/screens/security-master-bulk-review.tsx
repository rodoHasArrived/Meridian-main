import { useState } from "react";
import { DecisionReviewDialog } from "@/components/meridian/decision-review";
import { IDLE_DECISION_REVIEW, type DecisionReviewOutcome } from "@/components/meridian/decision-review.view-model";
import { Button } from "@/components/ui/button";
import { isApiError } from "@/lib/api-errors";
import type { useSecurityConflictQueue } from "./security-master-conflict-queue";

type BulkReview = ReturnType<typeof useSecurityConflictQueue>["bulkReview"];

export function SecurityMasterBulkReview({ review }: { review: BulkReview }) {
  const [opened, setOpened] = useState<BulkReview | null>(null);
  const [note, setNote] = useState("");
  const [outcome, setOutcome] = useState<DecisionReviewOutcome>(IDLE_DECISION_REVIEW);

  if (!review.rows.length && !opened) return null;
  const changed = opened !== null && opened.rows !== review.rows;
  const confirm = async () => {
    if (!opened || changed || review.disabledReason || outcome.kind === "pending" || outcome.kind === "recorded") return;
    setOutcome({ kind: "pending" });
    try {
      const result = await review.apply(note);
      setOutcome({
        kind: "recorded",
        summary: `${result.resolved} of ${result.requested} requested conflict(s) resolved. ${result.skipped} skipped.`,
        receipt: [
          { label: "Fund", value: opened.fundProfileId ?? "", kind: "id" },
          { label: "Security", value: opened.securityId ?? "", kind: "id" },
          ...Object.entries(result.skippedReasons).map(([id, reason]) => ({
            label: `Skipped ${id}`, value: reason, kind: "text" as const
          }))
        ]
      });
    } catch (error) {
      if (isApiError(error) && (error.status === 401 || error.status === 403)) {
        setOutcome({ kind: "denied", reason: "Permission denied. No bulk resolution was applied." });
      } else {
        setOutcome({ kind: "failed", message: "Bulk conflict resolution failed. Refresh the queue before retrying." });
      }
    }
  };

  return (
    <>
      {review.rows.length > 0 && (
        <section className="mb-4 space-y-2 rounded-lg border border-border p-3" aria-label="Selected security conflict review">
          <h3 className="text-sm font-semibold">Selected security</h3>
          <p className="text-sm">
            {review.eligible.length > 0
              ? `${review.eligible.length} of ${review.rows.length} conflicts qualify for bulk resolution`
              : review.rows.length === 1 ? "This conflict requires individual review" : "These conflicts require individual review"}
            {review.fundProfileId ? ` in ${review.fundProfileId}` : ""}.
          </p>
          <ul className="space-y-1 text-sm text-muted-foreground">
            {review.rows.map(row => (
              <li key={row.conflict.conflictId}>
                <span className="font-medium text-foreground">{row.conflict.fieldPath}</span>
                {" · "}{row.isBulkEligible ? row.recommendedWinner : row.bulkIneligibilityReason || "Manual review required."}
              </li>
            ))}
          </ul>
          {review.eligible.length > 0 && <Button type="button" variant="outline" size="sm" disabled={!!review.disabledReason}
            disabledReason={review.disabledReason}
            onClick={() => { setNote(""); setOutcome(IDLE_DECISION_REVIEW); setOpened(review); }}>
            Review eligible conflicts
          </Button>}
        </section>
      )}
      {opened && (
        <DecisionReviewDialog
          open
          onClose={() => setOpened(null)}
          title="Apply recommended resolutions"
          description="Meridian checks each conflict again before applying the recommendation. Changed conflicts stay open for review."
          subject={[
            { label: "Fund", value: opened.fundProfileId ?? "", kind: "id" },
            { label: "Security", value: opened.securityId ?? "", kind: "id" },
            ...opened.eligible.map((row, index) => ({
              label: (index + 1) + ". " + row.conflict.fieldPath,
              value: `${row.recommendedResolution} · ${row.recommendedWinner}`, kind: "text" as const
            }))
          ]}
          consequence={{
            statements: [`Submit ${opened.eligible.length} eligible conflict(s). All other conflicts stay open.`],
            blockedReason: changed ? "The evidence changed. Close this review and check the current list." : review.disabledReason
          }}
          rationale={{ label: "Resolution note", value: note, onChange: setNote, required: false,
            hint: "An optional note will be retained with the resolution." }}
          confirmLabel="Apply eligible resolutions"
          onConfirm={() => void confirm()}
          outcome={outcome}
        />
      )}
    </>
  );
}
