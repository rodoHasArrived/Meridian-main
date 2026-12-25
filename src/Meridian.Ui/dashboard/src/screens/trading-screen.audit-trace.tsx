import { useId, useMemo, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { TimeText } from "@/components/ui/time-text";
import { executionEventLabel, formatEnumLabel } from "@/lib/display-labels";
import { formatDateTime, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { auditOutcomeTone } from "@/screens/trading-screen.audit-trail.view-model";
import { StrategyRunDecisionTimelinePanel } from "@/screens/strategy-screen.decision-timeline";
import type { AuditTrailExplorerResult, AuditTrailTimelineEntry } from "@/types/execution-audit.types";

const LANE_HEIGHT = 72;
const LEFT = 170;
const STEP = 120;

function eventTime(entry: AuditTrailTimelineEntry): number {
  const time = Date.parse(entry.occurredAt);
  return Number.isFinite(time) ? time : Number.POSITIVE_INFINITY;
}

function relatedByObject(left: AuditTrailTimelineEntry, right: AuditTrailTimelineEntry): boolean {
  if (left.brokerName && right.brokerName && left.brokerName !== right.brokerName) return false;
  return Boolean(left.relatedObjectIds?.includes(right.objectId) || right.relatedObjectIds?.includes(left.objectId));
}

function relationLabel(left: AuditTrailTimelineEntry, right: AuditTrailTimelineEntry): string | null {
  const correlation = left.correlationId?.trim();
  if (correlation && correlation === right.correlationId?.trim()) return "Shared correlation";
  return relatedByObject(left, right) ? "Explicit object reference" : null;
}

function eventColor(entry: AuditTrailTimelineEntry): string {
  const tone = auditOutcomeTone(entry.outcome);
  return tone === "danger" ? "var(--chart-drawdown, #B54B42)"
    : tone === "warning" ? "var(--chart-warning, #986717)"
      : "var(--chart-axis, #606870)";
}

function decisionTimelineKeyFor(runId: string, orderId: string | null): string {
  return orderId ? `order:${runId}:${orderId}` : `run:${runId}`;
}

/**
 * Opens the decision timeline behind the selected event: for an order event, the decision that
 * placed that order (matched by its client order id); for any event of a run, the whole run.
 */
function SelectedEventDecisionTimeline({ runId, orderId, openKey, onToggle }: {
  runId: string;
  orderId: string | null;
  openKey: string | null;
  onToggle: (key: string) => void;
}) {
  const orderKey = orderId ? decisionTimelineKeyFor(runId, orderId) : null;
  const runKey = decisionTimelineKeyFor(runId, null);
  return (
    <div className="mt-3 space-y-2">
      <div className="flex flex-wrap gap-2">
        {orderKey ? <Button type="button" variant="outline" size="sm" aria-expanded={openKey === orderKey} onClick={() => onToggle(orderKey)}>
          {openKey === orderKey ? "Hide" : "Show"} decision behind order {orderId}
        </Button> : null}
        <Button type="button" variant="outline" size="sm" aria-expanded={openKey === runKey} onClick={() => onToggle(runKey)}>
          {openKey === runKey ? "Hide" : "Show"} decision timeline for run {runId}
        </Button>
      </div>
      {orderKey && openKey === orderKey
        ? <StrategyRunDecisionTimelinePanel key={`audit-decisions:${orderKey}`} runId={runId} clientOrderId={orderId} />
        : null}
      {openKey === runKey ? <StrategyRunDecisionTimelinePanel key={`audit-decisions:${runKey}`} runId={runId} /> : null}
    </div>
  );
}

/** This is a view of returned records, not an inferred execution state machine. */
export function ExecutionAuditTrace({ result }: { result: AuditTrailExplorerResult }) {
  const inspectorId = useId();
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [correlationFilter, setCorrelationFilter] = useState("");
  // Which decision timeline is open: a whole run, or the decision behind one order of it.
  const [decisionTimelineKey, setDecisionTimelineKey] = useState<string | null>(null);
  const chronological = useMemo(() => result.entries.map((entry, index) => ({ entry, index }))
    .sort((left, right) => eventTime(left.entry) - eventTime(right.entry) || left.index - right.index)
    .map(({ entry }) => entry), [result.entries]);
  const correlations = [...new Set(chronological.map((entry) => entry.correlationId?.trim()).filter((id): id is string => !!id))].sort();
  const activeCorrelation = correlations.includes(correlationFilter) ? correlationFilter : "";
  const events = activeCorrelation ? chronological.filter((entry) => entry.correlationId?.trim() === activeCorrelation) : chronological;
  const selected = events.find((entry) => entry.auditId === selectedId) ?? events[0];
  const lanes = [...new Set(events.map((entry) => entry.objectKind))];
  const width = Math.max(660, LEFT + events.length * STEP + 30);
  const height = 62 + lanes.length * LANE_HEIGHT;
  const x = (index: number) => LEFT + index * STEP + STEP / 2;
  const y = (entry: AuditTrailTimelineEntry) => 66 + lanes.indexOf(entry.objectKind) * LANE_HEIGHT;
  const selectedIndex = selected ? events.indexOf(selected) : -1;
  const relationshipsAvailable = result.orderIdentityStatus !== "Ambiguous";
  const related = selected && relationshipsAvailable ? chronological.filter((entry) => entry.auditId !== selected.auditId && relationLabel(selected, entry)) : [];
  const missingObjects = selected ? [...new Set(selected.relatedObjectIds ?? [])]
    .filter((id) => !chronological.some((entry) => entry.objectId === id)) : [];
  const missingTimes = events.filter((entry) => !Number.isFinite(eventTime(entry))).length;

  return (
    <section className="rounded-[2px] border border-border p-3" aria-label="Execution action trace" data-testid="execution-action-trace">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h3 className="text-sm font-semibold">Execution action trace</h3>
          <p className="mt-1 max-w-3xl text-xs text-muted-foreground">
            Retained events by object type. Columns follow source timestamps; uniform spacing does not show elapsed time.
            Dashed links show shared correlation or explicit object references, not causality.
          </p>
        </div>
        <label className="flex flex-col gap-1 text-xs text-muted-foreground">
          Correlation in returned records
          <Select value={activeCorrelation}
            onChange={(event) => { setCorrelationFilter(event.target.value); setSelectedId(null); }}>
            <option value="">All returned events</option>
            {correlations.map((id) => <option key={id} value={id}>{id}</option>)}
          </Select>
        </label>
      </div>
      <p className="mt-2 text-xs text-muted-foreground">
        Showing {events.length} of {result.entries.length} returned events · {result.totalMatched} server matches.
        Only returned records are shown; absent stages are not inferred.
      </p>
      {result.totalMatched > result.returned ? <p className="mt-1 text-xs text-warning">Partial trace: earlier matching events may be outside the returned result limit.</p> : null}
      {result.coverageNote ? <p className="mt-1 text-xs text-muted-foreground">{result.coverageNote}</p> : null}
      {result.sourceAvailability?.executionAudit === false ? <p className="mt-1 text-xs text-warning">Execution audit source is unavailable. Returned records do not establish a complete execution history.</p> : null}
      {!relationshipsAvailable ? <p className="mt-1 text-xs text-warning">Order identity is ambiguous across retained sources. Relationship links are suppressed.</p> : null}
      {missingTimes ? <p className="mt-1 text-xs text-warning">{missingTimes} event(s) have no valid timestamp and appear after dated events.</p> : null}
      {events.length ? (
        <>
          <div className="mt-3 overflow-x-auto rounded-[2px] border border-border/60" role="region" aria-label="Execution events by object type" tabIndex={0}>
            <svg width={width} height={height} className="block" role="group" aria-label="Chronological execution events; select a marker to inspect the recorded event">
              {lanes.map((lane, index) => <g key={lane}>
                <text x={10} y={70 + index * LANE_HEIGHT} fontSize={12} fill="currentColor">{formatEnumLabel(lane)}</text>
                <line x1={LEFT} x2={width - 15} y1={66 + index * LANE_HEIGHT} y2={66 + index * LANE_HEIGHT} stroke="var(--chart-grid, #E2DED5)" />
              </g>)}
              {selected && relationshipsAvailable ? events.map((entry, index) => entry.auditId !== selected.auditId && relationLabel(selected, entry) ? (
                <line key={`link-${entry.auditId}`} x1={x(selectedIndex)} y1={y(selected)} x2={x(index)} y2={y(entry)}
                  stroke="var(--chart-axis, #606870)" strokeDasharray="4 4" strokeWidth={1.5} opacity={0.75} aria-hidden="true" />
              ) : null) : null}
              {events.map((entry, index) => {
                const isSelected = entry.auditId === selected?.auditId;
                const time = Number.isFinite(eventTime(entry)) ? formatDateTime(new Date(entry.occurredAt), { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false, timeZone: "UTC" }) : "Undated";
                const date = Number.isFinite(eventTime(entry)) ? formatDateTime(new Date(entry.occurredAt), { month: "short", day: "numeric", year: "numeric", timeZone: "UTC" }) : "Time unavailable";
                const recordedTime = Number.isFinite(eventTime(entry)) ? formatTimestamp(entry.occurredAt, { precision: "second" }) : VALUE_STATE_LABELS.unavailable;
                return <g key={entry.auditId} role="button" tabIndex={0} aria-pressed={isSelected}
                  aria-label={`Inspect event ${index + 1}: ${executionEventLabel(entry.action)} on ${formatEnumLabel(entry.objectKind)} ${entry.objectId}, ${executionEventLabel(entry.outcome)}, ${recordedTime}`}
                  aria-controls={inspectorId} className="cursor-pointer focus:outline-solid focus:outline-2 focus:outline-primary"
                  onClick={() => setSelectedId(entry.auditId)} onKeyDown={(event) => {
                    if (event.key === "Enter" || event.key === " ") { event.preventDefault(); setSelectedId(entry.auditId); }
                  }}>
                  <title>{`${recordedTime} · ${executionEventLabel(entry.action)} · ${entry.objectId} · ${executionEventLabel(entry.outcome)}`}</title>
                  <text x={x(index)} y={20} textAnchor="middle" fill="currentColor" fontSize={12}>{time === "Undated" ? time : `${time} UTC`}</text>
                  <text x={x(index)} y={36} textAnchor="middle" fill="currentColor" fontSize={12}>
                    {date}
                  </text>
                  <circle cx={x(index)} cy={y(entry)} r={isSelected ? 15 : 12} fill={isSelected ? "hsl(var(--primary, 208 17% 19%))" : eventColor(entry)} />
                  <text x={x(index)} y={y(entry) + 4} textAnchor="middle" fill="hsl(var(--primary-foreground, 43 26% 95%))" fontSize={12}>{index + 1}</text>
                  <text x={x(index)} y={y(entry) + 29} textAnchor="middle" fill="currentColor" fontSize={12}>{executionEventLabel(entry.action).length > 15 ? `${executionEventLabel(entry.action).slice(0, 14)}…` : executionEventLabel(entry.action)}</text>
                </g>;
              })}
            </svg>
          </div>
          {selected ? <section id={inspectorId} className="mt-3 rounded-[2px] border border-border/70 bg-secondary/15 p-3" aria-label="Selected execution event" aria-live="polite">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 className="text-sm font-semibold">{executionEventLabel(selected.action)} · {formatEnumLabel(selected.objectKind)} {selected.objectId}</h4>
              <Badge variant={auditOutcomeTone(selected.outcome) === "default" ? "outline" : auditOutcomeTone(selected.outcome)}>{executionEventLabel(selected.outcome)}</Badge>
            </div>
            <dl className="mt-2 grid gap-2 text-xs sm:grid-cols-2 xl:grid-cols-4">
              <div><dt className="text-muted-foreground">Source timestamp</dt><dd className="mt-1 font-mono"><TimeText value={selected.occurredAt} precision="second" fallback={VALUE_STATE_LABELS.unavailable} /></dd></div>
              {[["Actor", selected.actor ?? "System"], ["Correlation", selected.correlationId || VALUE_STATE_LABELS.unavailable], ["Audit record", selected.auditId],
                ["Timestamp basis", selected.metadata?.timestampBasis ? formatEnumLabel(selected.metadata.timestampBasis) : "Source did not specify the timing basis"],
                ["Category", formatEnumLabel(selected.category)], ["Run", selected.runId || VALUE_STATE_LABELS.unavailable], ["Symbol", selected.symbol || VALUE_STATE_LABELS.unavailable], ["Scope", selected.scope || VALUE_STATE_LABELS.unavailable]].map(([label, value]) => (
                <div key={label}><dt className="text-muted-foreground">{label}</dt><dd className="mt-1 break-all font-mono">{value}</dd></div>
              ))}
            </dl>
            {selected.reason || selected.message ? <p className="mt-2 break-words text-xs">{[selected.reason, selected.message].filter(Boolean).join(" · ")}</p> : null}
            {related.length ? <div className="mt-3 flex flex-wrap items-center gap-2" aria-label="Related returned events">
              <span className="text-xs text-muted-foreground">Recorded links:</span>
              {related.map((entry) => <Button key={entry.auditId} type="button" variant="outline" size="sm"
                onClick={() => { setCorrelationFilter(""); setSelectedId(entry.auditId); }} aria-label={`Inspect related event ${entry.auditId}: ${relationLabel(selected, entry)}`}>
                {relationLabel(selected, entry)} · {entry.objectId} · {executionEventLabel(entry.action)}
              </Button>)}
            </div> : <p className="mt-2 text-xs text-muted-foreground">No correlated or explicitly related event is present in the returned records.</p>}
            {missingObjects.length ? <p className="mt-2 break-all text-xs text-warning">Referenced objects without a returned event: {missingObjects.join(", ")}. They may be outside the filter or result limit; their state is unknown.</p> : null}
            {selected.runId ? <SelectedEventDecisionTimeline runId={selected.runId} orderId={selected.orderId?.trim() || null}
              openKey={decisionTimelineKey} onToggle={(key) => setDecisionTimelineKey((current) => current === key ? null : key)} /> : null}
          </section> : null}
        </>
      ) : <p className="mt-3 text-sm text-muted-foreground">No recorded events to visualize.</p>}
    </section>
  );
}
