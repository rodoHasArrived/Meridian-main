import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { FormRow } from "@/components/ui/form";
import { investigateCashForecast } from "@/lib/api/account-oversight.api";
import type { AccountCashForecastSnapshot, CashForecastImpact, ForecastDependency, OversightScope } from "@/types/account-oversight";

interface InvestigationNavigation {
  onInspect: ((snapshotId: string) => void) | undefined;
}

export function ForecastImpact({ scope, snapshot, onInspect }: InvestigationNavigation & {
  scope: OversightScope; snapshot: AccountCashForecastSnapshot;
}) {
  const id = useId();
  const inputs = snapshot.inputs.flows.filter(flow => flow.status === 0 && flow.securityId && (flow.termsVersionId || flow.flowType === "FactorPaydown"));
  const [version, setVersion] = useState(inputs[0]?.versionId);
  const [result, setResult] = useState<CashForecastImpact>();
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const controller = useRef<AbortController | null>(null);
  useEffect(() => () => controller.current?.abort(), []);
  if (!inputs.length) return null;

  async function investigate() {
    const request = new AbortController();
    controller.current = request;
    setBusy(true); setFailed(false); setResult(undefined);
    try {
      const report = await investigateCashForecast(scope, snapshot.snapshotId, version, { signal: request.signal });
      if (!request.signal.aborted) setResult(report);
    } catch {
      if (!request.signal.aborted) setFailed(true);
    } finally {
      if (!request.signal.aborted) setBusy(false);
    }
  }

  return <section aria-label="Correction investigation" className="space-y-3 rounded-md border p-4 text-sm">
    <h3 className="font-semibold">Correction investigation</h3>
    <p>Select the original input to trace its use across retained forecasts for this account and book. Accounting action requires a separate explicit review.</p>
    <div className="flex flex-wrap items-end gap-3">
      <FormRow label="Instrument revision or factor observation" labelFor={id} className="min-w-0 flex-1">
        <Select id={id} value={version} disabled={busy} onChange={event => { setVersion(event.target.value); setResult(undefined); setFailed(false); }}>
          {inputs.map(flow => <option key={flow.versionId} value={flow.versionId}>{flow.flowId} · {flow.economicDate} · {flow.flowType === "FactorPaydown" ? flow.provenance.sourceEntityId : flow.termsVersionId}</option>)}
        </Select>
      </FormRow>
      <Button variant="outline" disabled={busy} onClick={() => void investigate()}>{busy ? "Tracing dependencies…" : "Investigate impact"}</Button>
    </div>
    {failed && <p role="alert">Could not verify the retained dependencies. Refresh cash history and retry.</p>}
    {result && <div className="space-y-3" aria-live="polite">
      <p>First affected period · <strong>{result.firstAffectedPeriod?.label ?? "Unresolved"}</strong> · {result.completeDependencies} of {result.confirmed.length + result.possible.length} dependencies have complete evidence</p>
      <p className="text-muted-foreground">Coverage requires a confirmed input, projection run and engine, position version, period and review status. Automatic recalculation is disabled.</p>
      <Results onInspect={onInspect} title="Confirmed dependencies" rows={result.confirmed} />
      <Results onInspect={onInspect} title="Possible dependencies" rows={result.possible} />
      <Results onInspect={onInspect} title="Proposed replacements for review" rows={result.proposedReplacements.map(item => item.retainedRevision)} revised />
    </div>}
  </section>;
}

function Results({ title, rows, revised, onInspect }: InvestigationNavigation & { title: string; rows: ForecastDependency[]; revised?: boolean }) {
  return <div>
    <h4 className="font-medium">{title} ({rows.length})</h4>
    {rows.map(({ snapshotId, runId, expectation: flow, periods, reason }) => {
      const receipt = flow.factorReceipt;
      const evidence = flow.provenance.evidence;
      return <div key={snapshotId + flow.versionId} className="space-y-1 border-t py-2 break-words">
        <p className="tabular-nums"><strong>{runId} · {flow.flowId}</strong> · Expected {flow.amount} {flow.currency}
          {flow.flowType === "FactorPaydown" && <> · {revised ? "Revised" : "Original"} face {receipt?.currentFace ?? "unavailable"} {receipt && `· Factor ${receipt.currentFactor} · Held face ${receipt.heldFace}`}</>}</p>
        <p>{flow.economicDate} · {periods.map(period => `${period.label} (${period.status})`).join(", ") || "Period unresolved"} · Source review {evidence.reviewStatus} by {evidence.reviewedBy}</p>
        <p>{receipt ? `Position ${receipt.positionId} · Version ${receipt.positionVersion}` : "Position version unavailable"} · {reason}</p>
        <details className="break-all text-xs text-muted-foreground">
          <summary className="cursor-pointer">Calculation and retained evidence</summary>
          <p>Snapshot {snapshotId} · Expectation {flow.versionId} {flow.supersedesVersionId && `· Supersedes ${flow.supersedesVersionId}`}</p>
          <p>Projection {flow.projectionRunId ?? "unavailable"} · {flow.projectionEngineVersion ?? "Engine unavailable"}</p>
          <p>Security {flow.securityId} · Input {flow.termsVersionId ?? flow.provenance.sourceEntityId} · Evidence {evidence.evidenceId} · {flow.provenance.sourceContentHash}</p>
          <Button variant="outline" size="sm" disabled={!onInspect} disabledReason="Finish or cancel preparation before switching runs."
            onClick={() => onInspect?.(snapshotId)}>Inspect retained run {runId}</Button>
        </details>
      </div>;
    })}
  </div>;
}
