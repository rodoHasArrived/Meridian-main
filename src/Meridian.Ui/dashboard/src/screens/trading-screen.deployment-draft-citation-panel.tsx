import { useEffect, useState } from "react";
import { FinancialValue } from "@/components/meridian/financial-value";
import { Button } from "@/components/ui/button";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson } from "@/lib/api";
import { deploymentDraftEndpoint, workstationRunDeploymentDraftsEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyDeploymentDraft, StrategyRunDeploymentDrafts } from "@/types";
import { DRAFT_READINESS, lossToleranceActionLabel } from "./strategy-screen.deployment-draft.format";
import { citedDraftReference, withDraftCitation } from "./trading-screen.deployment-draft-citation";

type Loaded = { status: "loading" } | { status: "failed" } | { status: "read"; drafts: StrategyDeploymentDraft[]; unread: number };

/**
 * Lets the approver cite a deployment draft of the run under approval. Citing is optional. It is
 * what later lets the running strategy be read against the loss tolerance the draft states.
 */
export function DeploymentDraftCitationPanel({ runId, evidenceReferences, onEvidenceReferencesChange, disabled = false }: {
  /** The run that was evaluated; the panel reads nothing before an evaluation names one. */
  runId: string;
  evidenceReferences: string;
  onEvidenceReferencesChange: (next: string) => void;
  /** True while the gate is writing a decision. */
  disabled?: boolean;
}) {
  const [loaded, setLoaded] = useState<Loaded>({ status: "loading" });

  useEffect(() => {
    setLoaded({ status: "loading" });
    const controller = new AbortController();
    const options = { signal: controller.signal, allowDevelopmentFallback: false };
    void (async () => {
      try {
        const links = await apiGetJson<StrategyRunDeploymentDrafts>(workstationRunDeploymentDraftsEndpoint(runId), options);
        const open = links.draftsFromThisRun.filter((summary) => summary.status === "open");
        const drafts = await Promise.all(open.map((summary) =>
          apiGetJson<StrategyDeploymentDraft>(deploymentDraftEndpoint(summary.draftId), options).catch(() => null)));
        const read = drafts.filter((draft): draft is StrategyDeploymentDraft => Boolean(draft?.current));
        if (!controller.signal.aborted) setLoaded({ status: "read", drafts: read, unread: open.length - read.length });
      } catch {
        if (!controller.signal.aborted) setLoaded({ status: "failed" });
      }
    })();
    return () => controller.abort();
  }, [runId]);

  const cited = citedDraftReference(evidenceReferences);
  const waiting = disabled ? "A promotion decision is being written." : null;
  return (
    <section aria-label="Deployment draft citation" className="space-y-2 rounded-lg border border-border/60 p-3 text-xs">
      <div>
        <p className="font-semibold">Deployment draft</p>
        <p className="text-muted-foreground">
          Optional. The promoted run is later read against the loss tolerance of the draft cited here. Citing one applies no capital and sets no order limit. If the draft asks for it, the run is paused when it passes that tolerance.
        </p>
      </div>
      {loaded.status === "loading" ? <p role="status">Reading the drafts of this run…</p>
        : loaded.status === "failed" ? <p role="status">The deployment drafts of this run could not be read. This does not mean there are none.</p>
        : <>
          {loaded.drafts.length === 0 && loaded.unread === 0
            ? <p role="status">No open draft was written from this run. Drafts are written in the run&apos;s detail in Strategy.</p> : null}
          {loaded.drafts.length > 0 ? (
            <ul aria-label="Drafts of this run" className="space-y-2">
              {loaded.drafts.map((draft) => {
                const readiness = DRAFT_READINESS[draft.readiness] ?? { label: draft.readiness, severity: "info" as const };
                const { name, revision, plannedCapital, lossTolerance, currency } = draft.current;
                const reference = draft.evidenceReference;
                const isCited = reference !== null && cited?.toLowerCase() === reference.toLowerCase();
                const money = (value: number) => <FinancialValue value={value} currency={currency ?? undefined} condition="confirmed" basis="As stated in the deployment draft" />;
                return (
                  <li key={draft.draftId} aria-label={`Draft ${name}`} className="flex flex-wrap items-start justify-between gap-2 border-t border-border/40 pt-2">
                    <div className="min-w-0 flex-1">
                      <p className="font-medium">{name} · revision {revision}</p>
                      <p>Planned capital {money(plannedCapital)} · Loss tolerance {lossTolerance === null ? "not stated" : <>{money(lossTolerance)} · {lossToleranceActionLabel(draft.current)}</>}</p>
                      <p className="text-muted-foreground">{draft.readinessDetail}</p>
                    </div>
                    <StatusBadge status={readiness.severity} label={readiness.label} />
                    {reference ? (
                      <Button type="button" size="sm" variant="outline" disabled={disabled} disabledReason={waiting}
                        aria-label={isCited ? `Remove the citation of draft ${name}` : `Cite draft ${name}`}
                        onClick={() => onEvidenceReferencesChange(withDraftCitation(evidenceReferences, isCited ? null : reference))}>
                        {isCited ? "Remove citation" : "Cite"}
                      </Button>
                    ) : null}
                  </li>
                );
              })}
            </ul>
          ) : null}
          {loaded.unread > 0 ? <p role="status">{loaded.unread} draft{loaded.unread === 1 ? "" : "s"} of this run could not be read.</p> : null}
          {cited && !loaded.drafts.some((draft) => draft.evidenceReference?.toLowerCase() === cited.toLowerCase()) ? (
            <p role="alert">The evidence cites <span className="break-all font-mono">{cited}</span>, {loaded.unread > 0
              ? "which could not be matched to a draft that was read. The approval checks it."
              : "which is not a draft of this run that can be cited now. The approval would be refused."}</p>
          ) : null}
        </>}
    </section>
  );
}
