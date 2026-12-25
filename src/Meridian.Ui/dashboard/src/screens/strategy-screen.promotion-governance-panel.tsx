import { StatusBadge } from "@/design-system/status";
import type { PromotionEvaluationResult } from "@/types";
import { buildPromotionGovernanceView } from "./strategy-screen.promotion-governance";

/**
 * What a promotion review weighs beside the policy result: the live cooling-off wait and the
 * investment theses the run was researched under, with how much was tried under each. The wait
 * is enforced by the server; the theses inform and never gate.
 */
export function PromotionGovernanceEvidence({ evaluation }: { evaluation: PromotionEvaluationResult }) {
  const view = buildPromotionGovernanceView(evaluation);
  return (
    <section aria-label="Cooling-off and investment theses" className="space-y-2 text-xs">
      {view.coolingOff ? (
        <div role="status" aria-label="Cooling-off" className="space-y-1">
          <StatusBadge status={view.coolingOff.severity} label={view.coolingOff.label} />
          <p className="text-muted-foreground">{view.coolingOff.detail}</p>
        </div>
      ) : null}
      <div className="space-y-1">
        <p className="font-semibold">Investment theses</p>
        {view.theses.length === 0 ? (
          <p className="text-muted-foreground">No investment thesis is linked to this run. A thesis is never required to promote.</p>
        ) : (
          <ul aria-label="Investment theses this run was researched under" className="space-y-2">
            {view.theses.map((thesis) => (
              <li key={thesis.id} aria-label={thesis.title} className="space-y-0.5 rounded border border-border/60 p-2">
                <p className="font-medium">{thesis.title}</p>
                <p className="text-muted-foreground">{thesis.relation}. {thesis.status}.</p>
                {thesis.expectation ? <p>{thesis.expectation}.</p> : null}
                {thesis.invalidatedBy ? <p>Invalidated by: {thesis.invalidatedBy}</p> : null}
                <p className="tabular-nums">Trials: {thesis.trials}.</p>
                <p className="text-muted-foreground">{thesis.trialStatement}</p>
              </li>
            ))}
          </ul>
        )}
      </div>
    </section>
  );
}
