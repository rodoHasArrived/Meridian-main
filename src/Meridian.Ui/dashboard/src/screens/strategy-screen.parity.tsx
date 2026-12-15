import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { apiGetJson } from "@/lib/api";
import type { WorkstationFinancialValueDto } from "@/types";
import { runMoney } from "@/lib/strategy-performance";
import { formatDecimal, VALUE_STATE_LABELS } from "@/lib/format";

interface ParityReport {
  runId: string; baselineRunId?: string | null; status: string; inputMode: string;
  baselineNetPnlValue?: WorkstationFinancialValueDto | null; observedNetPnlValue?: WorkstationFinancialValueDto | null;
  baselineFills?: number | null; observedFills?: number | null;
  checks: Array<{ code: string; status: string; message: string }>; journalRoute: string;
  /** Present when a slippage assumption is retained for the run or its parent. */
  cost?: ParityCostComparison | null;
}
/** Basis points of traded value, excluding commissions and fees. Evidence only. */
interface ParityCostComparison {
  assumptionRunId: string; assumptionSource: string; assumedSlippageBasisPoints: number; assumedMarketImpactCoefficient: number;
  filledOrders: number; measuredOrders: number; dispatchToFillBasisPoints?: number | null;
  decisionMeasuredOrders: number; fromDecisionBasisPoints?: number | null; fromDecisionLessAssumedBasisPoints?: number | null;
  status: "no-observed-cost" | "within-assumption" | "above-assumption" | string;
  /** False when a decision-measured order reports no separate slippage charge, so none is added. */
  explicitSlippageIncluded?: boolean;
}
const basisPoints = (value: number | null | undefined, signed = false) =>
  value == null ? VALUE_STATE_LABELS.unavailable : `${formatDecimal(value, 2, { signed })} bp`;
const COST_STATUS_LABELS: Record<string, string> = {
  "no-observed-cost": "No order is measured from a decision price, so nothing is compared",
  "within-assumption": "Observed cost is at or below the assumption",
  "above-assumption": "Observed cost is above the assumption"
};
export function StrategyRunParityPanel({ accountId, runId }: { accountId?: string | null; runId: string }) {
  const [report, setReport] = useState<ParityReport | null>(null); const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    setReport(null); setError(null);
    if (!accountId) return;
    const controller = new AbortController();
    const query = new URLSearchParams({ accountId, runId });
    void apiGetJson<ParityReport>(`/api/execution/strategy-parity?${query}`, { signal: controller.signal, allowDevelopmentFallback: false })
      .then((next) => {
        if (controller.signal.aborted) return;
        if (next?.runId === runId) setReport(next);
        else setError("Account-bound comparison evidence is unavailable for this run.");
      })
      .catch(() => { if (!controller.signal.aborted) setError("Account-bound comparison evidence is unavailable for this run."); });
    return () => controller.abort();
  }, [accountId, runId]);
  return <section className="my-4 space-y-2 rounded border border-border p-3 text-xs" aria-label="Backtest to paper comparison">
    <h4 className="font-semibold">Backtest → paper evidence</h4>
    {!accountId ? <p>Select the run's execution account to inspect comparison evidence.</p> : error ? <p role="status">{error}</p> : report ? <>
      <p>{report.status} · Input: {report.inputMode} · Parent: {report.baselineRunId ?? VALUE_STATE_LABELS.unavailable}</p>
      <dl className="grid grid-cols-2 gap-1"><dt>Parent / observed net P&amp;L</dt><dd>{runMoney(report.baselineNetPnlValue).text} / {runMoney(report.observedNetPnlValue).text}</dd><dt>Parent / observed fills</dt><dd>{report.baselineFills ?? "Unknown"} / {report.observedFills ?? "Unknown"}</dd></dl>
      {report.cost ? <div className="space-y-1 border-t border-border pt-2" data-testid="parity-cost">
        <p className="font-semibold">Assumed and observed slippage</p>
        <p>{COST_STATUS_LABELS[report.cost.status] ?? report.cost.status}.</p>
        <dl className="grid grid-cols-2 gap-1 tabular-nums">
          <dt>Assumed slippage ({report.cost.assumptionSource === "parent-run" ? "parent run" : "this run"})</dt><dd>{basisPoints(report.cost.assumedSlippageBasisPoints)}</dd>
          <dt>Observed against decision prices</dt><dd>{basisPoints(report.cost.fromDecisionBasisPoints)} · {report.cost.decisionMeasuredOrders} of {report.cost.filledOrders} filled orders</dd>
          <dt>Observed less assumed</dt><dd>{basisPoints(report.cost.fromDecisionLessAssumedBasisPoints, true)}</dd>
          <dt>Against dispatch quotes only (not compared)</dt><dd>{basisPoints(report.cost.dispatchToFillBasisPoints)} · {report.cost.measuredOrders} of {report.cost.filledOrders} filled orders</dd>
        </dl>
        <p className="text-muted-foreground">Price cost{report.cost.explicitSlippageIncluded ? " plus slippage charged as separate cash" : report.cost.decisionMeasuredOrders > 0 ? "; not every order reports a separate slippage charge, so none is added" : ""}. Commissions and fees are excluded.{report.cost.assumedMarketImpactCoefficient !== 0 ? " The retained assumptions also model size-dependent impact, which the flat figure leaves out." : ""} This changes no assumption, limit or approval.</p>
      </div> : null}
      <ul>{report.checks.map((check) => <li key={check.code}><strong>{check.status}: </strong>{check.message}</li>)}</ul>
      <Link className="underline" to={report.journalRoute}>Inspect run orders, fills and alert evidence</Link>
    </> : <p role="status">Loading retained comparison evidence…</p>}
    <p className="text-muted-foreground">Agreement is evidence about retained inputs and results. Promotion and live routing retain their separate approval gates.</p>
  </section>;
}
