import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { BondMarketCsvImport } from "@/components/meridian/bond-market-csv-import";
import { BondProviderIntakePanel } from "@/components/meridian/bond-provider-intake-panel";
import { getBondConnectionReadiness, importBondMarketObservations, queryBondMarketObservations } from "@/lib/api/bond-workflow.api";
import { describeApiError } from "@/lib/api-errors";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { BondConnectionCapability, BondMarketObservation } from "@/types/bond-workflow.types";

export function BondMarketInputsPanel({ securityId, accountId, onQuoteSelected, showIntake = true, query = queryBondMarketObservations, importObservations = importBondMarketObservations }: {
  securityId: string; accountId?: string; onQuoteSelected: (quote: BondMarketObservation) => void;
  showIntake?: boolean;
  query?: typeof queryBondMarketObservations; importObservations?: typeof importBondMarketObservations;
}) {
  const id = useId(); const [rows, setRows] = useState<BondMarketObservation[] | null>(null); const [handoff, setHandoff] = useState("");
  const [pending, setPending] = useState(false); const [error, setError] = useState<string | null>(null); const [message, setMessage] = useState<string | null>(null);
  const [readiness, setReadiness] = useState<BondConnectionCapability[] | null>(null);
  const active = useRef<AbortController | null>(null); useEffect(() => () => active.current?.abort(), []);
  async function run(importing: boolean) {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setError(null); setMessage(null); setRows(null); setPending(true);
    try {
      const options = { signal: controller.signal, allowDevelopmentFallback: false };
      if (importing) {
        const request = JSON.parse(handoff) as { observations: unknown[] };
        if (!request || !Array.isArray(request.observations) || !request.observations.length) throw new Error("Supply a nonempty observations array with source evidence and explicit units.");
        const result = await importObservations(request, options);
        if (controller.signal.aborted) return; setMessage(`${result.appendedCount} source observations appended. Exact retries retain their original identity.`);
      }
      const response = await query(securityId, options);
      if (!controller.signal.aborted) setRows(response);
    } catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, "Market inputs unavailable.").summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }
  async function loadReadiness() {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setError(null); setPending(true);
    try { const response = await getBondConnectionReadiness(securityId, accountId, { signal: controller.signal, allowDevelopmentFallback: false }); if (!controller.signal.aborted) setReadiness(response); }
    catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, "Connection readiness unavailable.").summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }
  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Retained quotes, fixings and market inputs</summary><div className="mt-3 space-y-3">
    {showIntake ? <BondProviderIntakePanel /> : null}
    <Button type="button" variant="outline" disabled={pending} onClick={() => void run(false)}>Load retained market inputs</Button>
    <Button type="button" variant="outline" disabled={pending} onClick={() => void loadReadiness()}>Check configured bond input capabilities</Button>
    {error ? <StatusBanner role="alert" tone="danger" title="Market inputs unavailable" detail={error} /> : null}
    {message ? <StatusBanner role="status" tone="info" title={message} /> : null}
    {readiness ? <div><p className="mb-2 text-left text-xs">Configured connection capabilities · entitlement and verification are separate</p><DenseDataTable
      ariaLabel="Configured connection capabilities · entitlement and verification are separate"
      emptyText="No configured connection capabilities are available for this security."
      maxVisibleRows={null}
      rows={readiness.map((row, index) => ({ row, index }))}
      getRowId={({ index }) => String(index)}
      columns={[
        { id: "connection", label: "Connection / provider", render: ({ row }) => <>{row.connectionId} · {row.providerId}</> },
        { id: "capability", label: "Input capability", render: ({ row }) => row.capability },
        { id: "configuration", label: "Configuration", render: ({ row }) => <>{row.implemented ? "Implemented" : "Not implemented"} · {row.configured ? "Configured" : "Not configured"}</> },
        { id: "entitlement", label: "Entitlement", render: ({ row }) => row.entitled === null ? "Unverified" : row.entitled ? "Entitled" : "Not entitled" },
        { id: "evidence", label: "Verification evidence", render: ({ row }) => <>{row.evidenceStatus}{row.verifiedAtUtc ? ` · ${row.verifiedAtUtc}` : ""}</> },
        { id: "availability", label: "Availability", render: ({ row }) => <>{row.usable ? "Usable" : "Unavailable"}{row.blockers.map((blocker, blockerIndex) => <p key={blockerIndex}>{blocker}</p>)}</> }
      ]}
    /></div> : null}
    {rows ? <div><p className="mb-2 text-xs text-muted-foreground">Listed evidence is not validated for this comparison. Selecting a quote does not change the cutoffs; calculation checks eligibility.</p><DenseDataTable
      ariaLabel="Retained bond market observations"
      caption="Retained bond market observations"
      emptyText="No retained observations for this security."
      maxVisibleRows={null}
      rows={rows}
      getRowId={row => row.observationId}
      columns={[
        { id: "category", label: "Category", render: row => row.input.kind },
        { id: "source", label: "Source", render: row => <>{row.input.sourceName} · revision {row.input.revision}<p>Recorded <TimeText value={row.recordedAtUtc} precision="millisecond" fallback="unavailable" /></p></> },
        { id: "economicDate", label: "Economic date", render: row => <>{row.input.economicDate}{row.input.quote ? <p>Observed <TimeText value={row.input.quote.observedAtUtc} precision="millisecond" fallback="unavailable" /></p> : null}</> },
        { id: "value", label: "Value / units", render: row => <>{row.input.rating ?? bondDecimalText(row.input.value)} · {row.input.unit} · {row.input.currency ?? "Currency unavailable"}</> },
        { id: "quote", label: "Quote terms", render: row => row.input.quote ? <>{row.input.quote.category} · {row.input.quote.priceBasis} · settlement {row.input.quote.settlementDate}{row.input.quote.providerYield != null ? <p>Provider yield {bondDecimalText(row.input.quote.providerYield)} · {row.input.quote.providerYieldConvention}</p> : null}</> : "—" },
        { id: "use", label: "Use", render: row => row.input.quote ? <Button type="button" size="sm" variant="outline" onClick={() => onQuoteSelected(row)}>Use retained quote</Button> : "Input evidence" }
      ]}
    /></div> : null}
    <BondMarketCsvImport onStored={() => void run(false)} />
    <details><summary className="cursor-pointer text-sm">Import market-observation evidence</summary><label htmlFor={`${id}-handoff`} className="mt-2 block text-xs text-muted-foreground">JSON observations with provider record/revision, category, economic date, units, source evidence reference and SHA-256. Reference indices use their contractual series identity.</label><textarea id={`${id}-handoff`} className="mt-2 min-h-28 w-full rounded border border-border bg-background p-2 font-mono text-xs" value={handoff} onChange={(e) => { active.current?.abort(); setPending(false); setError(null); setHandoff(e.target.value); }} /><Button type="button" variant="outline" disabled={pending || !handoff.trim()} onClick={() => void run(true)}>Import retained market observations</Button></details>
  </div></details>;
}
