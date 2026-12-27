import { VALUE_STATE_LABELS } from "@/lib/format";
import { useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PanelSurface } from "@/components/ui/panel-surface";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import type { BatchChange, BatchControl, BatchDecision, BatchRecord, FinancialBatch } from "@/lib/api/financial-batches.api";

type Assessment = NonNullable<FinancialBatch["assessment"]>;
type Draft = Omit<BatchControl, "count"> & { key: number; count: string };

function initialControls(assessment?: Assessment | null): Draft[] {
  const inputs: BatchControl[] = [...(assessment?.controls ?? [])];
  for (const total of assessment?.totals ?? []) {
    if (!inputs.some(c => c.currency === total.currency && (c.symbol ?? "") === (total.symbol ?? ""))) {
      inputs.push({ currency: total.currency, symbol: total.symbol, opening: "", closing: "", evidence: "" });
    }
  }
  return inputs.map((control, key) => ({ ...control, count: control.count?.toString() ?? "", key }));
}

const options = {
  PossibleDuplicate: [["KeepBoth", "Both occurred"], ["Duplicate", "Exclude incoming duplicate"]],
  Conflict: [["KeepFirst", "Keep earlier row"], ["UseIncoming", "Replace earlier row"]],
  Correction: [["UseIncoming", "Accept corrected economics"]]
} as const;

function Comparison({ name, row }: { name: string; row: BatchRecord }) {
  return <div className="break-words font-mono text-xs tabular-nums">
    <b>{name}</b> · {row.externalTransactionId || "No provider ID"} · {row.tradeDate} · {row.activityType} · {row.cashAmount} {row.currency}
    {row.symbol && <> · {row.quantity} {row.symbol}</>}{row.description && <> · {row.description}</>}
  </div>;
}

function ControlTotals({ assessment, id }: { assessment: Assessment; id: string }) {
  return <TableWorkbench<Assessment["totals"][number]>
    getRowId={t => JSON.stringify([t.currency, t.symbol])} ariaLabel="Statement balance controls" emptyText="No controls yet"
    sourceDescription="Validated statement controls by currency and instrument" workbenchId="statement-batch-controls" sourceKey={id} rows={assessment.totals} maxVisibleRows={null}
    columns={[
      { id: "unit", label: "Unit", render: t => <b>{t.currency} · {t.symbol || "Cash"}</b>, exportValue: t => `${t.currency} ${t.symbol || "cash"}` },
      { id: "count", label: "Count", render: t => t.count, exportValue: t => t.count },
      { id: "increase", label: "Increase", render: t => t.increase, exportValue: t => t.increase },
      { id: "decrease", label: "Decrease", render: t => t.decrease, exportValue: t => t.decrease },
      { id: "open", label: "Source opening", render: t => t.reportedOpening ?? VALUE_STATE_LABELS.unavailable, exportValue: t => t.reportedOpening },
      { id: "close", label: "Source closing", render: t => t.reportedClosing ?? VALUE_STATE_LABELS.unavailable, exportValue: t => t.reportedClosing },
      { id: "variance", label: "Residual", render: t => t.residual ?? "Unchecked", exportValue: t => t.residual },
      { id: "status", label: "Result", render: t => <span className="whitespace-normal">{t.issue ?? "Balanced"}</span>, exportValue: t => t.issue ?? "Balanced" }
    ]} />;
}

interface Props {
  batch: FinancialBatch;
  canEdit: boolean;
  change: (command: BatchChange) => void;
  markDirty: () => void;
}

