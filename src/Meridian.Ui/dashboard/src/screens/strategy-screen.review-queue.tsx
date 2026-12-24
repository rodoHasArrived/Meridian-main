import { useCallback, useEffect, useId, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson } from "@/lib/api";
import { formatTimestamp } from "@/lib/format";
import { workstationRunReviewQueueEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyRunReviewQueue, StrategyRunReviewQueueCounts, StrategyRunReviewQueueItem, StrategyRunReviewQueueState } from "@/types";

const STATES: Record<StrategyRunReviewQueueState, { label: string; severity: "blocked" | "review" | "info" }> = {
  "adverse-review": { label: "Review concludes against the run", severity: "blocked" },
  "review-superseded": { label: "Changed since its review", severity: "review" },
  "awaiting-review": { label: "Ended without a review", severity: "review" },
  "review-stale": { label: "Review is old", severity: "review" },
  observing: { label: "Under observation", severity: "info" },
  "running-attention": { label: "Running and needs attention", severity: "review" },
  "running-review-due": { label: "Running without a review", severity: "review" }
};

/** Age limits offered for "a review is old after". The empty value asks for no limit. */
const AGE_LIMITS = [30, 90, 180, 365] as const;

function plural(count: number, one: string, many: string): string {
  return `${count} ${count === 1 ? one : many}`;
}

/**
 * How every paper and live run was read, in words. Zero counts are left out except the total,
 * so "0 unreviewed" is never mistaken for a finding.
 */
export function reviewQueueCountsText(counts: StrategyRunReviewQueueCounts): string {
  if (counts.deployedRuns === 0) return "No paper or live run is retained, so there is nothing to review.";
  const parts = [
    [counts.runningAttention ?? 0, "running and needing attention"],
    [counts.adverseReview, "with a review that concludes against it"],
    [counts.reviewSuperseded, "changed since its review"],
    [counts.awaitingReview, "ended without a review"],
    [counts.reviewStale, "with an old review"],
    [counts.observing, "under observation"],
    [counts.reviewedCurrent, "reviewed and unchanged"],
    [counts.earlierUnreviewed, "earlier and unreviewed, stood for by a later run"],
    [counts.runningReviewDue ?? 0, "running for longer than the age limit without a review"],
    [counts.notEnded, "still open with nothing to report"]
  ] as const;
  const listed = parts.filter(([count]) => count > 0).map(([count, text]) => `${count} ${text}`);
  return `${plural(counts.deployedRuns, "paper or live run", "paper and live runs")} read: ${listed.join("; ")}.`;
}

function failureText(failure: unknown): string {
  const text = failure instanceof Error && failure.message.trim() ? failure.message.trim() : "the service gave no reason";
  return text.replace(/[.\s]+$/, "");
}

function QueueItem({ item, canOpen, onOpenRun }: { item: StrategyRunReviewQueueItem; canOpen: boolean; onOpenRun: (runId: string) => void }) {
  const state = STATES[item.state] ?? { label: item.state, severity: "info" as const };
  return (
    <li className="space-y-1 rounded border border-border p-2">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <span className="font-medium">
          {item.strategyName} · {item.runMode} run <span className="font-mono">{item.runId}</span>
          {item.endedAt ? `, ended ${formatTimestamp(item.endedAt)}` : ", not ended"}
        </span>
        <StatusBadge status={item.state === "running-attention" && item.urgency === "act" ? "blocked" : state.severity} label={state.label} />
      </div>
      <p>{item.reason}</p>
      {item.runningFindings?.length ? (
        <ul aria-label={`What run ${item.runId} shows`} className="list-disc space-y-0.5 pl-5">
          {item.runningFindings.map((finding) => <li key={finding.code}>{finding.detail}</li>)}
        </ul>
      ) : null}
      {item.changedSinceReview.length > 1 ? (
        <ul aria-label={`Changed since the review of ${item.runId}`} className="list-disc space-y-0.5 pl-5">
          {item.changedSinceReview.map((change) => <li key={change}>{change}</li>)}
        </ul>
      ) : null}
      <p className="text-muted-foreground">Next: {item.nextStep}</p>
      {canOpen
        ? <Button type="button" variant="outline" size="sm" aria-label={`Open run ${item.runId} to review it`} onClick={() => onOpenRun(item.runId)}>Open run</Button>
        : <p className="text-muted-foreground">This run is not among the runs listed in the library below. Find it by its run ID to review it.</p>}
    </li>
  );
}

