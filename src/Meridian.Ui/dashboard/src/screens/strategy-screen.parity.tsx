import { Fragment, useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { apiGetJson } from "@/lib/api";
import type { WorkstationFinancialValueDto } from "@/types";
import { runMoney } from "@/lib/strategy-performance";
import { formatDecimal, VALUE_STATE_LABELS } from "@/lib/format";
import { StrategyRunParityCostWaterfall } from "./strategy-screen.parity-waterfall";
import type { ParityBandedVerdict, ParityGapAttribution } from "./strategy-screen.parity-waterfall.view-model";

interface ParityReport {
  runId: string; baselineRunId?: string | null; status: string; inputMode: string;
  baselineNetPnlValue?: WorkstationFinancialValueDto | null; observedNetPnlValue?: WorkstationFinancialValueDto | null;
  baselineFills?: number | null; observedFills?: number | null;
  checks: Array<{ code: string; status: string; message: string }>; journalRoute: string;
  /** Present when a slippage assumption is retained for the run or its parent. */
  cost?: ParityCostComparison | null;
  /** Present when the parent run has the same strategy and parameters. */
  fills?: ParityFillComparison | null;
  /** Cash gap to the parent backtest by cause, over each booking's own economics; absent for older hosts. */
  gap?: ParityGapAttribution | null;
  /** That gap against the configured tolerance bands, beside the strict status. */
  banded?: ParityBandedVerdict | null;
}
/** Filled orders of both runs, paired by symbol and side over the dates both cover. */
interface ParityFillComparison {
  status: "unassessed" | "agrees" | "differences" | string; detail: string;
  from?: string | null; to?: string | null;
  matched: number; backtestOnly: number; observedOnly: number; quantityDifferences: number;
  medianDelaySeconds?: number | null; largestDelaySeconds?: number | null;
  priceEffectBasisPoints?: number | null; commissionDifference?: number | null;
  symbols?: Array<{ symbol: string; matched: number; backtestOnly: number; observedOnly: number }> | null;
}
const FILL_STATUS_LABELS: Record<string, string> = {
  agrees: "Every filled order matches the parent backtest",
  differences: "Filled orders differ from the parent backtest"
};
function delay(seconds: number | null | undefined): string {
  if (seconds == null) return VALUE_STATE_LABELS.unavailable;
  const size = Math.abs(seconds);
  if (size < 1) return "Same time";
  const amount = size < 120 ? `${formatDecimal(size, 0)} s` : size < 7200 ? `${formatDecimal(size / 60, 0)} min` : `${formatDecimal(size / 3600, 1)} h`;
  return `${amount} ${seconds > 0 ? "later" : "earlier"}`;
}
/** Basis points of traded value, excluding commissions and fees. Evidence only. */
interface ParityCostComparison {
  assumptionRunId: string; assumptionSource: string; assumedSlippageBasisPoints: number; assumedMarketImpactCoefficient: number;
  filledOrders: number; measuredOrders: number; dispatchToFillBasisPoints?: number | null;
  decisionMeasuredOrders: number; fromDecisionBasisPoints?: number | null; fromDecisionLessAssumedBasisPoints?: number | null;
  status: "no-observed-cost" | "within-assumption" | "above-assumption" | string;
  /** False when a decision-measured order reports no separate slippage charge, so none is added. */
  explicitSlippageIncluded?: boolean;
  /** What the observed cost is set against: the parent backtest's own decision cost, the average slippage it charged, or the stated slippage. */
  benchmark?: "backtest-decision-cost" | "effective-slippage" | "flat-slippage" | string;
  /** The parent backtest's own fills against its decision prices; null when they carry none. */
  backtestFromDecisionBasisPoints?: number | null;
  backtestMeasuredFills?: number;
  /** Average slippage charged to market fills after scaling by bar range; null when not retained. */
  effectiveSlippageBasisPoints?: number | null;
}
const basisPoints = (value: number | null | undefined, signed = false) =>
  value == null ? VALUE_STATE_LABELS.unavailable : `${formatDecimal(value, 2, { signed })} bp`;
const COST_STATUS_LABELS: Record<string, string> = {
  "no-observed-cost": "No order is measured from a decision price, so nothing is compared",
  "within-assumption": "Observed cost is at or below the assumption",
  "above-assumption": "Observed cost is above the assumption"
};
const BACKTEST_COST_STATUS_LABELS: Record<string, string> = {
  ...COST_STATUS_LABELS,
  "within-assumption": "Observed cost is at or below the backtest's own cost from its decision prices",
  "above-assumption": "Observed cost is above the backtest's own cost from its decision prices"
};
const EFFECTIVE_COST_STATUS_LABELS: Record<string, string> = {
  ...COST_STATUS_LABELS,
  "within-assumption": "Observed cost is at or below the average slippage charged",
  "above-assumption": "Observed cost is above the average slippage charged"
};
const COST_BENCHMARKS: Record<string, { statuses: Record<string, string>; difference: string }> = {
  "backtest-decision-cost": { statuses: BACKTEST_COST_STATUS_LABELS, difference: "Observed less backtest" },
  "effective-slippage": { statuses: EFFECTIVE_COST_STATUS_LABELS, difference: "Observed less average charged" },
  "flat-slippage": { statuses: COST_STATUS_LABELS, difference: "Observed less assumed" }
};
const costBenchmark = (benchmark?: string) => COST_BENCHMARKS[benchmark ?? ""] ?? COST_BENCHMARKS["flat-slippage"];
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
        <p>{costBenchmark(report.cost.benchmark).statuses[report.cost.status] ?? report.cost.status}.</p>
        <dl className="grid grid-cols-2 gap-1 tabular-nums">
          <dt>Assumed slippage ({report.cost.assumptionSource === "parent-run" ? "parent run" : "this run"})</dt><dd>{basisPoints(report.cost.assumedSlippageBasisPoints)}</dd>
          {report.cost.effectiveSlippageBasisPoints != null ? <><dt>Average slippage charged</dt><dd>{basisPoints(report.cost.effectiveSlippageBasisPoints)}</dd></> : null}
          {report.cost.benchmark === "backtest-decision-cost" ? <>
            <dt>Backtest against decision prices</dt><dd>{basisPoints(report.cost.backtestFromDecisionBasisPoints)} · {report.cost.backtestMeasuredFills ?? 0} fills</dd>
          </> : null}
          <dt>Observed against decision prices</dt><dd>{basisPoints(report.cost.fromDecisionBasisPoints)} · {report.cost.decisionMeasuredOrders} of {report.cost.filledOrders} filled orders</dd>
          <dt>{costBenchmark(report.cost.benchmark).difference}</dt><dd>{basisPoints(report.cost.fromDecisionLessAssumedBasisPoints, true)}</dd>
          <dt>Against dispatch quotes only (not compared)</dt><dd>{basisPoints(report.cost.dispatchToFillBasisPoints)} · {report.cost.measuredOrders} of {report.cost.filledOrders} filled orders</dd>
        </dl>
        <p className="text-muted-foreground">Price cost{report.cost.explicitSlippageIncluded ? " plus slippage charged as separate cash" : report.cost.decisionMeasuredOrders > 0 ? "; not every order reports a separate slippage charge, so none is added" : ""}. Commissions and fees are excluded.{report.cost.assumedMarketImpactCoefficient !== 0 && report.cost.benchmark !== "backtest-decision-cost" ? " The retained assumptions also model size-dependent impact, which this figure leaves out." : ""} This changes no assumption, limit or approval.</p>
      </div> : null}
      {report.fills && report.fills.status !== "unassessed" ? <div className="space-y-1 border-t border-border pt-2" data-testid="parity-fills">
        <p className="font-semibold">Fill timing and prices</p>
        <p>{FILL_STATUS_LABELS[report.fills.status] ?? report.fills.status}, {report.fills.from} to {report.fills.to}.</p>
        <dl className="grid grid-cols-2 gap-1 tabular-nums">
          <dt>Orders in both runs</dt><dd>{report.fills.matched}{report.fills.quantityDifferences > 0 ? ` · ${report.fills.quantityDifferences} with different quantities` : ""}</dd>
          <dt>Only in the backtest / only in this run</dt><dd>{report.fills.backtestOnly} / {report.fills.observedOnly}</dd>
          <dt>Median fill time against the backtest</dt><dd>{delay(report.fills.medianDelaySeconds)}</dd>
          <dt>Largest time difference</dt><dd>{delay(report.fills.largestDelaySeconds)}</dd>
          <dt>Price cost against the backtest</dt><dd>{basisPoints(report.fills.priceEffectBasisPoints, true)}</dd>
          <dt>Commission less the backtest's</dt><dd>{report.fills.commissionDifference == null ? VALUE_STATE_LABELS.unavailable : formatDecimal(report.fills.commissionDifference, 2, { signed: true })}</dd>
          {(report.fills.symbols ?? []).filter((row) => row.backtestOnly + row.observedOnly > 0).map((row) => <Fragment key={row.symbol}>
            <dt>{row.symbol} without a counterpart</dt><dd>{row.backtestOnly} backtest / {row.observedOnly} this run</dd>
          </Fragment>)}
        </dl>
      </div> : null}
      <StrategyRunParityCostWaterfall gap={report.gap} banded={report.banded} />
      <ul>{report.checks.map((check) => <li key={check.code}><strong>{check.status}: </strong>{check.message}</li>)}</ul>
      <Link className="underline" to={report.journalRoute}>Inspect run orders, fills and alert evidence</Link>
    </> : <p role="status">Loading retained comparison evidence…</p>}
    <p className="text-muted-foreground">Agreement is evidence about retained inputs and results. Promotion and live routing retain their separate approval gates.</p>
  </section>;
}
