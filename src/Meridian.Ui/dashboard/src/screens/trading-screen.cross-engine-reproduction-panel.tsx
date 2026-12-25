import { Badge } from "@/components/ui/badge";
import { formatTimestamp } from "@/lib/format";
import type { PromotionEvaluationResult } from "@/types";
import { describeCrossEngineReproduction } from "@/screens/trading-screen.cross-engine-reproduction";

/** Whether the run reproduces in another engine, shown beside the gate and never part of it. */
export function CrossEngineReproductionPanel({ evaluation }: { evaluation: PromotionEvaluationResult | null }) {
  const badge = describeCrossEngineReproduction(evaluation);
  if (!badge) return null;
  return (
    <section aria-label="Cross-engine reproduction" className="rounded-lg border border-border/60 p-3 text-xs"
      data-testid="promotion-cross-engine-reproduction">
      <div className="flex flex-wrap items-center gap-2">
        <p className="font-semibold">Cross-engine reproduction</p>
        <Badge variant={badge.tone}>{badge.label}</Badge>
      </div>
      <p className="mt-1">{badge.statement}</p>
      {badge.differences.length > 0 ? (
        <ul aria-label="Differences between the engines" className="mt-1 list-disc space-y-0.5 pl-4">
          {badge.differences.map((difference, index) => <li key={`${index}-${difference}`} className="break-words">{difference}</li>)}
          {badge.moreDifferences > 0 ? <li>{badge.moreDifferences} more</li> : null}
        </ul>
      ) : null}
      <p className="mt-1 text-muted-foreground">
        {badge.recordedAt ? `Reconciled ${formatTimestamp(badge.recordedAt)}. ` : ""}Evidence only: it does not gate this promotion.
      </p>
    </section>
  );
}