/**
 * The paper and live runs that need a reviewer, most pressing first, as the server reads them from
 * retained runs and retained reviews. Reading the queue changes nothing; a review is recorded in
 * the run's own detail.
 *
 * @param refreshKey Reload when this changes, for example when a run's detail is closed.
 */
export function StrategyRunReviewQueuePanel({ canOpenRun, onOpenRun, refreshKey = "" }: {
  canOpenRun: (runId: string) => boolean;
  onOpenRun: (runId: string) => void;
  refreshKey?: string;
}) {
  const id = useId();
  const [queue, setQueue] = useState<StrategyRunReviewQueue | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [maxAgeDays, setMaxAgeDays] = useState<number | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback((signal?: AbortSignal) => {
    setBusy(true);
    return apiGetJson<StrategyRunReviewQueue>(workstationRunReviewQueueEndpoint(maxAgeDays), { signal, allowDevelopmentFallback: false })
      .then((next) => { if (!signal?.aborted) { setQueue(next); setError(null); } })
      .catch((failure: unknown) => {
        // A queue that could not be read is reported; it is never shown as an empty one.
        if (!signal?.aborted) { setQueue(null); setError(`The review queue could not be loaded: ${failureText(failure)}. This does not mean no run needs a reviewer.`); }
      })
      .finally(() => { if (!signal?.aborted) setBusy(false); });
  }, [maxAgeDays]);

  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load, refreshKey]);

  return (
    <section id="run-review-queue" className="space-y-2 rounded border border-border p-3 text-xs" aria-label="Runs that need a reviewer">
      <div className="flex flex-wrap items-end justify-between gap-2">
        <h3 className="text-sm font-semibold">Runs that need a reviewer</h3>
        <div className="flex flex-wrap items-end gap-2">
          <div>
            <label htmlFor={`${id}-age`} className="mb-1 block font-medium text-muted-foreground">A review is old after</label>
            <Select id={`${id}-age`} value={maxAgeDays === null ? "" : String(maxAgeDays)}
              onChange={(event) => setMaxAgeDays(event.target.value ? Number(event.target.value) : null)}>
              <option value="">No age limit</option>
              {AGE_LIMITS.map((days) => <option key={days} value={days}>{days} days</option>)}
            </Select>
          </div>
          <Button type="button" variant="outline" size="sm" busy={busy} busyLabel="Reading the review queue" onClick={() => void load()}>Read again</Button>
        </div>
      </div>

      {error ? <p role="status">{error}</p> : !queue ? <p role="status">Reading the review queue…</p> : <>
        {queue.storeUnreadableReason ? <p role="alert">{queue.storeUnreadableReason}</p> : null}
        <p role="status">{reviewQueueCountsText(queue.counts)}</p>
        {queue.items.length > 0 ? (
          <ul aria-label="Runs that need a reviewer, most pressing first" className="space-y-2">
            {queue.items.map((item) => <QueueItem key={item.itemId} item={item} canOpen={canOpenRun(item.runId)} onOpenRun={onOpenRun} />)}
          </ul>
        ) : queue.counts.deployedRuns > 0 ? (
          <p>No run is listed for review. A run that is not listed has not been found sound; it only has no review waiting.</p>
        ) : null}
        {queue.totalItemCount > queue.items.length
          ? <p>Showing the {queue.items.length} most pressing of {queue.totalItemCount} runs.</p>
          : null}
        <p className="text-muted-foreground">{queue.authorityStatement}</p>
      </>}
    </section>
  );
}
