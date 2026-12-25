import { useEffect, useRef, useState } from "react";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { formatCount, formatUtcTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { getSourceAgreement } from "@/lib/api/source-agreement.api";
import type { SourceAgreementDisagreement, SourceAgreementEventType, SourceAgreementProvider, SourceAgreementResponse } from "@/types/source-agreement.types";
import {
  disagreementCoverage, fieldLabel, formatPercent, formatToleranceMultiple, sourceAgreementStatus, toleranceMultiple, utcTime
} from "./instrument-dossier.source-agreement.view-model";
import { inputFilters, ObservationInputs } from "./source-agreement-inputs";
import { hourLabel, SourceAgreementHours } from "./source-agreement-hours";
import { SourceAgreementSaved } from "./source-agreement-saved";

type LoadState = { kind: "idle" } | { kind: "loading" } | { kind: "ready"; response: SourceAgreementResponse } | { kind: "error"; message: string };

interface Scope {
  symbol: string;
  utcDate: string;
  eventType: SourceAgreementEventType;
  exceptionHour?: number;
}

// Changing scope must remove the previous answer even before the next read effect runs.
export function SourceAgreementEvidence(props: Scope) {
  return <AgreementRead key={JSON.stringify([props.symbol, props.utcDate, props.eventType])} {...props} />;
}

function pairKey(row: SourceAgreementDisagreement) {
  return JSON.stringify([row.provider1, row.provider2].sort());
}

function AgreementRead({ symbol, utcDate, eventType, exceptionHour }: Scope) {
  const [hour, setHour] = useState<number>();
  const [pair, setPair] = useState("");
  const [field, setField] = useState("");
  const [inputFilter, setInputFilter] = useState("");
  const [selected, setSelected] = useState<number>();
  const opener = useRef<HTMLButtonElement>(null);
  const [alertsOnly, setAlertsOnly] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  const [state, setState] = useState<LoadState>({ kind: "idle" });
  const [reload, setReload] = useState(0);
  useEffect(() => {
    if (!symbol) return undefined;
    const controller = new AbortController();
    setState({ kind: "loading" });
    getSourceAgreement(symbol, utcDate, eventType, { signal: controller.signal, ...(hour == null ? {} : { utcHour: hour }) })
      .then(response => { if (!controller.signal.aborted) setState({ kind: "ready", response }); })
      .catch((error: unknown) => {
        if (!controller.signal.aborted) setState({ kind: "error", message: error instanceof Error ? error.message : "Source agreement could not be loaded." });
      });
    return () => controller.abort();
  }, [symbol, utcDate, eventType, reload, hour]);

  function select(next?: number) {
    heading.current?.focus();
    if (hour === next) return;
    setState({ kind: "loading" });
    setSelected(undefined);
    setHour(next);
  }

  const detailScope = hour == null ? "Full UTC day" : `Hour starting ${hourLabel(hour)}`;
  const title = <h3 tabIndex={-1} ref={heading} className="text-sm font-semibold focus-visible:outline" aria-live="polite">
    Difference detail · {detailScope}
  </h3>;
  if (state.kind !== "ready") return <div className="space-y-4">
    {title}
    {state.kind === "error" ? <div role="alert" className="space-y-2">
      <p>{state.message} Nothing is inferred about agreement.</p>
      <Button variant="outline" size="sm" onClick={() => { heading.current?.focus(); setReload(value => value + 1); }}>Retry</Button>
    </div> : <p role="status">Loading source agreement…</p>}
    {hour != null && <Button variant="outline" size="sm" onClick={() => select()}>Return to full day</Button>}
  </div>;

  const response = state.response;
  // Preserve the server's order, direction and repeated records, including timestamp ties.
  const rows = response.disagreements.map((row, index) => ({ ...row, index }));
  const pairs = new Map<string, number>();
  for (const row of rows) {
    const key = pairKey(row);
    pairs.set(key, (pairs.get(key) ?? 0) + 1);
  }
  const fields = [...new Set(rows.map(row => row.field))].sort();
  const criterion = inputFilters.find(option => option.value === inputFilter);
  const matches = rows.filter(row => (!inputFilter || criterion?.matches(row))
    && (!pair || pairKey(row) === pair) && (!field || row.field === field)
    && (!alertsOnly || !row.informational));
  const inspected = selected == null ? null : response.disagreements[selected];
  const alerts = matches.filter(row => !row.informational).length;
  const informationalOnly = response.status === "within-tolerance" && response.informationalDifferenceCount > 0;
  const status = response.hours && response.status === "within-tolerance"
    ? { label: "No retained alerts", badge: "outline" as const, meaning: "Older differences may have been displaced. Verify the underlying observations before use." }
    : informationalOnly
    ? { label: "No alerting differences", badge: "outline" as const, meaning: "Informational differences do not trigger alerts. Review the recorded values before use." }
    : sourceAgreementStatus(response.status);
  const coverage = disagreementCoverage(response);
  const method = response.method;
  const providerColumns: TableWorkbenchColumn<SourceAgreementProvider>[] = [
    { id: "provider", label: "Provider", rowHeader: true, render: row => row.provider, exportValue: row => row.provider },
    { id: "observations", label: "Day observations", numeric: true, render: row => formatCount(row.observationCount), exportValue: row => row.observationCount },
    { id: "first", label: "First observed", render: row => <time dateTime={row.firstObservedAt}>{utcTime(row.firstObservedAt)}</time>, exportValue: row => row.firstObservedAt },
    { id: "last", label: "Last observed", render: row => <time dateTime={row.lastObservedAt}>{utcTime(row.lastObservedAt)}</time>, exportValue: row => row.lastObservedAt },
    { id: "intervals", label: `Intervals over ${method.gapThresholdSeconds}s`, numeric: true, render: row => row.intervalsOverGapThreshold, exportValue: row => row.intervalsOverGapThreshold }
  ];
  const disagreementColumns: TableWorkbenchColumn<typeof rows[number]>[] = [
    { id: "time", label: "Trigger time", rowHeader: true, render: row => <time dateTime={row.observedAt}>{utcTime(row.observedAt)}</time>, exportValue: row => row.observedAt },
    { id: "inputs", label: "Event interval", render: row => row.inputs
      ? <Button size="sm" variant="outline" aria-expanded={selected === row.index}
          aria-label={`Inspect ${row.inputs.separationMilliseconds} ms · ${fieldLabel(row.field)} · ${row.provider1} and ${row.provider2} · difference ${row.index + 1}`}
          onClick={event => { opener.current = event.currentTarget; setSelected(selected === row.index ? undefined : row.index); }}>
          Inspect {row.inputs.separationMilliseconds} ms
        </Button> : VALUE_STATE_LABELS.unavailable,
      exportDisplay: row => row.inputs ? `${row.inputs.separationMilliseconds} ms` : VALUE_STATE_LABELS.unavailable,
      exportValue: row => row.inputs ? `${row.inputs.separationMilliseconds} ms · triggered by ${row.inputs.triggerProvider} · absolute difference ${row.inputs.absoluteDifference}` : "Inputs unavailable" },
    { id: "field", label: "Field", render: row => fieldLabel(row.field), exportValue: row => row.field },
    { id: "first", label: "First source", render: row => <span className="font-mono">{row.provider1} {row.inputs?.firstValue ?? row.value1}</span>,
      exportDisplay: row => `${row.provider1} ${row.inputs?.firstValue ?? row.value1}`,
      exportValue: row => row.inputs ? `${row.provider1} ${row.inputs.firstValue} at ${row.inputs.firstAt}` : `${row.provider1} ${row.value1} (rounded)` },
    { id: "second", label: "Second source", render: row => <span className="font-mono">{row.provider2} {row.inputs?.secondValue ?? row.value2}</span>,
      exportDisplay: row => `${row.provider2} ${row.inputs?.secondValue ?? row.value2}`,
      exportValue: row => row.inputs ? `${row.provider2} ${row.inputs.secondValue} at ${row.inputs.secondAt}` : `${row.provider2} ${row.value2} (rounded)` },
    { id: "relative", label: "Difference", numeric: true, render: row => formatPercent(row.relativeDifferencePercent), exportValue: row => row.relativeDifferencePercent ?? "" },
    { id: "tolerance", label: "Tolerance", numeric: true, render: row => formatPercent(row.tolerancePercent, 3), exportValue: row => row.tolerancePercent ?? "" },
    { id: "multiple", label: "× tolerance", numeric: true, render: row => formatToleranceMultiple(toleranceMultiple(row)), exportValue: row => toleranceMultiple(row) ?? "" },
    { id: "classification", label: "Classification", render: row => row.informational ? "Informational" : `Alert · ${row.severity}`, exportValue: row => row.informational ? "Informational" : row.severity }
  ];
  const key = JSON.stringify([response.symbol, response.utcDate, response.eventType]);
  const scope = `${response.symbol} · ${response.eventType} · ${response.utcDate} UTC · compared ${response.comparedAt}`;
  return <div className="space-y-4" data-source-agreement-status={response.status}>
    {title}
    <section aria-label="Agreement outcome" aria-live="polite" className="space-y-1 rounded-[2px] border border-border p-3">
      <div className="flex flex-wrap items-center gap-2"><Badge variant={status.badge}>{status.label}</Badge>
        <span className="text-sm text-muted-foreground">Day total · {response.eventType} observations · {response.utcDate} (UTC date) · {formatCount(response.comparisonsPerformed)} comparison(s) made</span></div>
      <p className="text-sm">{informationalOnly ? `${response.informationalDifferenceCount} difference(s) recorded for information only.` : response.statusExplanation}</p>
      <p className="text-xs text-muted-foreground">{status.meaning}</p>
      <p className="text-xs text-muted-foreground">Compared <time dateTime={response.comparedAt}>{formatUtcTimestamp(new Date(response.comparedAt), { precision: "second" })}</time> · {method.retention} The monitor keeps up to 1,000 differences per ticker and event type across dates. Older rows may be missing.</p>
    </section>
    {response.providers.length > 0 ? <TableWorkbench workbenchId="instrument-dossier-source-providers" sourceKey={key} rows={response.providers} getRowId={row => row.provider}
      columns={providerColumns} ariaLabel="Observations recorded by each provider" emptyText="No provider observations."
      sourceDescription={`Streaming observations retained by this host · ${scope}`} completePopulation exportLabel="Export provider observations" /> : null}
    <SourceAgreementHours response={response} exceptionHour={exceptionHour} select={select} />
    {response.disagreements.length > 0 ? <div className="space-y-2">
      <h3 className="text-sm font-semibold">Recorded differences · {detailScope}</h3>
      {coverage ? <p className="text-xs text-muted-foreground">{coverage} Export is unavailable for partial results.</p> : null}
      <div className="flex flex-wrap items-end gap-3 text-sm">
        <label>Provider pair
          <Select value={pair} onChange={e => { setSelected(undefined); setPair(e.target.value); }}>
            <option value="">All pairs</option>
            {pair && !pairs.has(pair) && <option value={pair}>Saved pair unavailable</option>}
            {[...pairs].map(([id, count]) => <option key={id} value={id}>{JSON.parse(id).join(" ↔ ")} ({count})</option>)}
          </Select>
        </label>
        <label>Observation field
          <Select value={field} onChange={e => { setSelected(undefined); setField(e.target.value); }}>
            <option value="">All fields</option>
            {field && !fields.includes(field) && <option value={field}>Saved field unavailable</option>}
            {fields.map(name => <option key={name} value={name}>{fieldLabel(name)}</option>)}
          </Select>
        </label>
        <label>Observation inputs
          <Select value={inputFilter} onChange={e => { setSelected(undefined); setInputFilter(e.target.value); }}>
            <option value="">All inputs</option>
            {inputFilter && !criterion && <option value={inputFilter}>Saved filter unavailable</option>}
            {inputFilters.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
          </Select>
        </label>
        <label className="flex items-center gap-2 py-2"><input type="checkbox" checked={alertsOnly} onChange={e => { setSelected(undefined); setAlertsOnly(e.target.checked); }} />Alerts only</label>
        <Button variant="outline" size="sm" onClick={() => { setSelected(undefined); setInputFilter(""); setPair(""); setField(""); setAlertsOnly(false); }}>Clear filters</Button>
      </div>
      <p role="status" className="text-sm tabular-nums">
        {matches.length} of {rows.length} returned · {alerts} {alerts === 1 ? "alert" : "alerts"} · {matches.length - alerts} informational.
        {" "}Filters apply only to returned rows. {rows.some(row => row.inputs) && " Inspect both inputs in Event interval. Use Columns to show it if hidden."}
        {rows.some(row => !row.inputs) && " Where inputs are unavailable, values are rounded to four places."}
      </p>
      {inspected && <ObservationInputs row={inspected} close={() => {
        setSelected(undefined);
        if (opener.current?.isConnected) opener.current.focus();
        else heading.current?.focus();
      }} />}
      <TableWorkbench workbenchId="instrument-dossier-source-disagreements" sourceKey={JSON.stringify([key, hour])} rows={matches}
        filterState={{ pair, field, ...(inputFilter ? { inputFilter } : {}), alertsOnly: String(alertsOnly) }}
        onRestoreFilters={filters => {
          setSelected(undefined);
          setInputFilter(filters.inputFilter ?? "");
          setPair(filters.pair ?? "");
          setField(filters.field ?? "");
          setAlertsOnly(filters.alertsOnly === "true");
        }}
        getRowId={row => String(row.index)} columns={disagreementColumns}
        ariaLabel="Differences recorded between providers" emptyText="No returned differences match the filters. Clear filters to see all returned rows."
        sourceDescription={`${scope} · ${detailScope} by trigger time · monitor lookback ${method.comparisonWindowSeconds}s · pair ${pair || "all"} · field ${field || "all"} · inputs ${criterion?.label ?? "all"} · ${alertsOnly ? "alerts only" : "all classifications"}`} completePopulation={!coverage} exportLabel="Export recorded differences" />
    </div> : null}
    <SourceAgreementSaved response={response} />
    <details className="text-xs text-muted-foreground">
      <summary className="cursor-pointer focus-visible:outline focus-visible:outline-2 focus-visible:outline-offset-2">How sources were compared</summary>
      <ul className="mt-2 list-disc space-y-1 pl-5">
        <li>The monitor checks the last arrival from each source within a {method.comparisonWindowSeconds}-second lookback from the host clock. Trigger time identifies the event that prompted the check. A different source can trigger a repeat. Input times can fall outside the selected hour or day.</li>
        <li>Difference is the absolute difference divided by the larger value. Tolerances in force now{method.assetClass ? ` for asset class ${method.assetClass}` : ""}: price {formatPercent(method.priceTolerancePercent, 3)}, quote {formatPercent(method.quoteTolerancePercent, 3)}, volume {formatPercent(method.volumeTolerancePercent, 3)} ({method.volumeMode}). Each row shows the tolerance in force when it was recorded.</li>
        <li>Intervals over {method.gapThresholdSeconds}s count quiet periods between consecutive observations; a quiet market produces them too, so they are not a count of missing data.</li>
      </ul>
    </details>
  </div>;
}
