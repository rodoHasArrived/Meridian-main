import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { TimeText } from "@/components/ui/time-text";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson } from "@/lib/api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { workstationRunDecisionTimelineEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyDecisionTimeline, StrategyDecisionTimelineItem } from "@/types/strategy-decision-timeline";
import {
  DECISION_TIMELINE_PAGE_SIZE,
  decisionStageLabel,
  decisionStepStatus,
  decisionTimelinePage
} from "./strategy-screen.decision-timeline.view-model";

function failureText(failure: unknown): string {
  return failure instanceof Error && failure.message.trim() ? failure.message.trim().replace(/[.\s]+$/, "") : "the service gave no reason";
}

function quantityText(item: StrategyDecisionTimelineItem): string {
  const quantity = item.intendedQuantity === null ? "unsized" : `${item.intendedQuantity}`;
  const price = item.referencePrice === null ? "no price" : `${item.referencePrice}`;
  return `${quantity} at ${price}`;
}

function DecisionItem({ item }: { item: StrategyDecisionTimelineItem }) {
  return (
    <li className="space-y-2 rounded border border-border p-2" aria-label={`${item.outcome} ${item.subjectId} decision`}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="font-medium">
          {item.outcome} {item.subjectId} · {quantityText(item)}
        </span>
        <span className="font-mono text-muted-foreground">
          <TimeText value={item.decidedAt} precision="second" fallback={VALUE_STATE_LABELS.unavailable} />
        </span>
      </div>
      {item.conditions.length > 0 ? (
        <details>
          <summary className="cursor-pointer text-muted-foreground">{item.conditions.length} condition(s) recorded</summary>
          <ul className="mt-1 list-disc space-y-0.5 pl-5">
            {item.conditions.map((condition, index) => (
              <li key={`${condition.ruleId}-${index}`}>
                <span className="font-mono">{condition.reasonCode}</span> {condition.explanation}
              </li>
            ))}
          </ul>
        </details>
      ) : null}
      <ol className="space-y-1" aria-label={`Path from ${item.outcome} ${item.subjectId} decision to posting`}>
        {item.steps.map((step, index) => {
          const status = decisionStepStatus(step.status);
          const references = Object.entries(step.references ?? {});
          return (
            <li key={`${step.stage}-${index}`} className="grid gap-1 border-l-2 border-border/70 pl-2 sm:grid-cols-[8rem_1fr]">
              <span className="text-muted-foreground">{decisionStageLabel(step.stage)}</span>
              <div className="space-y-0.5">
                <div className="flex flex-wrap items-center gap-2">
                  <StatusBadge status={status.severity} label={status.label} />
                  <span>{step.title}</span>
                  {step.occurredAt ? (
                    <span className="font-mono text-muted-foreground">
                      <TimeText value={step.occurredAt} precision="second" fallback={VALUE_STATE_LABELS.unavailable} />
                    </span>
                  ) : null}
                </div>
                {step.detail ? <p className="text-muted-foreground">{step.detail}</p> : null}
                {references.length > 0 ? (
                  <dl className="flex flex-wrap gap-x-3 gap-y-0.5">
                    {references.map(([key, value]) => (
                      <div key={key} className="flex gap-1">
                        <dt className="text-muted-foreground">{key}</dt>
                        <dd className="break-all font-mono">{value}</dd>
                      </div>
                    ))}
                  </dl>
                ) : null}
              </div>
            </li>
          );
        })}
      </ol>
    </li>
  );
}

/**
 * Why a run traded, decision by decision: what the strategy saw, the order it placed, and the
 * risk, broker, fill and posting records retained for that order. A link no record establishes is
 * shown as not retained. Pages through long runs instead of loading every decision.
 */
export function StrategyRunDecisionTimelinePanel({ runId, clientOrderId = null }: { runId: string; clientOrderId?: string | null }) {
  const [offset, setOffset] = useState(0);
  const [timeline, setTimeline] = useState<StrategyDecisionTimeline | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setOffset(0);
  }, [runId, clientOrderId]);

  useEffect(() => {
    const controller = new AbortController();
    setError(null);
    apiGetJson<StrategyDecisionTimeline>(
      workstationRunDecisionTimelineEndpoint(runId, { clientOrderId, offset, limit: DECISION_TIMELINE_PAGE_SIZE }),
      { signal: controller.signal, allowDevelopmentFallback: false })
      .then((next) => { if (!controller.signal.aborted) setTimeline(next); })
      .catch((failure: unknown) => {
        if (!controller.signal.aborted) setError(`The decision timeline could not be loaded: ${failureText(failure)}.`);
      });
    return () => controller.abort();
  }, [runId, clientOrderId, offset]);

  const page = timeline ? decisionTimelinePage(timeline, { clientOrderId }) : null;
  return (
    <section className="my-4 space-y-2 rounded border border-border p-3 text-xs" aria-label="Decision timeline">
      <h4 className="font-semibold">{clientOrderId ? `Decision behind order ${clientOrderId}` : "Decision timeline"}</h4>
      {error ? <p role="status">{error}</p> : null}
      {!timeline || !page ? (!error ? <p role="status">Loading the decision timeline…</p> : null) : <>
        {page.notices.map((notice) => <p key={notice} role="status" className="text-warning">{notice}</p>)}
        <div className="flex flex-wrap items-center justify-between gap-2">
          <span aria-live="polite">{page.summary}</span>
          <div className="flex gap-2">
            <Button type="button" size="sm" variant="outline" disabled={!page.canGoBack}
              disabledReason={page.canGoBack ? undefined : "This is the first page."}
              onClick={() => setOffset(page.previousOffset)}>Previous</Button>
            <Button type="button" size="sm" variant="outline" disabled={!page.canGoForward}
              disabledReason={page.canGoForward ? undefined : "This is the last page."}
              onClick={() => setOffset(page.nextOffset)}>Next</Button>
          </div>
        </div>
        {timeline.decisions.length > 0
          ? <ul className="space-y-2" aria-label="Decisions, oldest first">{timeline.decisions.map((item) => <DecisionItem key={item.signalId} item={item} />)}</ul>
          : null}
        <p className="text-muted-foreground">{timeline.coverageNote}</p>
      </>}
    </section>
  );
}
