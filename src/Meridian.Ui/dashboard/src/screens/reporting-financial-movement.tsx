import { useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { MovementWaterfall } from "@/components/meridian/income-movement-waterfall";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { Sheet, SheetBody, SheetCloseButton, SheetContent, SheetDescription, SheetHeader, SheetTitle } from "@/components/ui/sheet";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TimeText } from "@/components/ui/time-text";
import { buildFinancialWaterfall, formatIncomeAmount } from "@/lib/income-movement-waterfall";
import { getFinancialCandidates, getFinancialMeasures, getFinancialSupport, loadFinancialMovement } from "@/lib/reporting-financial-impact-api";
import { redactReportingCredentialText as redact } from "@/lib/reporting-link-safety";
import { workstationRouteWithQuery } from "@/lib/workspace";
import type { FinancialContribution, FinancialMovement } from "@/types/reporting-financial-impact";
import { EvidenceDisclosure, EvidenceStatus, EvidenceTable, FinancialNotice, ReportLink, runLabel, useRetainedEvidence } from "@/screens/reporting-financial-evidence";
import { FinancialTracePanel } from "@/screens/reporting-financial-trace";

export function FinancialMovementPanel({ runId }: { runId: string }) {
  const [query] = useSearchParams();
  const saved = query.get("financialMovement");
  return <EvidenceDisclosure key={saved} label="Explain financial statement movements" open={!!saved}>
    {saved ? <SavedMovement runId={runId} id={saved} /> : <BaselinePicker currentRunId={runId} />}
  </EvidenceDisclosure>;
}

function SavedMovement({ runId, id }: { runId: string; id: string }) {
  const load = (signal: AbortSignal) => loadFinancialMovement(runId, id, signal);
  const saved = useRetainedEvidence(load);
  return <div className="space-y-3">
    <ReportLink runId={runId}>Choose another baseline or measure</ReportLink>
    <EvidenceStatus state={saved} retry={() => void saved.run(load)} />
    {saved.data ? <MovementResult comparison={saved.data} /> : null}
  </div>;
}

function BaselinePicker({ currentRunId }: { currentRunId: string }) {
  const runs = useRetainedEvidence(getFinancialCandidates);
  const [prior, setPrior] = useState("");
  const current = runs.data?.find(run => run.runId === currentRunId);
  const baselines = runs.data?.filter(run => run.runId !== currentRunId) ?? [];
  return <div className="space-y-3">
    <EvidenceStatus state={runs} retry={() => void runs.run(getFinancialCandidates)} />
    {runs.data && (!current || !baselines.length) ? <FinancialNotice role="status" tone="warning"
      title="Two accessible financial statement control packs are required"
      detail="Use runs with complete retained journals. Prior publications remain separate from their restatements." /> : null}
    {current && baselines.length ? <>
      <p className="break-words text-sm"><strong>Current publication</strong> · {runLabel(current)}</p>
      <label className="grid gap-1 text-sm">Baseline publication
        <Select value={prior} onChange={event => setPrior(event.target.value)}>
          <option value="">Choose a specific original or restated run</option>
          {baselines.map(run => <option key={run.runId} value={run.runId}>{runLabel(run)}</option>)}
        </Select>
      </label>
      {prior ? <MeasurePicker key={prior} baselineRunId={prior} currentRunId={currentRunId} /> : null}
    </> : null}
  </div>;
}

