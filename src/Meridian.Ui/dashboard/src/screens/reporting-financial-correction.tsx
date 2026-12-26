import { VALUE_STATE_LABELS } from "@/lib/format";
import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TimeText } from "@/components/ui/time-text";
import { formatIncomeAmount } from "@/lib/income-movement-waterfall";
import { canonicalAmount, getJournalCandidates, loadCorrection, loadImpactRegister } from "@/lib/reporting-financial-impact-api";
import { redactReportingCredentialText as redact } from "@/lib/reporting-link-safety";
import type { CorrectionProposal, CorrectionSimulation, ImpactRegister, JournalIdentity } from "@/types/reporting-financial-impact";
import { EvidenceDisclosure, EvidenceStatus, EvidenceTable, FinancialNotice, ReportLink, runLabel, useRetainedEvidence } from "@/screens/reporting-financial-evidence";
import { FinancialTracePanel } from "@/screens/reporting-financial-trace";

const operations = {
  Reverse: "Reverse the posting",
  ReplaceAmount: "Replace the journal amount",
  SalePrice: "Change the sale price per unit",
  ShortCoverCost: "Change total short cover cost",
  Amortization: "Change the amortization amount"
};

export function JournalCorrectionPanel({ identity, sourceRunId }: { identity: JournalIdentity; sourceRunId?: string }) {
  return <EvidenceDisclosure label="Preview a correction and trace affected reports" open={!!sourceRunId}>
    <JournalReportPicker identity={identity} sourceRunId={sourceRunId} />
  </EvidenceDisclosure>;
}

function JournalReportPicker({ identity, sourceRunId = "" }: { identity: JournalIdentity; sourceRunId?: string }) {
  const load = (signal: AbortSignal) => getJournalCandidates(identity, signal);
  const candidates = useRetainedEvidence(load);
  const [selected, setSelected] = useState(sourceRunId);
  const report = candidates.data?.reports.find(row => row.runId === selected);
  return <div className="space-y-3">
    <p className="text-sm text-muted-foreground">Use a retained financial control pack containing this entire journal
      in its original book and period. The preview saves evidence and leaves the ledger, close and release unchanged.</p>
    <EvidenceStatus state={candidates} retry={() => void candidates.run(load)} />
    {candidates.data ? <>
      {candidates.data.reports.length ? <label className="grid gap-1 text-sm">Retained journal report
        <Select value={report?.runId ?? ""} onChange={event => setSelected(event.target.value)}>
          <option value="">Choose the original or a restated publication</option>
          {candidates.data.reports.map(row => <option key={row.runId} value={row.runId}>{runLabel(row)}</option>)}
        </Select>
      </label> : <FinancialNotice tone="warning" title="No eligible control pack"
        detail="Run the financial statement control pack for this period or request access to a retained one." />}
      {selected && !report ? <p role="alert" className="text-sm">The linked report is unavailable for this posting. Choose another retained report.</p> : null}
      {report ? <div key={report.runId} className="space-y-3">
        <p className="text-sm">{report.accountingBasis} · <ReportLink runId={report.runId}>Open the source report</ReportLink></p>
        <EvidenceDisclosure label="Trace the journal through reports, lots and releases">
          <FinancialTracePanel runId={report.runId} source={{ kind: "Journal", id: identity.journalEntryId.toLowerCase() }} />
        </EvidenceDisclosure>
        {candidates.data.canPreview ? <CorrectionEditor runId={report.runId} journalEntryId={identity.journalEntryId}
          currency={report.currency} canRegister={candidates.data.canRegister} />
          : <p className="text-sm text-muted-foreground">A reporting manager or approver can prepare a correction preview.</p>}
      </div> : null}
    </> : null}
  </div>;
}

function CorrectionEditor({ runId, journalEntryId, currency, canRegister }: {
  runId: string; journalEntryId: string; currency: string; canRegister: boolean;
}) {
  const [operation, setOperation] = useState<CorrectionProposal["operation"]>("Reverse");
  const [amount, setAmount] = useState("");
  const [reason, setReason] = useState("");
  const preview = useRetainedEvidence<CorrectionSimulation>();
  const proposedAmount = operation === "Reverse" ? null : canonicalAmount(amount);
  const invalidAmount = operation !== "Reverse" && !proposedAmount;
  return <div className="space-y-3">
    <div className="grid items-end gap-3 md:grid-cols-2">
      <label className="grid gap-1 text-sm">Proposed correction
        <Select value={operation} onChange={event => {
          preview.reset();
          setOperation(event.target.value as CorrectionProposal["operation"]);
          setAmount("");
        }}>
          {Object.entries(operations).map(([key, label]) => <option key={key} value={key}>{label}</option>)}
        </Select>
      </label>
      {operation !== "Reverse" ? <label className="grid gap-1 text-sm">
        {operation === "SalePrice" ? "Sale price per unit" : "Replacement amount"} ({currency})
        <Input inputMode="decimal" value={amount} maxLength={40} aria-invalid={!!amount && invalidAmount}
          onChange={event => { preview.reset(); setAmount(event.target.value); }} />
      </label> : null}
      <label className="grid gap-1 text-sm md:col-span-2">Reason for correction
        <Input value={reason} maxLength={1000} onChange={event => { preview.reset(); setReason(event.target.value); }} />
      </label>
    </div>
    {invalidAmount && amount ? <p role="alert" className="text-sm">Enter a positive decimal without grouping separators or scientific notation.</p> : null}
    <Button type="button" size="sm" disabled={invalidAmount || !reason.trim()} busy={preview.busy}
      onClick={() => void preview.run(signal => loadCorrection({ runId, journalEntryId, operation, proposedAmount, reason: reason.trim() }, signal))}>
      Preview correction
    </Button>
    <EvidenceStatus state={preview} />
    {preview.data ? <>
      <CorrectionResult preview={preview.data} />
      {canRegister ? <OpenReviews key={preview.data.simulationId} preview={preview.data} /> : null}
    </> : null}
  </div>;
}

