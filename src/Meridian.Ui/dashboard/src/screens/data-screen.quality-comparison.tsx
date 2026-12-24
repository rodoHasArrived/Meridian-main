import { useId, useState } from "react";
import { createPortal } from "react-dom";
import { Dialog, DialogCloseButton, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { formatUtcTimestamp } from "@/lib/format";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import type { QualityException } from "./data-screen.cell-actions";
import { SOURCE_AGREEMENT_EVENT_TYPES, utcToday } from "./instrument-dossier.source-agreement.view-model";
import { SourceAgreementEvidence } from "./source-agreement-evidence";
import { ProviderAgreementRibbon } from "./provider-agreement-ribbon";

function exceptionDate(value: string) {
  const instant = Date.parse(value);
  if (!/(Z|[+-]\d\d:\d\d)$/i.test(value) || !Number.isFinite(instant)) return "";
  return new Date(instant).toISOString().slice(0, 10);
}

function exceptionTime(value: string) {
  return exceptionDate(value) ? formatUtcTimestamp(new Date(value), { precision: "second" }) : "Time unavailable";
}

export function QualityComparison({ target, close }: { target: QualityException; close: () => void }) {
  const title = useId();
  const description = useId();
  const gap = target.kind === "quality-gap";
  const start = gap ? target.from : target.timestamp;
  const [date, setDate] = useState(() => exceptionDate(start));
  const [event, setEvent] = useState(gap ? target.eventType : "");
  const eventType = SOURCE_AGREEMENT_EVENT_TYPES.find(type => type === event);
  const symbol = target.symbol.trim();

  return createPortal(
    <Dialog open onOpenChange={open => { if (!open) close(); }}>
      <DialogContent aria-labelledby={title} aria-describedby={description} className="relative max-w-6xl! space-y-3">
        <DialogHeader className="pr-10">
          <DialogTitle id={title}>Compare providers · {symbol}</DialogTitle>
          <DialogDescription id={description} className="break-words">
            {gap ? `${target.eventType} gap ${target.gapId} · ${exceptionTime(target.from)} – ${exceptionTime(target.to)}`
              : `Anomaly ${target.anomalyId} · ${exceptionTime(target.timestamp)}`} · {target.provider || "Provider unspecified"}
          </DialogDescription>
          <DialogCloseButton className="absolute right-4 top-4" onClick={close} label="Close provider comparison" />
        </DialogHeader>
        <p className="text-sm">Compare streaming observations for this ticker across one UTC day.
          The result can include observations outside this exception and cannot establish the cause of this {gap ? "gap" : "anomaly"}.</p>
        <div className="grid gap-3 text-sm sm:grid-cols-2">
          <label>Date (UTC)
            <Input type="date" value={date} max={utcToday()} onChange={e => setDate(e.target.value)} />
          </label>
          <label>Event type
            <Select value={eventType ?? ""} placeholder="Choose observations" onChange={e => setEvent(e.target.value)}>
              {SOURCE_AGREEMENT_EVENT_TYPES.map(type => <option key={type} value={type}>{type === "Trade" ? "Trades (price, volume)" : "Quotes (bid, ask)"}</option>)}
            </Select>
          </label>
        </div>
        {symbol && date && date <= utcToday() ? <ProviderAgreementRibbon symbol={symbol} utcDate={date} /> : null}
        {!symbol ? <p role="alert">No market-data ticker was supplied.</p>
          : !date || date > utcToday() ? <p role="status">Choose a valid UTC date through today.</p>
          : !eventType ? <p role="status">Choose trades or quotes to investigate. This exception has no matching comparison type.</p>
          : <SourceAgreementEvidence symbol={symbol} utcDate={date} eventType={eventType}
              exceptionHour={date === exceptionDate(start) ? new Date(start).getUTCHours() : undefined} />}
      </DialogContent>
    </Dialog>, document.body);
}
