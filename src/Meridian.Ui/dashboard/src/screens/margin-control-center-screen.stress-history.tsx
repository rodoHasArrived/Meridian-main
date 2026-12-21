import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import type { MarginStressRunSummary, MarginStressRunVerification } from "@/types";

export function RetainedRuns({ runs, error, verification, onOpen, onVerify, onRefresh }: {
  runs: MarginStressRunSummary[];
  error: string | null;
  verification: MarginStressRunVerification | null;
  onOpen: (runId: string) => void;
  onVerify: (runId: string) => void;
  onRefresh: () => void;
}) {
  return (
    <section className="flex flex-col gap-2" aria-label="Retained stress runs">
      <div className="flex items-center justify-between gap-2">
        <p className="text-xs font-medium">Retained runs</p>
        <Button type="button" size="sm" variant="outline" onClick={onRefresh}>Refresh retained runs</Button>
      </div>
      {error ? <p className="text-xs text-destructive">{error}</p> : null}
      {runs.length === 0 && !error ? <p className="text-xs text-muted-foreground">No stress runs are retained yet.</p> : null}
      <ul className="flex flex-col gap-1.5">
        {runs.map((summary) => (
          <li key={summary.runId} className="flex flex-wrap items-center gap-2 rounded-[2px] border border-border p-2 text-xs">
            <span className="font-mono">{formatDateTimeLabel(summary.executedAtUtc)}</span>
            <span>{summary.scenarioNames.join(", ")}</span>
            <span className="text-muted-foreground">{summary.accountCount} account(s) · {summary.modeledBreachCount} modeled breach(es){summary.proposalCount ? ` · ${summary.proposalCount} proposal(s)` : ""} · model v{summary.modelVersion}{summary.executedBy ? ` · ${summary.executedBy}` : ""}</span>
            {summary.sourceRunId ? <span className="text-muted-foreground">Frozen baseline from <span className="font-mono">{summary.sourceRunId}</span></span> : null}
            {summary.note ? <span className="text-muted-foreground">“{summary.note}”</span> : null}
            <span className="ml-auto flex gap-1.5">
              <Button type="button" size="sm" variant="outline" onClick={() => onOpen(summary.runId)}>Open</Button>
              <Button type="button" size="sm" variant="outline" onClick={() => onVerify(summary.runId)}>Verify</Button>
            </span>
          </li>
        ))}
      </ul>
      {verification ? (
        <div className="rounded-[2px] border border-border p-3 text-xs" aria-label="Stress run verification">
          <p>
            <Badge variant={verification.reproductionStatus === "Reproduced" ? "success" : "warning"}>{verification.reproductionStatus}</Badge>{" "}
            Run <span className="font-mono">{verification.runId}</span> recomputed from its retained baselines with model v{verification.currentModelVersion} (retained with v{verification.retainedModelVersion}).
          </p>
          {verification.differences.length > 0 ? <ul className="mt-1 list-disc pl-5">{verification.differences.map((item) => <li key={item}>{item}</li>)}</ul> : null}
          <ul className="mt-1 list-disc pl-5">
            {verification.baselineDrift.map((drift) => (
              <li key={`${drift.providerId}:${drift.accountId}`}>
                {drift.providerId} · {drift.accountId}: {drift.status === "Unchanged" ? "current evidence matches the retained baseline" : drift.status === "Changed" ? `evidence has changed since the run (now as of ${drift.currentAsOf ? formatDateTimeLabel(drift.currentAsOf) : "unknown"})` : "no current evidence is visible"}
              </li>
            ))}
          </ul>
        </div>
      ) : null}
    </section>
  );
}
