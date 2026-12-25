/**
 * Thin agreement ribbon for one symbol and UTC day, drawn from the discrepancies the host persisted.
 * Each of the 24 cells is one UTC hour of receipt. A marked cell means providers disagreed beyond
 * tolerance at least once in that hour; an unmarked cell means nothing was retained, which never proves
 * agreement. When the host reports coverage, hours it was not retaining are drawn as "not covered"
 * (dashed) and hours it watched only in part, or dropped records in, as "partly covered".
 */
import { useEffect, useState } from "react";
import { formatCount } from "@/lib/format";
import { cn } from "@/lib/utils";
import {
  agreementHours, getRetainedDiscrepancies, type AgreementHour, type RetainedDiscrepancyCoverage, type RetainedProviderDiscrepancies
} from "@/lib/api/retained-discrepancies.api";
import { hourLabel } from "./source-agreement-hours";

type LoadState = { kind: "loading" } | { kind: "ready"; response: RetainedProviderDiscrepancies } | { kind: "error"; message: string };

const CELL_CLASS: Record<AgreementHour["state"], string> = {
  disagreement: "bg-warning",
  informational: "bg-muted-foreground/40",
  none: "bg-muted",
  partial: "bg-muted/50",
  uncovered: "border border-dashed border-border bg-transparent",
  truncated: "border border-dotted border-muted-foreground/60 bg-transparent"
};

function cellLabel(hour: AgreementHour) {
  const label = hourLabel(hour.utcHour);
  if (hour.state === "truncated") {
    return `${label}: records not shown (the response was truncated before this hour)`
      + (hour.coverage === "uncovered" ? "; not covered" : hour.dropped ? "; discrepancies were also dropped" : "");
  }
  if (hour.state === "none") return `${label}: ${hour.truncation === "cut" ? "records past the cut-off not shown" : "no retained disagreement"}`;
  if (hour.state === "uncovered") return `${label}: not covered`;
  if (hour.state === "partial") {
    // A dropped record was a discrepancy that was not kept, so nothing can be said about disagreement here.
    if (hour.dropped) return `${label}: discrepancies were dropped in this hour; retention incomplete`;
    return `${label}: partly covered, no retained disagreement while covered`
      + (hour.truncation === "cut" ? "; records past the cut-off not shown" : "");
  }
  return `${label}: ${formatCount(hour.alerts)} beyond tolerance, ${formatCount(hour.informational)} informational`
    + (hour.truncation === "cut" ? " shown; more were retained but not returned" : "")
    + (hour.dropped ? "; discrepancies were also dropped" : hour.coverage === "partial" ? " (partly covered)" : "");
}

const clock = (value: string) => {
  const parsed = Date.parse(value);
  return Number.isFinite(parsed) ? `${new Date(parsed).toISOString().slice(11, 16)} UTC` : "an unknown time";
};

function coverageSentence(coverage: RetainedDiscrepancyCoverage | null | undefined, hours: AgreementHour[]) {
  if (!coverage) return "";
  if (!coverage.known || !coverage.firstCoveredAt || !coverage.lastCoveredAt) {
    return " The host has no record of retaining on this day, so every empty hour is not covered.";
  }
  const uncovered = hours.filter(hour => hour.coverage === "uncovered").length;
  const parts = [` Retained from ${clock(coverage.firstCoveredAt)} to ${clock(coverage.lastCoveredAt)}`
    + (uncovered ? `; ${formatCount(uncovered)} ${uncovered === 1 ? "hour was" : "hours were"} not covered.` : ".")];
  if (coverage.droppedCount > 0) {
    parts.push(` ${formatCount(coverage.droppedCount)} ${coverage.droppedCount === 1 ? "discrepancy was" : "discrepancies were"} dropped before they could be kept.`);
  }
  if (coverage.dayCapReached) {
    parts.push(` The daily record cap was reached${coverage.dayCapReachedAt ? ` at ${clock(coverage.dayCapReachedAt)}` : ""}; later discrepancies were not kept.`);
  }
  return parts.join("");
}

export function ProviderAgreementRibbon({ symbol, utcDate }: { symbol: string; utcDate: string }) {
  return <RibbonRead key={JSON.stringify([symbol, utcDate])} symbol={symbol} utcDate={utcDate} />;
}

function RibbonRead({ symbol, utcDate }: { symbol: string; utcDate: string }) {
  const [state, setState] = useState<LoadState>({ kind: "loading" });
  useEffect(() => {
    const controller = new AbortController();
    getRetainedDiscrepancies(symbol, utcDate, { signal: controller.signal })
      .then(response => { if (!controller.signal.aborted) setState({ kind: "ready", response }); })
      .catch((error: unknown) => {
        if (!controller.signal.aborted) setState({ kind: "error", message: error instanceof Error ? error.message : "Retained discrepancies could not be loaded." });
      });
    return () => controller.abort();
  }, [symbol, utcDate]);

  return <section aria-label="Retained provider agreement by UTC hour" aria-busy={state.kind === "loading"} className="space-y-1">
    <h3 className="text-sm font-semibold">Retained disagreement · {utcDate} UTC</h3>
    {state.kind === "loading" ? <p role="status" className="text-xs text-muted-foreground">Loading retained discrepancies…</p>
      : state.kind === "error" ? <p role="alert" className="text-xs">{state.message}</p>
      : <RibbonBody response={state.response} />}
  </section>;
}

function RibbonBody({ response }: { response: RetainedProviderDiscrepancies }) {
  if (!response.retentionEnabled) {
    return <p role="status" className="text-xs text-muted-foreground">This host does not retain provider discrepancies, so no persisted history is available.</p>;
  }
  const hours = agreementHours(response.records, response.coverage, response.utcDate, response.truncated);
  const hidden = hours.filter(hour => hour.state === "truncated").length;
  const disputed = hours.filter(hour => hour.state === "disagreement");
  const alerts = disputed.reduce((sum, hour) => sum + hour.alerts, 0);
  return <>
    <ol aria-label="UTC hours" className="flex h-3 w-full gap-px overflow-hidden rounded-sm">
      {hours.map(hour => <li key={hour.utcHour} aria-label={cellLabel(hour)} title={cellLabel(hour)} data-state={hour.state}
        className={cn("h-full flex-1", CELL_CLASS[hour.state])} />)}
    </ol>
    <div className="flex justify-between text-xs tabular-nums text-muted-foreground" aria-hidden="true"><span>00:00</span><span>12:00</span><span>23:00</span></div>
    <p className="text-xs" role="status">
      {disputed.length
        ? `${formatCount(alerts)} retained ${alerts === 1 ? "disagreement" : "disagreements"} beyond tolerance across ${formatCount(disputed.length)} ${disputed.length === 1 ? "hour" : "hours"}.`
        : "No retained disagreement beyond tolerance on this day."}
      {" "}Unmarked hours retained nothing; they do not prove agreement.{coverageSentence(response.coverage, hours)} History is kept {formatCount(response.retentionDays)} days.
      {response.truncated ? ` Only the first ${formatCount(response.limit)} records were returned`
        + (hidden ? `; ${formatCount(hidden)} later ${hidden === 1 ? "hour is" : "hours are"} not shown, not clean.` : ".") : ""}
    </p>
  </>;
}