export function FinancialBatchReview({ batch, canEdit, change, markDirty }: Props) {
  const assessment = batch.assessment;
  const [controls, setControls] = useState(() => initialControls(assessment));
  const [decisions, setDecisions] = useState<Record<string, BatchDecision>>({});
  const [error, setError] = useState("");
  function updateControl(key: number, field: keyof BatchControl, value: string) {
    markDirty();
    setControls(rows => rows.map(row => row.key === key ? { ...row, [field]: value } : row));
  }
  function decide(id: string, field: "rationale" | "decision", value: string) {
    markDirty();
    setDecisions(current => ({ ...current, [id]: { ...(current[id] ?? { candidateId: id, decision: "", rationale: "" }), [field]: value } }));
  }
  function validate() {
    if (controls.some(c => !c.currency.trim() || !c.opening.trim() || !c.closing.trim() || !c.evidence.trim()
        || (c.count && (!/^\d+$/.test(c.count) || Number(c.count) > 2147483647)))) {
      setError("Each control needs a currency, opening, closing and reference. Counts must be nonnegative whole numbers.");
      return;
    }
    const chosen = Object.values(decisions).filter(d => d.decision || d.rationale.trim());
    if (chosen.some(d => !d.decision || !d.rationale.trim())) {
      setError("Choose a resolution and enter a reason for each decision.");
      return;
    }
    setError("");
    change({ action: "Validate", decisions: chosen, controls: controls.map(({ key: _key, count, ...control }) =>
      ({ ...control, count: count === "" ? null : Number(count) })) });
  }
  return <PanelSurface className="flex min-w-0 flex-col gap-3 p-4">
    <h3 className="text-sm font-semibold">Period checks and decisions</h3>
    {assessment ? <>
      <p role="status" className="text-sm tabular-nums">
        {assessment.included} included · {assessment.excluded} excluded · {assessment.duplicates} duplicates · {assessment.corrections} corrections
      </p>
      {assessment.totals.length > 0 && <ControlTotals assessment={assessment} id={`${batch.batchId}-${batch.version}`} />}
      {assessment.findings.length === 100 && <p>Showing the first 100 findings. Resolve them and check again to see the next group.</p>}
      {assessment.findings.map((finding, i) => {
        const id = finding.candidateId;
        const choices = options[finding.code as keyof typeof options];
        return <div key={id || i} className="flex flex-col gap-2 border-l-2 border-warning pl-3 text-sm">
          <p><b>{finding.code}</b> · {finding.message}</p>
          {finding.segmentId && <span className="text-xs text-muted-foreground">{batch.segments.find(s => s.id === finding.segmentId)?.name} · row {finding.sourceRow ?? "unavailable"}</span>}
          {finding.prior && <Comparison name="Previous" row={finding.prior} />}
          {finding.incoming && <Comparison name="Incoming" row={finding.incoming} />}
          {canEdit && id && choices && <div className="grid gap-2 md:grid-cols-2">
            <div>
              <Label htmlFor={`decision-${id}`}>Resolution for row {finding.sourceRow}</Label>
              <Select id={`decision-${id}`} value={decisions[id]?.decision ?? ""} onChange={e => decide(id, "decision", e.target.value)}>
                <option value="">Leave open</option>
                {choices.map(([code, label]) => <option key={code} value={code}>{label}</option>)}
              </Select>
            </div>
            <div>
              <Label htmlFor={`reason-${id}`}>Reason for row {finding.sourceRow}</Label>
              <Input id={`reason-${id}`} value={decisions[id]?.rationale ?? ""} maxLength={1000} onChange={e => decide(id, "rationale", e.target.value)} />
            </div>
          </div>}
        </div>;
      })}
    </> : <p className="text-sm">Run the first check to identify gaps, repeated rows and the cash and position controls this period needs.</p>}
    {controls.length > 0 && <p className="text-xs text-muted-foreground">
      Use an independent report for each currency and instrument. Cash uses signed net movement. Positions use quantities.
      Enter gross decreases as positive amounts. A period without activity needs an explicit count of zero and a closing observation.
    </p>}
    {controls.map((control, i) => <fieldset key={control.key} disabled={!canEdit} className="grid min-w-0 grid-cols-2 gap-2 border-t pt-2 lg:grid-cols-4">
      <legend className="text-xs font-semibold">Control {i + 1}</legend>
      {([["currency", "Currency"], ["symbol", "Symbol (blank for cash)"], ["opening", "Opening"], ["closing", "Closing"],
        ["grossIncrease", "Gross increase (optional)"], ["grossDecrease", "Gross decrease (optional)"],
        ["count", "Count (optional)"], ["evidence", "Evidence reference"]] as const).map(([field, label]) =>
        <div key={field}>
          <Label htmlFor={`control-${i}-${field}`}>{label}</Label>
          <Input id={`control-${i}-${field}`} value={control[field] ?? ""} className="font-mono tabular-nums"
            onChange={e => updateControl(control.key, field, e.target.value)} />
        </div>)}
      {canEdit && <Button type="button" size="sm" variant="outline" onClick={() => {
        markDirty();
        setControls(rows => rows.filter(row => row.key !== control.key));
      }}>Remove control {i + 1}</Button>}
    </fieldset>)}
    {error && <StatusBanner tone="danger" role="alert" title={error} />}
    {canEdit && <div className="flex flex-wrap gap-2">
      <Button type="button" size="sm" variant="outline" onClick={() => {
        markDirty();
        setControls(rows => [...rows, { key: (rows.at(-1)?.key ?? -1) + 1, currency: "", opening: "", closing: "", evidence: "", count: "" }]);
      }}>Add control</Button>
      <Button type="button" size="sm" onClick={validate}>{assessment ? "Save decisions and recheck" : "Check period"}</Button>
    </div>}
  </PanelSurface>;
}
