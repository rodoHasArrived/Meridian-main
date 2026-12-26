import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { traceFinancialSource } from "@/lib/reporting-financial-impact-api";
import { redactReportingCredentialText as redact } from "@/lib/reporting-link-safety";
import type { FinancialDependencies, FinancialReference } from "@/types/reporting-financial-impact";
import { EvidenceDisclosure, EvidenceStatus, EvidenceTable, FinancialNotice, ReportLink, runLabel, useRetainedEvidence } from "@/screens/reporting-financial-evidence";

const sources = {
  FinancialTransaction: "Financial transaction", FinancialRevision: "Source revision", StatementRun: "Statement import",
  FinancialImportBatch: "Financial import batch", ClassificationRule: "Classification rule and revision",
  ClassificationDecision: "Classification decision", ClassificationEvidence: "Classification evidence",
  PrimaryAccount: "Source account", EconomicEvent: "Economic event", Journal: "Journal", Line: "Ledger line", Lot: "Lot", Disposal: "Disposal",
  Amortization: "Amortization", Security: "Security", ReconciliationCase: "Reconciliation case", Period: "Accounting period",
  Investor: "Investor", Valuation: "Valuation", Evidence: "Evidence reference", Report: "Report run", Artifact: "Released artifact"
};

export function FinancialTracePanel({ runId, source }: { runId: string; source?: FinancialReference }) {
  const [kind, setKind] = useState("Journal");
  const [id, setId] = useState("");
  const lookup = () => (signal: AbortSignal) => traceFinancialSource(runId, source ?? { kind, id: id.trim() }, signal);
  const trace = useRetainedEvidence<FinancialDependencies>(source ? lookup() : undefined);
  return <div className="space-y-3">
    <p className="text-sm text-muted-foreground">Trace records in this fund and ledger book across accessible reporting periods.
      Missing links and restricted reports may leave additional effects unresolved.</p>
    {!source ? <div className="flex flex-wrap items-end gap-2">
      <label className="grid gap-1 text-sm">Source type
        <Select value={kind} onChange={event => { trace.reset(); setKind(event.target.value); setId(""); }}>
          {Object.entries(sources).map(([key, label]) => <option key={key} value={key}>{label}</option>)}
        </Select>
      </label>
      <label className="grid min-w-0 flex-1 gap-1 text-sm">Retained source ID
        <Input value={id} maxLength={2048} onChange={event => { trace.reset(); setId(event.target.value); }} />
      </label>
      <Button type="button" size="sm" variant="outline" disabled={!id.trim()} busy={trace.busy}
        onClick={() => void trace.run(lookup())}>Trace dependencies</Button>
    </div> : null}
    <EvidenceStatus state={trace} retry={() => void trace.run(lookup())} />
    {trace.data ? <TraceResults data={trace.data} /> : null}
  </div>;
}

function reference(item: FinancialReference) {
  return `${item.kind} · ${item.id}`;
}

function TraceResults({ data }: { data: FinancialDependencies }) {
  return <div className="space-y-2">
    <p role="status" className="break-all text-sm font-medium">{redact(reference(data.source))} · {data.runs.length} reports to review</p>
    {data.gaps.map(gap => <FinancialNotice key={gap} tone="warning" title="Coverage limitation" detail={redact(gap)} />)}
    {data.runs.map(run => <section key={run.report.runId} className="space-y-2 rounded-sm border border-border p-3">
      <h4 className="text-sm font-medium">{run.confidence} · <ReportLink runId={run.report.runId}>{runLabel(run.report)}</ReportLink></h4>
      {run.gaps.map(gap => <p key={gap} className="text-sm text-[var(--orange-dim)]">{redact(gap)}</p>)}
      {run.links.length ? <EvidenceDisclosure label={`Inspect ${run.links.length} retained links`}>
        <EvidenceTable id="dependency-links" title="Retained dependency links" source={`${data.populationHash} · ${run.report.runId}`}
          rows={run.links} fields={[
            { label: "Source", value: row => reference(row.from) },
            { label: "Relationship", value: row => row.relationship },
            { label: "Destination", value: row => reference(row.to) },
            { label: "Support", value: row => row.potential ? "Potential" : "Retained" }
          ]} />
      </EvidenceDisclosure> : null}
    </section>)}
    {data.relatedReportLines.length ? <EvidenceTable id="related-lines" title="Related security lines requiring book verification"
      source={data.populationHash} rows={data.relatedReportLines} fields={[
        { label: "Report", value: row => `${row.reportId} · revision ${row.version}` },
        { label: "Period", value: row => row.period }, { label: "Line", value: row => row.lineKey },
        { label: "Evidence", value: row => row.evidenceId }
      ]} /> : null}
    <p className="break-all font-mono text-xs text-muted-foreground">{data.indexVersion} · {data.populationHash}</p>
  </div>;
}