function MeasurePicker({ baselineRunId, currentRunId }: { baselineRunId: string; currentRunId: string }) {
  const load = (signal: AbortSignal) => getFinancialMeasures(baselineRunId, currentRunId, signal);
  const choices = useRetainedEvidence(load);
  const [statement, setStatement] = useState("");
  const [rowId, setRowId] = useState("");
  const result = useRetainedEvidence<FinancialMovement>();
  const statements = [...new Set(choices.data?.map(row => row.statement))];
  const rows = choices.data?.filter(row => row.statement === statement) ?? [];
  const key = (row: typeof rows[number]) => JSON.stringify([row.rowKey, row.measure]);
  const selected = rows.find(row => key(row) === rowId);
  function compare() {
    if (!selected) return;
    void result.run(signal => loadFinancialMovement(currentRunId, {
      baselineRunId, currentRunId, statement, rowKey: selected.rowKey, measure: selected.measure
    }, signal));
  }
  return <>
    <EvidenceStatus state={choices} retry={() => void choices.run(load)} />
    {choices.data && !statements.length ? <p role="status">No supported measure is present in both reports.</p> : null}
    {statements.length ? <div className="grid items-end gap-3 md:grid-cols-[1fr_2fr_auto]">
      <label className="grid min-w-0 gap-1 text-sm">Financial statement
        <Select value={statement} onChange={event => { result.reset(); setStatement(event.target.value); setRowId(""); }}>
          <option value="">Select a statement</option>
          {statements.map(name => <option key={name} value={name}>{name}</option>)}
        </Select>
      </label>
      <label className="grid min-w-0 gap-1 text-sm">Supported measure
        <Select disabled={!statement} value={rowId} onChange={event => { result.reset(); setRowId(event.target.value); }}>
          <option value="">Select a measure retained in both reports</option>
          {rows.map(row => <option key={key(row)} value={key(row)}>{redact(row.label)} · {row.measure} · {redact(row.rowKey)}</option>)}
        </Select>
      </label>
      <Button type="button" size="sm" busy={result.busy} disabled={!selected} onClick={compare}>Explain movement</Button>
    </div> : null}
    <EvidenceStatus state={result} />
    {result.data ? <MovementResult key={result.data.comparisonId} comparison={result.data} /> : null}
  </>;
}

function MovementResult({ comparison: c }: { comparison: FinancialMovement }) {
  const [selected, setSelected] = useState("");
  const support = c.contributions.find(row => row.contributionId === selected);
  const baseline = c.baseline.report;
  const current = c.current.report;
  const currency = current.currency;
  const model = buildFinancialWaterfall(c);
  const compatible = c.status !== "Incompatible" && c.differences.every(item => item.compatible);
  const reconciled = compatible && c.status === "Reconciled" && !model.reason && !c.warnings.length
    && c.residualAmount === "0" && !c.contributions.some(item => item.kind === "Unexplained");
  const values = [
    ["Baseline", formatIncomeAmount(c.baselineAmount, baseline.currency)],
    ["Explained movement", formatIncomeAmount(compatible ? c.explainedAmount : null, currency, true)],
    ["Unexplained residual", formatIncomeAmount(c.residualAmount, currency, true)],
    ["Current", formatIncomeAmount(c.currentAmount, currency)],
    ["Net movement", formatIncomeAmount(c.movement, currency, true)]
  ];
  return <section className="space-y-3">
    <FinancialNotice role="status" tone={reconciled ? "success" : "warning"}
      title={reconciled ? "Movement reconciled" : compatible ? "Unexplained effects remain" : "Incompatible reports"}
      detail={<>{redact(c.measure.statement)} · {redact(c.measure.label)} · {c.measure.measure}<br />
        <ReportLink runId={baseline.runId}>{runLabel(baseline)}</ReportLink> → <ReportLink runId={current.runId}>{runLabel(current)}</ReportLink></>} />
    {c.warnings.map(message => <p key={message} className="text-sm text-[var(--orange-dim)]">{redact(message)}</p>)}
    <dl className="grid gap-2 sm:grid-cols-2 xl:grid-cols-5">
      {values.map(([label, value]) => <div key={label} className="min-w-0 rounded-sm border border-border p-2">
        <dt className="text-xs text-muted-foreground">{label}</dt>
        <dd className="break-all font-mono text-sm tabular-nums">{value}</dd>
      </div>)}
    </dl>
    {compatible ? <>
      <MovementWaterfall title={c.measure.statement} current={current} model={model} onSupport={setSelected} />
      <EvidenceTable id="movement-journals" title="Signed contributions to the selected measure" source={c.comparisonId}
        currency={currency} rows={c.contributions} fields={[
          { label: "Change", value: row => row.kind }, { label: "Account or activity", value: row => row.category },
          { label: "Publication", value: row => row.sourceRunId === current.runId ? "Current" : "Baseline" },
          { label: "Journal", value: row => row.journalEntryId },
          { label: "Signed amount", value: row => row.amount, currency, signed: true }
        ]} inspect={row => <Button type="button" size="sm" variant="outline" onClick={() => setSelected(row.contributionId)}
          aria-label={`Inspect retained journal ${row.journalEntryId} · ${row.category}`}>Inspect lines</Button>} />
    </> : null}
    <EvidenceDisclosure label="Comparison scope and input checks" open={!compatible}>
      <EvidenceTable id="movement-inputs" title="Comparison input checks" source={c.comparisonId} rows={c.differences} fields={[
        { label: "Dimension", value: row => row.dimension }, { label: "Baseline", value: row => row.baseline },
        { label: "Current", value: row => row.current },
        { label: "Assessment", value: row => `${row.compatible ? "Comparable" : "Incompatible"} · ${row.detail}` }
      ]} />
    </EvidenceDisclosure>
    <p className="break-all text-xs text-muted-foreground">
      <Link className="text-primary underline underline-offset-2"
        to={`/reporting/runs/detail?${new URLSearchParams({ runId: current.runId, financialMovement: c.comparisonId })}`}>
        Reopen this retained bridge
      </Link> · {c.explanationVersion} · <TimeText value={c.retainedAtUtc} precision="second" /> · {c.comparisonId}
    </p>
    {support ? <MovementSupport key={selected} comparison={c} part={support} close={() => setSelected("")} /> : null}
  </section>;
}

