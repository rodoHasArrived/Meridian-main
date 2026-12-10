import { useCallback, useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { isApiError } from "@/lib/api-errors";
import {
  getDeclarativeConnectorHealth, getDeclarativeHealthReceipt,
  type DeclarativeConnectorHealth, type DeclarativeHealthReceipt
} from "@/lib/api/declarative-connectors.api";

const signalLabels: Record<string, string> = {
  "shape-drift": "Provider response changed",
  "configuration-regression": "Connector configuration regression",
  throttled: "Provider throttled requests",
  "authentication-failing": "Authentication failed",
  "transport-failing": "Acquisition failed",
  "high-refusal-rate": "High row refusal rate",
  "unresolved-instruments": "Unresolved instruments",
  stale: "Acquisition is stale"
};

const statusLabels: Record<string, string> = {
  healthy: "Healthy", degraded: "Degraded", failing: "Failing", "no-evidence": "No evidence"
};

function ReceiptEvidence({ instanceId, receiptId }: { instanceId: string; receiptId: string }) {
  const [receipt, setReceipt] = useState<DeclarativeHealthReceipt | null>();
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    void getDeclarativeHealthReceipt(instanceId, receiptId, { signal: controller.signal }).then(value => {
      if (!controller.signal.aborted) setReceipt(value);
    }, () => {
      if (!controller.signal.aborted) setFailed(true);
    });
    return () => controller.abort();
  }, [instanceId, receiptId, attempt]);

  if (failed) return <p role="alert">Receipt evidence could not be loaded. <Button size="sm" variant="outline" onClick={() => {
    setFailed(false);
    setAttempt(value => value + 1);
  }}>Retry receipt</Button></p>;
  if (receipt === undefined) return <p role="status">Loading receipt evidence…</p>;
  if (!receipt) return <p role="status">This receipt is unavailable in the retained evidence window.</p>;
  return <dl className="grid gap-x-4 gap-y-1 break-all text-xs sm:grid-cols-[auto_1fr]">
    <dt>Receipt</dt><dd className="font-mono">{receipt.receiptId}</dd>
    <dt>Instance revision</dt><dd className="font-mono">{receipt.instanceRevision}</dd>
    <dt>Definition revision</dt><dd className="font-mono">{receipt.definitionRevision}</dd>
    <dt>Acquisition</dt><dd>{receipt.requestedSymbol} · {receipt.outcome} · {receipt.rowsAdmitted} admitted</dd>
    <dt>Received</dt><dd><TimeText value={receipt.receivedAtUtc} /></dd>
  </dl>;
}

export function DeclarativeConnectorQuality() {
  const [health, setHealth] = useState<DeclarativeConnectorHealth | null>(null);
  const [busy, setBusy] = useState(true);
  const [problem, setProblem] = useState<"restricted" | "unavailable" | null>(null);
  const [openReceipt, setOpenReceipt] = useState<string | null>(null);
  const active = useRef<AbortController | null>(null);
  const refresh = useCallback(async () => {
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    setProblem(null);
    try {
      const result = await getDeclarativeConnectorHealth({ signal: controller.signal });
      if (!controller.signal.aborted) setHealth(result);
    } catch (error) {
      if (!controller.signal.aborted) {
        const restricted = isApiError(error) && (error.status === 401 || error.status === 403);
        setProblem(restricted ? "restricted" : "unavailable");
        setHealth(null);
      }
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }, []);
  useEffect(() => {
    void refresh();
    return () => active.current?.abort();
  }, [refresh]);

  return <section aria-label="Declarative connector health" className="space-y-2 border-t border-border pt-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="text-sm font-semibold">Declarative connector health</h3>
      <PanelReload reload={refresh} failed={problem === "unavailable"} busy={busy} what="connector health" />
    </div>
    {problem === "restricted" && <p className="text-xs text-muted-foreground">Connector evidence requires provider configuration access.</p>}
    {problem === "unavailable" && <StatusBanner role="alert" tone="warning" title="Connector health is unavailable" />}
    {busy && <p role="status" className="text-xs text-muted-foreground">Reading retained connector evidence…</p>}
    {health && !health.evidenceRetained && <p className="text-xs text-muted-foreground">This host has no connector receipt store.</p>}
    {health && health.instances.length === 0 && <p className="text-xs text-muted-foreground">No declarative connector instances found.</p>}
    {health && health.instances.length > 0 && <ul className="space-y-2">
      {health.instances.map(instance => <li key={instance.instanceId} className="space-y-2 rounded border border-border p-3">
        <div className="flex flex-wrap items-baseline gap-x-3 gap-y-1 text-sm">
          <h4 className="break-all font-semibold">{instance.instanceId}</h4>
          <span>{statusLabels[instance.status] ?? instance.status}</span>
          <span className="text-xs text-muted-foreground">Last admitted in retained window <TimeText value={instance.lastAdmittedUtc} fallback="Unavailable" /></span>
        </div>
        {instance.unverifiableEntries > 0 && <p className="text-xs text-muted-foreground">{instance.unverifiableEntries} unverifiable receipts excluded.</p>}
        {instance.signals.length > 0 && <ul className="space-y-2">
          {[...new Map(instance.signals.map(signal => [`${signal.code}:${signal.receiptId ?? ""}`, signal])).values()].map(signal => {
            const key = JSON.stringify([instance.instanceId, signal.code, signal.receiptId]);
            const expanded = openReceipt === key;
            return <li key={key} className="space-y-1 border-t border-border pt-2 text-xs">
              <p><strong>{signalLabels[signal.code] ?? signal.code}</strong> · {signal.severity}</p>
              <p className="text-muted-foreground">{signal.detail}</p>
              {signal.receiptId && <>
                <Button type="button" variant="outline" size="sm" aria-expanded={expanded} onClick={() => setOpenReceipt(expanded ? null : key)}>
                  {expanded ? "Hide receipt" : "Inspect receipt"}
                </Button>
                {expanded && <ReceiptEvidence instanceId={instance.instanceId} receiptId={signal.receiptId} />}
              </>}
            </li>;
          })}
        </ul>}
      </li>)}
    </ul>}
  </section>;
}