export function RetainedCorrection({ simulationId }: { simulationId: string }) {
  const load = (signal: AbortSignal) => loadCorrection(simulationId, signal);
  const preview = useRetainedEvidence(load);
  return <>
    <EvidenceStatus state={preview} retry={() => void preview.run(load)} />
    {preview.data ? <CorrectionResult preview={preview.data} /> : null}
  </>;
}

function CorrectionResult({ preview }: { preview: CorrectionSimulation }) {
  const { simulationId, currency, proposal, result, authority } = preview;
  const current = preview.status === "Current";
  return <section className="space-y-3">
    <FinancialNotice role="status" tone={current && !result.issues.length ? "info" : "warning"}
      title={`${preview.status} preview · ${authority.periodStatus} period · ${currency}`}
      detail={<>
        {operations[proposal.operation]} {proposal.proposedAmount ? formatIncomeAmount(proposal.proposedAmount, currency) : ""} · {redact(proposal.reason)}
        {!current ? <p>Current effects are uncertain. Refresh the source and repeat the preview before relying on these estimates.</p> : null}
        <p>Prepared by {redact(preview.preparedBy)} on <TimeText value={preview.retainedAtUtc} precision="second" /></p>
      </>} />
    <ul className="list-disc space-y-1 pl-5 text-sm">
      {result.requiredActions.map(item => <li key={item}>{redact(item)}</li>)}
      {result.issues.map((issue, i) => <li key={i}><strong>{issue.confidence} · {issue.area}</strong> {redact(issue.detail)}</li>)}
    </ul>
    <EvidenceTable id="correction-postings" title={`Original and proposed journal lines · ${currency}`}
      source={simulationId} rows={result.postings} currency={currency} fields={[
        { label: "Posting", value: row => row.role },
        { label: "Account", value: row => row.account },
        { label: "Debit", value: row => row.debit, currency },
        { label: "Credit", value: row => row.credit, currency },
        { label: "Transaction amounts and rate", value: row => row.transactionCurrency
          ? `${row.transactionCurrency} · debit ${row.transactionDebit} · credit ${row.transactionCredit} · rate ${row.fxRateToFunctional}` : "Functional currency" }
      ]} />
    {result.effects.length ? <EvidenceTable id="correction-effects" title={`Modeled effects · ${currency}`}
      source={simulationId} rows={result.effects} currency={currency} fields={[
        { label: "Measure", value: row => `${row.statement} · ${row.label}` },
        { label: "Before", value: row => row.before, currency },
        { label: "After", value: row => row.after, currency },
        { label: "Change", value: row => row.change, currency, signed: true },
        { label: "Support and method", value: row => `${row.confidence} · ${row.method}` }
      ]} /> : <p className="text-sm">No modeled financial effects are available. The impact remains unknown.</p>}
    <TechnicalDetails label="Retained preview and source versions" contentClassName="space-y-1 break-all font-mono text-xs">
      <p>Preview ID · {simulationId}</p>
      <p>Report · <ReportLink runId={proposal.runId} /> · journal {proposal.journalEntryId}</p>
      <p>Method · {preview.methodVersion} · period {preview.periodId} · version {authority.periodVersion ?? "Unknown"}</p>
      <p>Snapshot · {preview.snapshotHash}</p>
      <p>Checkpoint · {authority.checkpointHash ?? VALUE_STATE_LABELS.unavailable}</p>
      <p>Population · {preview.populationHash}</p>
    </TechnicalDetails>
  </section>;
}

function OpenReviews({ preview }: { preview: CorrectionSimulation }) {
  const [correctionReference, setReference] = useState("");
  const [owner, setOwner] = useState("");
  const [requiredAction, setAction] = useState("");
  const registration = useRetainedEvidence<ImpactRegister>();
  const complete = correctionReference.trim() && owner.trim() && requiredAction.trim();
  if (registration.data) return <FinancialNotice role="status" tone="success" title="Impact reviews registered"
    detail={<ul>{registration.data.history.map(row => <li key={row.impactId}>
      {row.status} · {row.scope.periodId} · <ReportLink runId={row.publication.runId}>Review revision {row.publication.revision} in the register</ReportLink>
    </li>)}</ul>} />;
  return <TechnicalDetails label="Register affected publications for review" contentClassName="space-y-3">
    <FinancialNotice tone="warning" title="Creates review obligations"
      detail="The server checks all accessible affected publications. Each review can block replacement release until independently resolved. Register only an identified correction." />
    <fieldset className="grid gap-3 md:grid-cols-2" disabled={registration.busy}>
      <label className="grid gap-1 text-sm">Correction reference
        <Input maxLength={256} value={correctionReference} onChange={event => setReference(event.target.value)} />
      </label>
      <label className="grid gap-1 text-sm">Review owner
        <Input maxLength={256} value={owner} onChange={event => setOwner(event.target.value)} />
      </label>
      <label className="grid gap-1 text-sm md:col-span-2">Required action
        <Input maxLength={1000} value={requiredAction} onChange={event => setAction(event.target.value)} />
      </label>
    </fieldset>
    <Button type="button" size="sm" disabled={!complete} busy={registration.busy}
      onClick={() => void registration.run(signal => loadImpactRegister({
        simulationId: preview.simulationId, correctionReference: correctionReference.trim(), owner: owner.trim(), requiredAction: requiredAction.trim()
      }, signal))}>Open impact reviews</Button>
    <EvidenceStatus state={registration} />
  </TechnicalDetails>;
}