function MovementSupport({ comparison, part, close }: {
  comparison: FinancialMovement; part: FinancialContribution; close: () => void;
}) {
  const load = (signal: AbortSignal) => getFinancialSupport(comparison.comparisonId, part, signal);
  const support = useRetainedEvidence(load);
  const run = comparison.current.report.runId === part.sourceRunId ? comparison.current : comparison.baseline;
  const periodId = support.data?.records[0]?.periodId;
  return <Sheet open onOpenChange={open => { if (!open) close(); }}>
    <SheetContent aria-labelledby="movement-support-title" aria-describedby="movement-support-context" className="w-full max-w-2xl">
      <SheetHeader>
        <SheetTitle id="movement-support-title">Retained journal and source evidence</SheetTitle>
        <SheetDescription id="movement-support-context">{runLabel(run.report)} · {redact(part.category)}</SheetDescription>
        <SheetCloseButton onClick={close} />
      </SheetHeader>
      <SheetBody className="space-y-3">
        <EvidenceStatus state={support} retry={() => void support.run(load)} />
        {support.data ? <>
          {periodId ? <Button asChild size="sm" variant="outline">
            <Link to={workstationRouteWithQuery("accountingJournalEntryDetail", {
              ledgerBookId: run.bookId, periodId, journalEntryId: part.journalEntryId, correctionSourceRun: run.report.runId
            })}>Open posted journal and preview correction</Link>
          </Button> : null}
          <p className="text-xs text-muted-foreground">The journal screen checks current access. Opening entries require the report for their original period.</p>
          {support.data.records.map(record => <TechnicalDetails key={record.entryId} open label={redact(record.account)}>
            <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
              {Object.entries(record).map(([field, value]) => <div className="contents" key={field}>
                <dt className="text-muted-foreground">{field.replace(/[A-Z]/g, letter => ` ${letter.toLowerCase()}`)}</dt>
                <dd className="break-all font-mono">{redact(value)}</dd>
              </div>)}
            </dl>
          </TechnicalDetails>)}
          <h4 className="text-sm font-semibold">Source, valuation and checkpoint references</h4>
          <ul className="space-y-1 break-all font-mono text-xs">
            {support.data.evidenceReferences.map(reference => <li key={reference}>{redact(reference)}</li>)}
          </ul>
          <EvidenceDisclosure label="Trace downstream dependencies">
            <FinancialTracePanel runId={part.sourceRunId} source={{ kind: "Journal", id: part.journalEntryId }} />
          </EvidenceDisclosure>
        </> : null}
      </SheetBody>
    </SheetContent>
  </Sheet>;
}
