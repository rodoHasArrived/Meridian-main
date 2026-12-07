import { useEffect, useId, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { getSecurityIdentity } from "@/lib/api";
import { formatCount } from "@/lib/format";
import { getSourceAgreement } from "@/lib/api/source-agreement.api";
import type { SecurityIdentityDrillIn, SecurityMasterEntry } from "@/types";
import type { SourceAgreementDisagreement, SourceAgreementProvider, SourceAgreementResponse } from "@/types/source-agreement.types";
import {
  disagreementCoverage, fieldLabel, formatPercent, marketDataTickers, readSourceAgreementDate, readSourceAgreementEventType,
  SOURCE_AGREEMENT_EVENT_TYPES, sourceAgreementStatus, toleranceMultiple, utcTime, utcToday
} from "./instrument-dossier.source-agreement.view-model";

type LoadState = { kind: "idle" } | { kind: "loading" } | { kind: "ready"; response: SourceAgreementResponse } | { kind: "error"; message: string };

/**
 * Where streaming sources agreed or disagreed about this instrument on one UTC date. The query
 * lives in the URL so the investigation survives reloads and can be linked.
 */
export function InstrumentSourceAgreement({ entry }: { entry: SecurityMasterEntry }) {
  const [params, setParams] = useSearchParams();
  const [identity, setIdentity] = useState<SecurityIdentityDrillIn | null>(null);
  const [identityLoaded, setIdentityLoaded] = useState(false);
  const [state, setState] = useState<LoadState>({ kind: "idle" });
  const [reload, setReload] = useState(0);
  const dateId = useId();
  const eventId = useId();
  const symbolId = useId();
  const utcDate = readSourceAgreementDate(params.get("sourceDate"));
  const eventType = readSourceAgreementEventType(params.get("sourceEvent"));

  useEffect(() => {
    const controller = new AbortController();
    setIdentity(null);
    setIdentityLoaded(false);
    getSecurityIdentity(entry.securityId, { signal: controller.signal, allowDevelopmentFallback: false })
      .then(result => { if (!controller.signal.aborted) setIdentity(result); })
      .catch(() => undefined)
      .finally(() => { if (!controller.signal.aborted) setIdentityLoaded(true); });
    return () => controller.abort();
  }, [entry.securityId]);

  const tickers = identityLoaded ? marketDataTickers(identity, entry) : [];
  const requested = params.get("sourceSymbol")?.trim().toUpperCase();
  const symbol = tickers.find(ticker => ticker.value === requested)?.value ?? tickers[0]?.value ?? null;
  const ticker = tickers.find(item => item.value === symbol);

  useEffect(() => {
    if (!symbol) return undefined;
    const controller = new AbortController();
    setState({ kind: "loading" });
    getSourceAgreement(symbol, utcDate, eventType, { signal: controller.signal })
      .then(response => { if (!controller.signal.aborted) setState({ kind: "ready", response }); })
      .catch((error: unknown) => {
        if (!controller.signal.aborted) setState({ kind: "error", message: error instanceof Error ? error.message : "Source agreement could not be loaded." });
      });
    return () => controller.abort();
  }, [symbol, utcDate, eventType, reload]);

  const change = (key: "sourceDate" | "sourceEvent" | "sourceSymbol", value: string) => setParams(current => {
    const next = new URLSearchParams(current);
    if (value) next.set(key, value); else next.delete(key);
    return next;
  });

  return <Card><CardHeader>
    <h2 className="card-title font-semibold">Source agreement</h2>
    <CardDescription>What each streaming provider recorded for this instrument, and where their simultaneous observations differed by more than tolerance. No source is ranked or treated as correct.</CardDescription>
  </CardHeader><CardContent className="space-y-4">
    {!identityLoaded ? <p role="status">Loading market-data identifiers…</p> : tickers.length === 0
      ? <p>Source agreement is unavailable: the Security Master records no ticker in force for this instrument, and market-data observations are keyed by ticker. No symbol was guessed from the display name.</p>
      : <>
        <div className="grid gap-3 md:grid-cols-3">
          <div className="space-y-1 text-sm"><label htmlFor={symbolId}>Market-data ticker</label>
            <Select id={symbolId} value={symbol ?? ""} onChange={event => change("sourceSymbol", event.target.value)}>{tickers.map(item => <option key={item.value} value={item.value}>{item.value}</option>)}</Select>
            <p className="text-xs text-muted-foreground">{ticker?.provenance}</p></div>
          <div className="space-y-1 text-sm"><label htmlFor={dateId}>Date (UTC)</label>
            <Input id={dateId} type="date" value={utcDate} max={utcToday()} onChange={event => change("sourceDate", event.target.value)} /></div>
          <div className="space-y-1 text-sm"><label htmlFor={eventId}>Event type</label>
            <Select id={eventId} value={eventType} onChange={event => change("sourceEvent", event.target.value)}>{SOURCE_AGREEMENT_EVENT_TYPES.map(type => <option key={type} value={type}>{type === "Trade" ? "Trades (price, volume)" : "Quotes (bid, ask)"}</option>)}</Select></div>
        </div>
        <p className="text-xs text-muted-foreground">Observations are matched to this instrument by ticker text {symbol}; streamed events do not carry Security Master identity.</p>
        {state.kind === "loading" || state.kind === "idle" ? <p role="status">Loading source agreement…</p> : null}
        {state.kind === "error" ? <div role="alert" className="space-y-2"><p>{state.message} Nothing is inferred about agreement.</p><Button variant="outline" size="sm" onClick={() => setReload(value => value + 1)}>Retry</Button></div> : null}
        {state.kind === "ready" ? <SourceAgreementResult response={state.response} /> : null}
      </>}
  </CardContent></Card>;
}

function SourceAgreementResult({ response }: { response: SourceAgreementResponse }) {
  const status = sourceAgreementStatus(response.status);
  const coverage = disagreementCoverage(response);
  const method = response.method;
  const providerColumns: TableWorkbenchColumn<SourceAgreementProvider>[] = [
    { id: "provider", label: "Provider", rowHeader: true, render: row => row.provider, exportValue: row => row.provider },
    { id: "observations", label: "Observations", numeric: true, render: row => formatCount(row.observationCount), exportValue: row => row.observationCount },
    { id: "first", label: "First observed", render: row => <time dateTime={row.firstObservedAt}>{utcTime(row.firstObservedAt)}</time>, exportValue: row => row.firstObservedAt },
    { id: "last", label: "Last observed", render: row => <time dateTime={row.lastObservedAt}>{utcTime(row.lastObservedAt)}</time>, exportValue: row => row.lastObservedAt },
    { id: "intervals", label: `Intervals over ${method.gapThresholdSeconds}s`, numeric: true, render: row => row.intervalsOverGapThreshold, exportValue: row => row.intervalsOverGapThreshold }
  ];
  const disagreementColumns: TableWorkbenchColumn<SourceAgreementDisagreement>[] = [
    { id: "time", label: "Observed", rowHeader: true, render: row => <time dateTime={row.observedAt}>{utcTime(row.observedAt)}</time>, exportValue: row => row.observedAt },
    { id: "field", label: "Field", render: row => fieldLabel(row.field), exportValue: row => row.field },
    { id: "first", label: "First source", render: row => <span className="font-mono">{row.provider1} {row.value1}</span>, exportValue: row => `${row.provider1} ${row.value1}` },
    { id: "second", label: "Second source", render: row => <span className="font-mono">{row.provider2} {row.value2}</span>, exportValue: row => `${row.provider2} ${row.value2}` },
    { id: "relative", label: "Difference", numeric: true, render: row => formatPercent(row.relativeDifferencePercent), exportValue: row => row.relativeDifferencePercent ?? "" },
    { id: "tolerance", label: "Tolerance", numeric: true, render: row => formatPercent(row.tolerancePercent, 3), exportValue: row => row.tolerancePercent ?? "" },
    { id: "multiple", label: "× tolerance", numeric: true, render: row => { const multiple = toleranceMultiple(row); return multiple == null ? "Not recorded" : `${multiple.toFixed(1)}×`; }, exportValue: row => toleranceMultiple(row) ?? "" },
    { id: "classification", label: "Classification", render: row => row.informational ? "Informational" : `Alert · ${row.severity}`, exportValue: row => row.informational ? "Informational" : row.severity }
  ];
  const key = JSON.stringify([response.symbol, response.utcDate, response.eventType]);
  return <div className="space-y-4" data-source-agreement-status={response.status}>
    <section aria-label="Agreement outcome" className="space-y-1 rounded-[2px] border border-border p-3">
      <div className="flex flex-wrap items-center gap-2"><Badge variant={status.badge}>{status.label}</Badge>
        <span className="text-sm text-muted-foreground">{response.eventType} observations · {response.utcDate} (UTC date) · {formatCount(response.comparisonsPerformed)} comparison(s) made</span></div>
      <p className="text-sm">{response.statusExplanation}</p>
      <p className="text-xs text-muted-foreground">{status.meaning}</p>
    </section>
    {response.providers.length > 0 ? <TableWorkbench workbenchId="instrument-dossier-source-providers" sourceKey={key} rows={response.providers} getRowId={row => row.provider}
      columns={providerColumns} ariaLabel="Observations recorded by each provider" emptyText="No provider observations."
      sourceDescription={`Streaming observations retained by this host for ${response.symbol} on ${response.utcDate} (UTC)`} completePopulation exportLabel="Export provider observations" /> : null}
    {response.disagreements.length > 0 ? <div className="space-y-2">
      <h3 className="text-sm font-semibold">Recorded differences</h3>
      {coverage ? <p className="text-xs text-muted-foreground">{coverage}</p> : null}
      <TableWorkbench workbenchId="instrument-dossier-source-disagreements" sourceKey={key} rows={response.disagreements}
        getRowId={row => `${row.observedAt}:${row.field}:${row.provider1}:${row.provider2}`} columns={disagreementColumns}
        ariaLabel="Differences recorded between providers" emptyText="No recorded differences."
        sourceDescription={`Differences between providers' latest observations within ${method.comparisonWindowSeconds} seconds`} completePopulation={!coverage} exportLabel="Export recorded differences" />
    </div> : null}
    <details className="text-xs text-muted-foreground">
      <summary className="cursor-pointer focus-visible:outline focus-visible:outline-2 focus-visible:outline-offset-2">How sources were compared</summary>
      <ul className="mt-2 list-disc space-y-1 pl-5">
        <li>Each provider's latest observation is compared with every other provider's when both arrived within {method.comparisonWindowSeconds} seconds.</li>
        <li>Difference is the absolute difference divided by the larger value. Tolerances in force now{method.assetClass ? ` for asset class ${method.assetClass}` : ""}: price {formatPercent(method.priceTolerancePercent, 3)}, quote {formatPercent(method.quoteTolerancePercent, 3)}, volume {formatPercent(method.volumeTolerancePercent, 3)} ({method.volumeMode}). Each row shows the tolerance in force when it was recorded.</li>
        <li>Intervals over {method.gapThresholdSeconds}s count quiet periods between consecutive observations; a quiet market produces them too, so they are not a count of missing data.</li>
        <li>{method.retention}</li>
      </ul>
    </details>
  </div>;
}
