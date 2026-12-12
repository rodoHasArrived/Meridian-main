import { useEffect, useId, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { getSecurityIdentity } from "@/lib/api";
import type { SecurityIdentityDrillIn, SecurityMasterEntry } from "@/types";
import { marketDataTickers, readSourceAgreementDate, readSourceAgreementEventType, SOURCE_AGREEMENT_EVENT_TYPES, utcToday } from "./instrument-dossier.source-agreement.view-model";
import { SourceAgreementEvidence } from "./source-agreement-evidence";

/**
 * Where streaming sources agreed or disagreed about this instrument on one UTC date. The query
 * lives in the URL so the investigation survives reloads and can be linked.
 */
export function InstrumentSourceAgreement({ entry }: { entry: SecurityMasterEntry }) {
  return <DossierComparison key={entry.securityId} entry={entry} />;
}

function DossierComparison({ entry }: { entry: SecurityMasterEntry }) {
  const [retry, setRetry] = useState(0);
  const [params, setParams] = useSearchParams();
  const [identity, setIdentity] = useState<SecurityIdentityDrillIn | null>(null);
  const [identityLoaded, setIdentityLoaded] = useState(false);
  const dateId = useId();
  const eventId = useId();
  const symbolId = useId();
  const dateParam = params.get("sourceDate");
  const date = readSourceAgreementDate(dateParam);
  const utcDate = (dateParam === null || dateParam === date) && date <= utcToday() ? date : "";
  const eventType = readSourceAgreementEventType(params.get("sourceEvent"));

  useEffect(() => {
    const controller = new AbortController();
    setIdentity(null);
    setIdentityLoaded(false);
    getSecurityIdentity(entry.securityId, { signal: controller.signal, allowDevelopmentFallback: false })
      .then(result => { if (!controller.signal.aborted) setIdentity(result?.securityId === entry.securityId ? result : null); })
      .catch(() => undefined)
      .finally(() => { if (!controller.signal.aborted) setIdentityLoaded(true); });
    return () => controller.abort();
  }, [entry.securityId, retry]);

  const tickers = identityLoaded && utcDate ? marketDataTickers(identity, entry, new Date(utcDate)) : [];
  const requested = params.get("sourceSymbol")?.trim().toUpperCase();
  const symbol = requested ? tickers.find(ticker => ticker.value === requested)?.value : tickers.length === 1 ? tickers[0].value : undefined;
  const ticker = tickers.find(item => item.value === symbol);

  const change = (key: "sourceDate" | "sourceEvent" | "sourceSymbol", value: string) => setParams(current => {
    const next = new URLSearchParams(current);
    next.set(key, value);
    return next;
  });

  return <Card><CardHeader>
    <h2 className="card-title font-semibold">Source agreement</h2>
    <CardDescription>What each streaming provider recorded for this instrument, and where their simultaneous observations differed by more than tolerance. No source is ranked or treated as correct.</CardDescription>
  </CardHeader><CardContent className="space-y-4">
    <div className="grid gap-3 md:grid-cols-3">
      <div className="space-y-1 text-sm"><label htmlFor={dateId}>Date (UTC)</label>
        <Input id={dateId} type="date" value={utcDate} max={utcToday()} onChange={event => change("sourceDate", event.target.value)} /></div>
      <div className="space-y-1 text-sm"><label htmlFor={symbolId}>Market-data ticker</label>
        <Select id={symbolId} disabled={!tickers.length} placeholder="Choose ticker" value={symbol ?? ""} onChange={event => change("sourceSymbol", event.target.value)}>
          {tickers.map(item => <option key={item.value} value={item.value}>{item.value}</option>)}
        </Select>
        <p className="text-xs text-muted-foreground">{ticker?.provenance}</p></div>
      <div className="space-y-1 text-sm"><label htmlFor={eventId}>Event type</label>
        <Select id={eventId} value={eventType} onChange={event => change("sourceEvent", event.target.value)}>{SOURCE_AGREEMENT_EVENT_TYPES.map(type => <option key={type} value={type}>{type === "Trade" ? "Trades (price, volume)" : "Quotes (bid, ask)"}</option>)}</Select></div>
    </div>
    {!identityLoaded ? <p role="status">Loading market-data identifiers…</p>
      : !identity ? <div role="alert">Unable to verify this instrument’s identifiers. <Button size="sm" onClick={() => setRetry(n => n + 1)}>Retry identifiers</Button></div>
      : !utcDate ? <p role="alert">Choose a valid UTC date through today to compare sources.</p>
      : !tickers.length ? <p role="status">Security Master records no ticker in force for the entire UTC day. Try another date or review identifier history.</p>
      : !symbol ? <p role="status">{requested ? `Ticker ${requested} is unavailable on this date.` : "Several tickers apply."} Choose a ticker to compare.</p>
      : <>
        <p className="text-xs text-muted-foreground">Observations are matched to this instrument by ticker text {symbol}; streamed events do not carry Security Master identity.</p>
        {symbol && <SourceAgreementEvidence symbol={symbol} utcDate={utcDate} eventType={eventType} />}
      </>}
  </CardContent></Card>;
}
