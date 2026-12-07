import { useEffect, useId, useState } from "react";
import { Select } from "@/components/ui/select";
import { apiGetJson } from "@/lib/api";
import { workstationRunStrategyVersionDiffEndpoint } from "@/lib/workstation-endpoints";
import { StrategyRevisionAssessmentPanel } from "./strategy-screen.revision-assessment";

export type StrategyVersionChangeCategory =
  | "Parameters" | "Universe" | "DecisionRules" | "CostAssumptions" | "RiskLimits" | "DataDependency";

export interface StrategyVersionChange {
  category: StrategyVersionChangeCategory;
  subject: string;
  changeKind: "added" | "removed" | "changed";
  baseValue?: string | null;
  targetValue?: string | null;
}

export interface StrategyVersionDiffSection {
  category: StrategyVersionChangeCategory;
  state: "changed" | "unchanged" | "not-recorded";
  changes: StrategyVersionChange[];
  note?: string | null;
}

export interface StrategyVersionDiff {
  runId: string;
  status: "compared" | "unversioned" | "no-comparison";
  baseArtifactId?: string | null;
  baseLabel: string;
  targetArtifactId?: string | null;
  targetLabel: string;
  route?: string | null;
  isIdentical: boolean;
  approvalReusable: boolean;
  summary: string;
  sections: StrategyVersionDiffSection[];
}

export interface StrategyVersionDiffRunOption {
  id: string;
  label: string;
}

const CATEGORY_LABELS: Record<StrategyVersionChangeCategory, string> = {
  Parameters: "Parameters",
  Universe: "Universe",
  DecisionRules: "Decision rules",
  CostAssumptions: "Cost assumptions",
  RiskLimits: "Risk limits",
  DataDependency: "Data dependency"
};

const STATE_LABELS: Record<StrategyVersionDiffSection["state"], string> = {
  changed: "Changed",
  unchanged: "Unchanged",
  "not-recorded": "No value recorded"
};

const CURRENT_DESIGN = "";

/** Read-only. Explains why a changed strategy cannot reuse an earlier approval; it grants nothing. */
export function StrategyVersionDiffPanel({ runId, otherRuns = [] }: { runId: string; otherRuns?: StrategyVersionDiffRunOption[] }) {
  const selectId = useId();
  const [againstRunId, setAgainstRunId] = useState(CURRENT_DESIGN);
  const [diff, setDiff] = useState<StrategyVersionDiff | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => { setAgainstRunId(CURRENT_DESIGN); }, [runId]);
  useEffect(() => {
    setDiff(null); setError(null);
    const controller = new AbortController();
    void apiGetJson<StrategyVersionDiff>(workstationRunStrategyVersionDiffEndpoint(runId, againstRunId || null),
      { signal: controller.signal, allowDevelopmentFallback: false })
      .then((next) => { if (!controller.signal.aborted) setDiff(next); })
      .catch(() => { if (!controller.signal.aborted) setError("The strategy version comparison is unavailable for this run."); });
    return () => controller.abort();
  }, [runId, againstRunId]);

  return (
    <section aria-label="Strategy version changes" className="mt-4 rounded-md border border-border/70 bg-secondary/20 px-4 py-3">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0">
          <h4 className="text-sm font-semibold text-foreground">What changed since this run</h4>
          <p className="mt-1 text-xs text-muted-foreground">
            An approval covers one exact strategy version. This comparison shows which inputs differ; it does not approve anything.
          </p>
        </div>
        <div className="flex items-center gap-2 text-xs text-muted-foreground">
          <label htmlFor={selectId}>Compare with</label>
          <Select id={selectId} value={againstRunId} onChange={(event) => setAgainstRunId(event.target.value)} className="max-w-[16rem]">
            <option value={CURRENT_DESIGN}>Current saved design</option>
            {otherRuns.map((run) => <option key={run.id} value={run.id}>{run.label}</option>)}
          </Select>
        </div>
      </div>

      {error ? <p role="status" aria-live="polite" className="mt-3 text-sm text-muted-foreground">{error}</p>
        : !diff ? <p role="status" aria-live="polite" className="mt-3 text-sm text-muted-foreground">Loading version comparison…</p>
        : <>
          <p role="status" aria-live="polite" className="mt-3 text-sm text-foreground">
            <strong>{diff.status !== "compared" ? "Not compared" : diff.approvalReusable ? "Same version" : "Approval cannot be reused"}: </strong>
            {diff.summary}
          </p>
          {diff.status === "compared" ? (
            <ul className="mt-3 space-y-2">
              {diff.sections.map((section) => (
                <li key={section.category} className="rounded-md border border-border/60 bg-background/45 px-3 py-2">
                  <div className="flex items-baseline justify-between gap-3">
                    <span className="text-sm font-medium text-foreground">{CATEGORY_LABELS[section.category] ?? section.category}</span>
                    <span className="text-xs text-muted-foreground">{STATE_LABELS[section.state] ?? section.state}</span>
                  </div>
                  {section.note ? <p className="mt-1 text-xs text-muted-foreground">{section.note}</p> : null}
                  {section.changes.length > 0 ? (
                    <ul aria-label={`${CATEGORY_LABELS[section.category] ?? section.category} changes`} className="mt-2 space-y-1 text-xs">
                      {section.changes.map((change) => (
                        <li key={`${change.subject}:${change.changeKind}`} className="border-t border-border/40 pt-1">
                          <div className="text-foreground">{change.subject}</div>
                          <dl className="mt-1 grid gap-x-3 gap-y-1 sm:grid-cols-[8rem_1fr]">
                            <dt className="text-muted-foreground">This run</dt>
                            <dd className="break-all font-mono text-muted-foreground">{change.baseValue ?? "Not present"}</dd>
                            <dt className="text-muted-foreground">Compared version</dt>
                            <dd className="break-all font-mono text-foreground">{change.targetValue ?? "Not present"}</dd>
                          </dl>
                        </li>
                      ))}
                    </ul>
                  ) : null}
                </li>
              ))}
            </ul>
          ) : null}
          {diff.status === "compared" ? <StrategyRevisionAssessmentPanel runId={runId} againstRunId={againstRunId || null} /> : null}
        </>}
    </section>
  );
}
