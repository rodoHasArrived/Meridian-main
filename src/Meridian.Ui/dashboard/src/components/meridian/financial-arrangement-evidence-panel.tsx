import { useEffect, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { exportFinancialArrangementEvidence, replayFinancialArrangementEvidence } from "@/lib/api/financial-arrangement-evidence.api";
import type { FinancialArrangementDefinition, FinancialArrangementPreviewRequest } from "@/types/financial-arrangement.types";
import type {
  FinancialArrangementEvidenceReplay,
  FinancialArrangementEvidenceScenarios,
  FinancialArrangementEvidenceScenarioSelection
} from "@/types/financial-arrangement-evidence.types";

export const ARRANGEMENT_EVIDENCE_MAX_BYTES = 4 * 1024 * 1024;

interface OpenedEvidence {
  file: File;
  raw: string;
  result: FinancialArrangementEvidenceReplay;
}

interface EvidenceOperation {
  id: number;
  kind: "export" | "replay";
  controller: AbortController;
}

function downloadEvidence(blob: Blob) {
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = "financial-arrangement-evidence.json";
  document.body.appendChild(anchor);
  anchor.click();
  anchor.remove();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}

interface Props {
  request: FinancialArrangementPreviewRequest | null;
  /** Calculated hypothetical scenarios for the same request that the download may retain. */
  scenarios?: FinancialArrangementEvidenceScenarioSelection | null;
  /** Offers the reproduced terms to the editable form. The evidence itself stays unchanged. */
  onEditTerms?: (definition: FinancialArrangementDefinition) => void;
}

function scenarioSummary(selection: FinancialArrangementEvidenceScenarioSelection) {
  return [selection.calls ? "hypothetical calls" : null, selection.prepayment ? "the hypothetical prepayment" : null]
    .filter(Boolean).join(" and ");
}

/** Retained call and prepayment scenarios, shown only after the server reproduced them from the packet. */
function RetainedScenarios({ scenarios, currency }: { scenarios: FinancialArrangementEvidenceScenarios; currency: string }) {
  const calls = scenarios.calls;
  const prepayment = scenarios.prepayment;
  const callRows = calls ? [...(calls.toMaturity ? [calls.toMaturity] : []), ...calls.calls] : [];
  return (
    <div className="grid gap-2" aria-label="Reproduced hypothetical scenarios">
      <h5 className="font-medium">Saved hypothetical scenarios</h5>
      {calls ? (
        <DenseDataTable rows={callRows} getRowId={(row) => row.scenarioId} caption={null}
          ariaLabel="Reproduced call scenarios" emptyText="No call scenario was saved."
          columns={[
            { id: "scenario", label: "Scenario", render: (row) => row.exerciseDate
              ? `Hypothetical call ${row.exerciseDate} at ${bondDecimalText(row.callPricePercentOfPar)}% of par`
              : "To maturity (contractual)" },
            { id: "interest", label: "Interest", align: "right", render: (row) => bondDecimalText(row.totals.interest) },
            { id: "premium", label: "Call premium", align: "right", render: (row) => bondDecimalText(row.totals.redemptionPremium ?? "0") },
            { id: "total", label: `Total payments (${currency})`, align: "right", render: (row) => bondDecimalText(row.totals.totalPayments) },
            { id: "delta", label: "Δ vs maturity", align: "right", render: (row) => bondDecimalText(row.totalPaymentsDeltaVsMaturity, row.exerciseDate ? "n/a" : "baseline") },
            { id: "pv", label: "Discounted value", align: "right", render: (row) => bondDecimalText(row.presentValue, "n/a") }
          ]} />
      ) : null}
      {prepayment?.contractual && prepayment.prepaid && scenarios.prepaymentSelection ? (
        <div className="grid gap-1" aria-label="Reproduced prepayment scenario">
          <p>
            Election: {scenarios.prepaymentSelection.application === "RecastInstallments" ? "recast later installments" : "preserve later installments"} ·
            {" "}{scenarios.prepaymentSelection.prepayments.map((p) => `${p.date} ${bondDecimalText(String(p.amount))}`).join(", ")}
          </p>
          <p className="font-mono" aria-label="Reproduced prepayment totals">
            Contractual total {bondDecimalText(prepayment.contractual.totals.totalPayments)} · with prepayment {bondDecimalText(prepayment.prepaid.totals.totalPayments)} ·
            Δ interest {bondDecimalText(prepayment.interestDelta)} · Δ fees {bondDecimalText(prepayment.feesDelta)} · last payment {prepayment.prepaidFinalPaymentDate ?? "n/a"}
          </p>
          <ul className="grid gap-1" aria-label="Reproduced applied prepayments">
            {prepayment.applied.map((a) => (
              <li key={a.date} className="font-mono">{a.date}: prepaid {bondDecimalText(a.amount)} of {bondDecimalText(a.balanceBefore)} · early-repayment fee {bondDecimalText(a.fee)}</li>
            ))}
          </ul>
        </div>
      ) : null}
      <p className="text-muted-foreground">Hypothetical · not a confirmed redemption or prepayment · not option value or fair value · not postable</p>
    </div>
  );
}

/** Keeps complete imported definitions separate from the builder's bounded form. */
export function FinancialArrangementEvidencePanel({ request, scenarios = null, onEditTerms }: Props) {
  const [busy, setBusy] = useState<EvidenceOperation["kind"] | null>(null);
  const [opened, setOpened] = useState<OpenedEvidence | null>(null);
  const [refusal, setRefusal] = useState<FinancialArrangementEvidenceReplay | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const operation = useRef<EvidenceOperation | null>(null);
  const sequence = useRef(0);
  const currentRequest = useRef(request);
  const [includeScenarios, setIncludeScenarios] = useState(true);
  const exportScenarios = includeScenarios ? scenarios : null;
  const currentScenarios = useRef(exportScenarios);

  useEffect(() => {
    currentRequest.current = request;
    currentScenarios.current = exportScenarios;
    if (operation.current?.kind === "export") {
      operation.current.controller.abort();
      operation.current = null;
      setBusy(null);
    }
    setNotice(null);
  }, [request, exportScenarios]);

  useEffect(() => () => {
    operation.current?.controller.abort();
    operation.current = null;
  }, []);

  function begin(kind: EvidenceOperation["kind"]): EvidenceOperation {
    operation.current?.controller.abort();
    const next = { id: ++sequence.current, kind, controller: new AbortController() };
    operation.current = next;
    setBusy(kind);
    setError(null);
    setNotice(null);
    return next;
  }

  const active = (candidate: EvidenceOperation) => operation.current?.id === candidate.id && !candidate.controller.signal.aborted;

  function finish(candidate: EvidenceOperation) {
    if (active(candidate)) {
      operation.current = null;
      setBusy(null);
    }
  }

  function cancel() {
    operation.current?.controller.abort();
    operation.current = null;
    setBusy(null);
    setNotice("Evidence request cancelled.");
  }

  async function exportCurrent() {
    if (!request) return;
    const sourceRequest = request;
    const sourceScenarios = exportScenarios;
    const pending = begin("export");
    try {
      const blob = await exportFinancialArrangementEvidence(sourceScenarios ? { ...sourceRequest, scenarios: sourceScenarios } : sourceRequest,
        { signal: pending.controller.signal });
      if (!active(pending) || currentRequest.current !== sourceRequest || currentScenarios.current !== sourceScenarios) return;
      downloadEvidence(blob);
      setNotice(sourceScenarios ? `Arrangement evidence downloaded with ${scenarioSummary(sourceScenarios)}.` : "Arrangement evidence downloaded.");
    } catch (reason) {
      if (active(pending)) setError(describeApiError(reason, "Arrangement evidence could not be downloaded.").summary);
    } finally {
      finish(pending);
    }
  }

  async function openFile(file: File) {
    const pending = begin("replay");
    setOpened(null);
    setRefusal(null);
    if (file.size === 0 || file.size > ARRANGEMENT_EVIDENCE_MAX_BYTES) {
      setError("Choose a nonempty arrangement evidence JSON file no larger than 4 MiB.");
      finish(pending);
      return;
    }
    try {
      const raw = await file.text();
      if (!active(pending)) return;
      const result = await replayFinancialArrangementEvidence(raw, { signal: pending.controller.signal });
      if (!active(pending)) return;
      if (result.verified && result.packet && result.replay?.isCalculated) {
        setOpened({ file, raw, result });
      } else {
        setRefusal(result);
      }
    } catch (reason) {
      if (active(pending)) setError(describeApiError(reason, "Arrangement evidence could not be opened.").summary);
    } finally {
      finish(pending);
    }
  }

  const reproduced = opened?.result.replay;
  const packet = opened?.result.packet;

  return (
    <section className="grid gap-3 border-t border-border/60 pt-3" aria-label="Portable arrangement evidence">
      <div>
        <h4 className="text-sm font-semibold">Save and reopen arrangement evidence</h4>
        <p className="text-muted-foreground">Download recalculates the current terms and saves the inputs used. Reopen the file to reproduce that saved calculation, including its fees, calendars and curves.</p>
      </div>
      <div className="flex flex-wrap items-end gap-3">
        <Button type="button" size="sm" variant="outline" disabled={!request || busy !== null} aria-busy={busy === "export"} onClick={() => void exportCurrent()}>
          {busy === "export" ? "Preparing evidence…" : "Download arrangement evidence"}
        </Button>
        <label className="grid gap-1 font-medium text-muted-foreground">Open arrangement evidence
          <Input type="file" accept=".json,application/json" aria-label="Open arrangement evidence" onChange={(event) => {
            const file = event.target.files?.[0];
            event.target.value = "";
            if (file) void openFile(file);
          }} />
        </label>
        {busy ? <Button type="button" size="sm" variant="ghost" onClick={cancel}>Cancel evidence request</Button> : null}
      </div>
      {request && scenarios ? (
        <label className="flex items-center gap-2">
          <input type="checkbox" checked={includeScenarios} onChange={(e) => setIncludeScenarios(e.target.checked)} />
          Include the calculated {scenarioSummary(scenarios)} (recalculated and verified when the file is reopened)
        </label>
      ) : null}
      {!request ? <p className="text-muted-foreground">Calculate a supported arrangement above to download its evidence.</p> : null}
      {busy === "replay" ? <p role="status">Reproducing the saved arrangement…</p> : null}
      {notice ? <p role="status">{notice}</p> : null}
      {error ? <StatusBanner tone="danger" role="alert" title="Evidence unavailable" detail={error} /> : null}
      {refusal ? (
        <div className="grid gap-2" role="alert">
          <StatusBanner tone="warning" title="Cash flows could not be reproduced" detail="The file does not establish a complete, supported calculation. No imported amounts are shown as verified." />
          <ul className="list-disc pl-4">{refusal.diagnostics.map((diagnostic, index) => (
            <li key={`${diagnostic.code}:${diagnostic.field}:${index}`}>{diagnostic.code}: {diagnostic.message}</li>
          ))}</ul>
        </div>
      ) : null}
      {opened && packet && reproduced ? (
        <div className="grid gap-2" aria-label="Reproduced arrangement evidence">
          <StatusBanner tone="success" title="Cash flows reproduced" detail="The retained inputs reproduce the saved calculation. This confirms internal consistency; source authenticity and contractual approval are not established." />
          <p>{reproduced.definition.name} · {reproduced.definition.currency} · as of {reproduced.asOfDate}</p>
          <p aria-label="Reproduced knowledge cutoff">{packet.request.knowledgeCutoff
            ? `Knowledge cutoff ${packet.request.knowledgeCutoff}`
            : `Knowledge cutoff defaults to the end of ${reproduced.asOfDate} in UTC.`}</p>
          {reproduced.diagnostics.length > 0 ? (
            <div className="grid gap-1">
              <h5 className="font-medium">Contract diagnostics</h5>
              <ul className="list-disc pl-4" aria-label="Reproduced contract diagnostics">{reproduced.diagnostics.map((diagnostic, index) => (
                <li key={`${diagnostic.code}:${diagnostic.field}:${index}`}>{diagnostic.severity} · {diagnostic.code} · {diagnostic.field}: {diagnostic.message}</li>
              ))}</ul>
            </div>
          ) : null}
          {reproduced.engineResult && reproduced.engineResult.evidence.warnings.length > 0 ? (
            <div className="grid gap-1">
              <h5 className="font-medium">Calculation warnings</h5>
              <ul className="list-disc break-words pl-4" aria-label="Reproduced calculation warnings">{reproduced.engineResult.evidence.warnings.map((warning, index) => (
                <li key={`${warning}:${index}`}>{warning}</li>
              ))}</ul>
            </div>
          ) : null}
          {reproduced.assumptions.length > 0 ? (
            <div className="grid gap-1">
              <h5 className="font-medium">Calculation assumptions</h5>
              <ul className="list-disc pl-4" aria-label="Reproduced calculation assumptions">{reproduced.assumptions.map((assumption, index) => (
                <li key={`${assumption}:${index}`}>{assumption}</li>
              ))}</ul>
            </div>
          ) : null}
          {reproduced.totals ? (
            <p className="font-mono" aria-label="Reproduced arrangement totals">
              Interest {bondDecimalText(reproduced.totals.interest)} · principal {bondDecimalText(reproduced.totals.principal)} · fees {bondDecimalText(reproduced.totals.fees)} · total payments {bondDecimalText(reproduced.totals.totalPayments)}
            </p>
          ) : null}
          <DenseDataTable rows={reproduced.cashFlows.map((line, index) => ({ ...line, evidenceRowId: String(index) }))} getRowId={(row) => row.evidenceRowId} caption={null}
            ariaLabel="Reproduced contractual cash flows" emptyText="No cash flows in the saved calculation window."
            columns={[
              { id: "date", label: "Date", render: (row) => row.date },
              { id: "component", label: "Component", render: (row) => `${row.component} · ${row.componentId}` },
              { id: "amount", label: "Amount", align: "right", render: (row) => bondDecimalText(row.amount) },
              { id: "basis", label: "Basis", render: (row) => row.rateBasis }
            ]} />
          <ul className="grid gap-1" aria-label="Reproduced capability assessment">
            {reproduced.capabilities.map((capability) => <li key={capability.capability}>{capability.level} {capability.capability}: {capability.reason}</li>)}
          </ul>
          {packet.scenarios ? <RetainedScenarios scenarios={packet.scenarios} currency={reproduced.definition.currency} /> : null}
          <p className="break-all font-mono text-muted-foreground">Package {packet.schemaVersion} · {packet.builderVersion} · content {packet.contentHash}</p>
          <p aria-label="Source calculation culture">Source calculation culture: <code>{packet.calculationCulture === "" ? "Invariant" : packet.calculationCulture}</code></p>
          {reproduced.engineResult ? <p className="font-mono text-muted-foreground">{reproduced.engineResult.evidence.engineVersion} · {reproduced.engineResult.evidence.calendars.length} retained calendars · {reproduced.engineResult.evidence.curves.length} retained curves</p> : null}
          <p className="text-muted-foreground">Hypothetical · not postable · no transaction authority. Imported terms remain complete and separate from the editable form above.</p>
          <details className="rounded border border-border/60 p-2">
            <summary>Complete saved terms and calculation evidence</summary>
            <pre className="max-h-80 overflow-auto whitespace-pre-wrap break-all p-2" aria-label="Complete arrangement evidence JSON">{opened.raw}</pre>
          </details>
          {onEditTerms ? (
            <Button type="button" size="sm" variant="outline" className="justify-self-start" onClick={() => onEditTerms(reproduced.definition)}>Edit a copy of these terms</Button>
          ) : null}
          <Button type="button" size="sm" variant="outline" className="justify-self-start" onClick={() => downloadEvidence(new Blob([opened.raw], { type: "application/json" }))}>Download original evidence file</Button>
        </div>
      ) : null}
    </section>
  );
}
