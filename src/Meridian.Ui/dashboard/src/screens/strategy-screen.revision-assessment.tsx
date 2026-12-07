import { useEffect, useState } from "react";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson } from "@/lib/api";
import { workstationRunRevisionAssessmentEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyRevisionAssessment, StrategyRevisionEvidenceItem, StrategyRevisionEvidenceLine, StrategyRevisionEvidenceStanding } from "@/types";

const STANDINGS: Record<StrategyRevisionEvidenceStanding, { label: string; severity: "ready" | "review" | "info" }> = {
  "same-version": { label: "Same version", severity: "ready" },
  "same-inputs-resaved": { label: "Design saved again since", severity: "review" },
  "to-produce-again": { label: "Not held by the compared version", severity: "review" },
  "held-by-both": { label: "Each version has its own", severity: "info" },
  "held-by-target-only": { label: "Compared version only", severity: "info" },
  "not-held": { label: "Neither version", severity: "info" },
  unavailable: { label: "Could not be read", severity: "review" }
};

/** Unknown is never shown as zero. */
export function revisionEvidenceCount(count: number | null | undefined): string {
  return typeof count === "number" ? String(count) : "Unknown";
}

export function revisionEvidenceStanding(standing: string): { label: string; severity: "ready" | "review" | "info" } {
  return STANDINGS[standing as StrategyRevisionEvidenceStanding] ?? { label: standing, severity: "info" };
}

function isAssessment(value: unknown): value is StrategyRevisionAssessment {
  const candidate = value as Partial<StrategyRevisionAssessment> | null | undefined;
  return Boolean(candidate) && Array.isArray(candidate?.evidence) && Array.isArray(candidate?.notes) && typeof candidate?.summary === "string";
}

function formatRecordedAt(value: string): string {
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? value : parsed.toISOString().slice(0, 10);
}

function Records({ label, items, count }: { label: string; items: StrategyRevisionEvidenceItem[]; count: number | null }) {
  if (items.length === 0) return null;
  const hidden = typeof count === "number" ? count - items.length : 0;
  return (
    <div>
      <div className="text-muted-foreground">{label}</div>
      <ul className="mt-1 space-y-1">
        {items.map((item) => (
          <li key={`${item.runId}:${item.promotionId ?? ""}:${item.recordedAt}`} className="border-t border-border/40 pt-1">
            <span className="text-foreground">{item.detail}</span>
            <span className="ml-2 break-all font-mono text-muted-foreground">{item.runId} · {formatRecordedAt(item.recordedAt)}</span>
          </li>
        ))}
      </ul>
      {hidden > 0 ? <p className="mt-1 text-muted-foreground">{hidden} earlier record{hidden === 1 ? "" : "s"} not listed.</p> : null}
    </div>
  );
}

function EvidenceLine({ line, baseLabel, targetLabel, identical }: { line: StrategyRevisionEvidenceLine; baseLabel: string; targetLabel: string; identical: boolean }) {
  const standing = revisionEvidenceStanding(line.standing);
  return (
    <li aria-label={`${line.label}: ${standing.label}`} className="space-y-1 rounded-md border border-border/60 bg-background/45 px-3 py-2 text-xs">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <span className="text-sm font-medium text-foreground">{line.label}</span>
        <StatusBadge status={standing.severity} label={standing.label} />
      </div>
      <dl className="grid grid-cols-2 gap-x-3 gap-y-1">
        <div><dt className="text-muted-foreground">This run&apos;s version</dt><dd className="tabular-nums">{revisionEvidenceCount(line.baseCount)}</dd></div>
        <div><dt className="text-muted-foreground">Compared version</dt><dd className="tabular-nums">{identical ? "Same records" : revisionEvidenceCount(line.targetCount)}</dd></div>
      </dl>
      <p className="text-muted-foreground">{line.detail}</p>
      <Records label={baseLabel} items={line.base} count={line.baseCount} />
      {identical ? null : <Records label={targetLabel} items={line.target} count={line.targetCount} />}
    </li>
  );
}

/**
 * Which retained evidence and approvals name this run's strategy version, and which of them the
 * compared version does not have. Read-only: it approves nothing and withdraws nothing.
 */
export function StrategyRevisionAssessmentPanel({ runId, againstRunId }: { runId: string; againstRunId?: string | null }) {
  const [assessment, setAssessment] = useState<StrategyRevisionAssessment | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setAssessment(null); setError(null);
    const controller = new AbortController();
    void apiGetJson<unknown>(workstationRunRevisionAssessmentEndpoint(runId, againstRunId || null),
      { signal: controller.signal, allowDevelopmentFallback: false })
      .then((next) => {
        if (controller.signal.aborted) return;
        if (isAssessment(next)) setAssessment(next);
        else setError("The list of evidence and approvals by version is unavailable for this run.");
      })
      .catch(() => { if (!controller.signal.aborted) setError("The list of evidence and approvals by version is unavailable for this run."); });
    return () => controller.abort();
  }, [runId, againstRunId]);

  return (
    <section aria-label="Evidence and approvals by version" className="mt-4 border-t border-border/60 pt-3">
      <h5 className="text-sm font-semibold text-foreground">Evidence and approvals by version</h5>
      {error ? <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">{error}</p>
        : !assessment ? <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">Loading retained evidence…</p>
        : <>
          <p role="status" aria-live="polite" className="mt-2 text-sm text-foreground">{assessment.summary}</p>
          {assessment.evidence.length > 0 ? (
            <ul aria-label="Evidence kinds" className="mt-3 space-y-2">
              {assessment.evidence.map((line) => (
                <EvidenceLine key={line.kind} line={line} baseLabel={assessment.baseLabel} targetLabel={assessment.targetLabel} identical={assessment.isIdentical} />
              ))}
            </ul>
          ) : null}
          {assessment.notes.length > 0 ? (
            <ul aria-label="Notes on this list" className="mt-3 list-disc space-y-1 pl-5 text-xs text-muted-foreground">
              {assessment.notes.map((note) => <li key={note}>{note}</li>)}
            </ul>
          ) : null}
          <p className="mt-3 text-xs text-muted-foreground">{assessment.authorityStatement}</p>
        </>}
    </section>
  );
}
