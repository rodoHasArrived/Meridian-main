import { useEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { Button } from "@/components/ui/button";
import { Drawer, DrawerBody } from "@/components/ui/drawer";
import { PanelReload } from "@/components/ui/panel-reload";
import { StatusBanner } from "@/components/ui/status-banner";
import { formatCount, formatTimestamp } from "@/lib/format";
import { getQualitySymbolGapAnalysis } from "@/lib/api/data-quality-watch.api";
import type { LowCompletenessRowViewModel } from "@/screens/data-quality-watch.view-model";
import type { QualitySymbolGapAnalysis } from "@/types/data-quality-watch.types";

const pageSize = 20;

export function QualityGapInspector({ row, onClose }: { row: LowCompletenessRowViewModel; onClose: () => void }) {
  const evidenceHeading = useRef<HTMLHeadingElement | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [analysis, setAnalysis] = useState<QualitySymbolGapAnalysis | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [page, setPage] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    setAnalysis(null);
    setError(null);
    setPage(0);
    getQualitySymbolGapAnalysis(row.symbol, row.date, { signal: controller.signal }).then(result => {
      if (!controller.signal.aborted) setAnalysis(result);
    }).catch((failure: unknown) => {
      if (!controller.signal.aborted) setError(failure instanceof Error ? failure.message : "The request failed.");
    });
    return () => controller.abort();
  }, [row.symbol, row.date, attempt]);

  function reload() {
    // A refresh replaces the retry and pagination controls. Keep keyboard focus in the inspector.
    const heading = evidenceHeading.current;
    if (heading?.parentElement?.contains(document.activeElement)) heading.focus();
    setAttempt(value => value + 1);
  }

  function showPage(nextPage: number) {
    evidenceHeading.current?.focus();
    setPage(nextPage);
  }

  const start = page * pageSize;
  return createPortal(<Drawer open onClose={onClose} title={`Gap evidence · ${row.symbol} · ${row.date} UTC`} panelStyle={{ width: "42rem", maxWidth: "100vw" }}>
    <DrawerBody>
      <section aria-label="Selected completeness observation" className="space-y-1">
        <h3 className="font-semibold">Selected completeness observation</h3>
        <p className="tabular-nums">{formatCount(row.actualEvents)} events recorded · {formatCount(row.expectedEvents)} expected · {row.scoreLabel} completeness</p>
        <p className="text-xs text-muted-foreground">Calculated at <time dateTime={row.calculatedAt}>{formatTimestamp(row.calculatedAt, { precision: "second" })}</time>. Expected events use the session duration and expected event rate. {row.expectedEvents === 0
          ? "With zero expected events, the service scores whether any events were recorded."
          : "The score also includes time coverage."}</p>
        {row.isAutoCalibrated && <p className="text-xs text-muted-foreground">The expected event rate was auto-calibrated from observed activity.</p>}
      </section>
      <section aria-label="Detected intervals" className="space-y-2">
        <h3 ref={evidenceHeading} tabIndex={-1} className="font-semibold">Detected intervals</h3>
        <p className="text-xs text-muted-foreground">Intervals between stream events that reached the detector threshold, grouped by their UTC start date. Different streams can have overlapping gaps. This host keeps detector records in memory, subject to retention and restart.</p>
        {!analysis && !error && <p role="status">Loading detector evidence…</p>}
        {error && <StatusBanner tone="danger" role="alert" title="Gap evidence unavailable" detail={error} />}
        <PanelReload what="gap evidence" failed={error !== null} reload={reload} />
        {analysis && <>
          <p className="text-xs text-muted-foreground">Analyzed at <time dateTime={analysis.analyzedAt}>{formatTimestamp(analysis.analyzedAt, { precision: "second" })}</time></p>
          {analysis.totalGaps === 0 ? <p role="status">No retained detector intervals start on this date. The completeness shortfall can exist without a detected gap.</p> : <>
            <p role="status" className="tabular-nums">Showing {formatCount(start + 1)}–{formatCount(Math.min(start + pageSize, analysis.totalGaps))} of {formatCount(analysis.totalGaps)} detected intervals</p>
            <ol start={start + 1} aria-label="Detected gap records" className="divide-y divide-border">
              {analysis.gaps.slice(start, start + pageSize).map((gap, index) =>
                <li key={start + index} className="space-y-1 py-2">
                  <p className="font-medium">{gap.eventType} · {gap.provider || "Provider unreported"}</p>
                  <p className="break-words font-mono text-xs">From <time dateTime={gap.gapStart}>{formatTimestamp(gap.gapStart, { precision: "millisecond" })}</time> to <time dateTime={gap.gapEnd}>{formatTimestamp(gap.gapEnd, { precision: "millisecond" })}</time></p>
                  <p className="tabular-nums">Duration {gap.duration} · Estimated missed events {Number.isSafeInteger(gap.estimatedMissedEvents) && gap.estimatedMissedEvents >= 0 ? formatCount(gap.estimatedMissedEvents) : "unavailable"}</p>
                  {gap.possibleCause && <p className="text-xs text-muted-foreground">Possible cause (detector inference) · {gap.possibleCause}</p>}
                </li>)}
            </ol>
            {analysis.totalGaps > pageSize && <nav aria-label="Gap evidence pages" className="flex gap-2">
              <Button type="button" size="sm" variant="outline" disabled={page === 0} onClick={() => showPage(page - 1)}>Previous intervals</Button>
              <Button type="button" size="sm" variant="outline" disabled={start + pageSize >= analysis.totalGaps} onClick={() => showPage(page + 1)}>Next intervals</Button>
            </nav>}
          </>}
        </>}
      </section>
    </DrawerBody>
  </Drawer>, document.body);
}
