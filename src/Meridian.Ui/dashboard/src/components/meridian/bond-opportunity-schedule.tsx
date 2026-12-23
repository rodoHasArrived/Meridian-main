import { useCallback, useEffect, useRef, useState } from "react";
import { BondOpportunityChanges } from "@/components/meridian/bond-opportunity-changes";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { LocalDateText } from "@/components/ui/local-date-text";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { describeApiError } from "@/lib/api-errors";
import { getBondOpportunityMonitor, reviewBondOpportunityMonitor, setBondOpportunityMonitor } from "@/lib/api/bond-opportunity.api";
import type { BondOpportunityMonitor } from "@/types/bond-opportunity.types";

/** Turns a study's weekday recheck on or off, and shows and clears what it found. */
export function BondOpportunitySchedule({ studyId, monitored, onChanged }: {
  studyId: string;
  /** Whether a schedule exists to read; a study that was never scheduled has none. */
  monitored: boolean;
  onChanged: () => void;
}) {
  const [monitor, setMonitor] = useState<BondOpportunityMonitor | null>(null);
  const [pending, setPending] = useState(monitored);
  const [error, setError] = useState<string | null>(null);
  const active = useRef<AbortController | null>(null);

  const run = useCallback(async (read: (options: { signal: AbortSignal }) => Promise<BondOpportunityMonitor>) => {
    active.current?.abort();
    const controller = new AbortController(); active.current = controller;
    setPending(true); setError(null);
    try {
      const value = await read({ signal: controller.signal });
      if (controller.signal.aborted) return false;
      setMonitor(value);
      return true;
    } catch (failure) {
      if (!controller.signal.aborted) setError(describeApiError(failure, "The recheck schedule is unavailable.").summary);
      return false;
    } finally { if (!controller.signal.aborted) setPending(false); }
  }, []);
  useEffect(() => {
    if (monitored) void run((options) => getBondOpportunityMonitor(studyId, options));
    return () => active.current?.abort();
  }, [monitored, run, studyId]);

  const change = async (write: Parameters<typeof run>[0]) => { if (await run(write)) onChanged(); };
  const enabled = monitor?.enabled ?? false;
  const newest = monitor?.runs[0];
  return <section aria-label="Scheduled recheck" className="space-y-2 rounded border border-border p-3">
    <div className="flex flex-wrap items-center gap-2"><h5 className="text-sm font-medium">Weekday recheck</h5>
      <Badge variant={enabled ? "success" : "outline"}>{enabled ? "On" : "Off"}</Badge>
      <Button type="button" size="sm" variant="outline" disabled={pending} onClick={() => void change((options) => setBondOpportunityMonitor(studyId, !enabled, options))}>
        {enabled ? "Stop rechecking" : "Recheck every weekday"}</Button>
      {monitor?.runsAwaitingReview && newest ? <Button type="button" size="sm" disabled={pending}
        onClick={() => void change((options) => reviewBondOpportunityMonitor(studyId, newest.ranAtUtc, options))}>Mark reviewed</Button> : null}</div>
    <p className="text-xs text-muted-foreground">The server repeats these criteria for the last completed weekday, keeping the study's settlement lag in weekdays. Changes appear in the operator inbox until someone marks them reviewed. Market holidays are not considered.</p>
    {error ? <StatusBanner role="alert" tone="danger" title={error} /> : null}
    {monitor && !monitor.runs.length ? <p className="text-xs">No recheck has run yet.</p> : null}
    {monitor?.runs.length ? <ul className="space-y-2">{monitor.runs.map((item) => {
      const reviewed = Boolean(monitor.reviewedThroughUtc && Date.parse(item.ranAtUtc) <= Date.parse(monitor.reviewedThroughUtc));
      const changes = item.joined.length + item.left.length + item.unresolved.length;
      return <li key={item.ranAtUtc} className="text-xs"><details open={item.needsReview && !reviewed}>
        <summary className="cursor-pointer">As of <LocalDateText value={item.asOf} />, settling <LocalDateText value={item.settlementDate} />: {item.error
          ? "could not run" : changes ? `${item.joined.length} joined, ${item.left.length} left, ${item.unresolved.length} not judged` : "no change"}
          {item.needsReview ? reviewed ? " · reviewed" : " · to review" : ""}</summary>
        <div className="space-y-2 pl-4 pt-1"><p className="text-muted-foreground">Ran <TimeText value={item.ranAtUtc} /></p>
          {item.error ? <p>{item.error}</p> : <BondOpportunityChanges joined={item.joined} left={item.left} unresolved={item.unresolved} />}</div></details></li>;
    })}</ul> : null}
  </section>;
}
