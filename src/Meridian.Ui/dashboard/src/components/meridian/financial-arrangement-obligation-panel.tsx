import { BorrowerCoverage } from "./financial-arrangement-coverage";
import { useEffect, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import {
  buildFinancialArrangementObligationLadder,
  compareFinancialArrangementPeriods
} from "@/lib/api/financial-arrangement-obligations.api";
import type { BondDecimal } from "@/types/bond-analytics.types";
import type { ArrangementRateUnit, FinancialArrangementDefinition } from "@/types/financial-arrangement.types";
import type {
  ArrangementObligationCertainty,
  ArrangementLadderBucket,
  ArrangementPeriodComparisonRow,
  FinancialArrangementObligationLadder,
  FinancialArrangementPeriodComparison
} from "@/types/financial-arrangement-obligations.types";

export interface FinancialArrangementObligationPanelProps {
  /** Arrangements the analyst added to the comparison; the first is the baseline. */
  alternatives: FinancialArrangementDefinition[];
  discountRate?: string | null;
  rateUnit?: ArrangementRateUnit | null;
}

const certaintyLabel: Record<ArrangementObligationCertainty, string> = {
  Contractual: "Contractual",
  ProjectedFromCurve: "Projected (forward curve)",
  ProjectedFromAssumedDraws: "Projected (assumed draws)"
};
const BUCKETS: ArrangementLadderBucket[] = ["Month", "Quarter", "Year"];
/** The unsigned magnitude of an exact decimal, for sentences that already say "more" or "less". */
const magnitude = (value: BondDecimal) => typeof value === "number" ? Math.abs(value) : value.trim().replace(/^-/, "");
const earliestStart = (alternatives: FinancialArrangementDefinition[]) =>
  alternatives.map((a) => a.startDate).filter(Boolean).sort()[0] ?? "";

/**
 * Explains a comparison by payment date and lays the same arrangements on one obligation ladder.
 * Both are server calculations over the shared engine. They are hypothetical reads: no cash is
 * reserved, no record is written and nothing here is settled cash or a valuation.
 */
export function FinancialArrangementObligationPanel({ alternatives, discountRate, rateUnit }: FinancialArrangementObligationPanelProps) {
  const [periods, setPeriods] = useState<FinancialArrangementPeriodComparison | null>(null);
  const [ladder, setLadder] = useState<FinancialArrangementObligationLadder | null>(null);
  const [asOfDate, setAsOfDate] = useState(() => earliestStart(alternatives));
  const [bucket, setBucket] = useState<ArrangementLadderBucket>("Month");
  const [busy, setBusy] = useState<"periods" | "ladder" | null>(null);
  const [error, setError] = useState<string | null>(null);
  const inFlight = useRef<AbortController | null>(null);
  const inFlightKind = useRef<"periods" | "ladder" | null>(null);
  /** A changed ladder input invalidates a pending ladder so an earlier as-of date never reappears. */
  const changeLadderInput = (apply: () => void) => {
    if (inFlightKind.current === "ladder") { inFlight.current?.abort(); setBusy(null); }
    setLadder(null);
    apply();
  };

  useEffect(() => {
    inFlight.current?.abort();
    setBusy(null);
    setPeriods(null);
    setLadder(null);
    setAsOfDate((current) => current || earliestStart(alternatives));
  }, [alternatives]);
  useEffect(() => () => inFlight.current?.abort(), []);

  async function run<T>(kind: "periods" | "ladder", call: (signal: AbortSignal) => Promise<T>, apply: (value: T) => void, failure: string) {
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    inFlightKind.current = kind;
    setBusy(kind);
    setError(null);
    try {
      const value = await call(controller.signal);
      if (!controller.signal.aborted) apply(value);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, failure).summary);
    } finally {
      if (inFlight.current === controller) { setBusy(null); inFlightKind.current = null; }
    }
  }

  const explain = () => run("periods", (signal) => compareFinancialArrangementPeriods({
    alternatives,
    discountRate: discountRate?.trim() ? discountRate.trim() : null,
    discountRateUnit: discountRate?.trim() ? rateUnit ?? null : null
  }, { signal }), setPeriods, "The comparison could not be explained by period.");

  const lay = () => run("ladder", (signal) => buildFinancialArrangementObligationLadder({ arrangements: alternatives, asOfDate, bucket }, { signal }),
    setLadder, "The obligation ladder could not be built.");

  const names = periods?.summary.rows.map((row) => row.name) ?? [];
  return (
    <div className="grid gap-2 border-t border-border/60 pt-3" aria-label="Arrangement obligations">
      <div className="flex flex-wrap items-end gap-2">
        <Button type="button" size="sm" variant="outline" disabled={alternatives.length < 2 || busy !== null} aria-busy={busy === "periods"} onClick={() => void explain()}>
          {busy === "periods" ? "Explaining…" : "Explain by period"}
        </Button>
        <label className="grid gap-1 font-medium text-muted-foreground">Ladder as of
          <Input aria-label="Ladder as of" type="date" required value={asOfDate} onChange={(e) => { const value = e.target.value; changeLadderInput(() => setAsOfDate(value)); }} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Bucket
          <Select aria-label="Ladder bucket" value={bucket} onChange={(e) => { const value = e.target.value as ArrangementLadderBucket; changeLadderInput(() => setBucket(value)); }}>
            {BUCKETS.map((b) => <option key={b} value={b}>{b}</option>)}
          </Select>
        </label>
        <Button type="button" size="sm" variant="outline" disabled={alternatives.length < 1 || !asOfDate || busy !== null} aria-busy={busy === "ladder"} onClick={() => void lay()}>
          {busy === "ladder" ? "Building…" : "Build obligation ladder"}
        </Button>
      </div>
      {error ? <p role="alert">{error}</p> : null}

      {periods ? (
        <div className="grid gap-2" aria-label="Period comparison">
          {[...periods.summary.diagnostics, ...periods.diagnostics].map((d) => (
            <p key={`${d.code}:${d.field}`} role="status"><span className="font-mono">{d.code}</span>: {d.message}</p>
          ))}
          {periods.periods.length > 0 ? (
            <DenseDataTable<ArrangementPeriodComparisonRow> rows={periods.periods} getRowId={(row) => row.date} caption={null}
              ariaLabel="Payments by date" emptyText="No payments in view."
              columns={[
                { id: "date", label: "Payment date", render: (row) => row.date },
                ...names.map((name, index) => ({
                  id: `net-${index}`, label: index === 0 ? `${name} (baseline)` : name, align: "right" as const,
                  render: (row: ArrangementPeriodComparisonRow) => bondDecimalText(row.amounts[index]?.net)
                })),
                ...names.slice(1).flatMap((name, offset) => [
                  { id: `delta-${offset + 1}`, label: `${name} Δ`, align: "right" as const,
                    render: (row: ArrangementPeriodComparisonRow) => bondDecimalText(row.deltas[offset + 1]?.net) },
                  { id: `cumulative-${offset + 1}`, label: `${name} cumulative Δ`, align: "right" as const,
                    render: (row: ArrangementPeriodComparisonRow) => bondDecimalText(row.cumulativeNetDelta[offset + 1]) }
                ])
              ]} />
          ) : null}
          <ul className="grid gap-1" aria-label="Period reconciliation">
            {periods.reconciliations.map((r) => (
              <li key={r.alternativeIndex}>
                <span className="font-medium">{r.name}</span>: {r.reconciles ? "period differences add back to the totals" : "does not reconcile; explanation withheld"} (
                interest {bondDecimalText(r.interestDelta)}, principal {bondDecimalText(r.principalDelta)}, fees {bondDecimalText(r.feesDelta)},
                total {bondDecimalText(r.totalsPaymentsDelta)}).
                {r.firstDivergenceDate ? ` First differs ${r.firstDivergenceDate}.` : " Identical cash on every date."}
                {r.largestCumulativeExcessDate ? ` Pays up to ${bondDecimalText(r.largestCumulativeExcess)} more by ${r.largestCumulativeExcessDate}.` : ""}
                {r.largestCumulativeShortfallDate ? ` Pays up to ${bondDecimalText(magnitude(r.largestCumulativeShortfall))} less by ${r.largestCumulativeShortfallDate}.` : ""}
                {r.cumulativeSignChanges.length > 0 ? ` Running difference changes sign on ${r.cumulativeSignChanges.join(", ")}.` : ""}
              </li>
            ))}
          </ul>
          <p className="text-muted-foreground">{periods.methodology}</p>
        </div>
      ) : null}

      {ladder ? (
        <div className="grid gap-2" aria-label="Obligation ladder">
          <p role="status">
            Modeled obligations · not settled cash · not fair value · no transaction authority
            {ladder.isComplete ? " · every arrangement included and reconciled" : " · incomplete: see excluded arrangements"}
          </p>
          {ladder.diagnostics.map((d) => <p key={`${d.code}:${d.field}`} role="status"><span className="font-mono">{d.code}</span>: {d.message}</p>)}
          <DenseDataTable rows={ladder.rows} getRowId={(row) => `${row.currency}:${row.bucketStart}:${row.certainty}`} caption={null}
            ariaLabel="Obligations by bucket" emptyText="No obligations on or after the as-of date."
            columns={[
              { id: "currency", label: "Currency", render: (row) => row.currency },
              { id: "bucket", label: "Bucket", render: (row) => `${row.bucketStart} – ${row.bucketEnd}` },
              { id: "certainty", label: "Basis", render: (row) => certaintyLabel[row.certainty] },
              { id: "receipts", label: "Receipts", align: "right", render: (row) => bondDecimalText(row.receipts) },
              { id: "payments", label: "Payments", align: "right", render: (row) => bondDecimalText(row.payments) },
              { id: "net", label: "Net", align: "right", render: (row) => bondDecimalText(row.net) }
            ]} />
          <ul className="grid gap-1" aria-label="Ladder totals by currency">
            {ladder.currencyTotals.map((t) => (
              <li key={t.currency}>{t.currency}: net {bondDecimalText(t.net)} (contractual {bondDecimalText(t.contractualNet)}, projected {bondDecimalText(t.projectedNet)})</li>
            ))}
          </ul>
          <ul className="grid gap-1" aria-label="Ladder sources">
            {ladder.sources.map((s) => (
              <li key={s.index}>
                <span className="font-medium">{s.name}</span> ({s.currency}, {s.perspective}): {s.included ? `included, net ${bondDecimalText(s.netCash)}` : "excluded"}
                {!s.included && s.diagnostics.filter((d) => d.severity === "Error" || d.severity === "Unsupported").map((d) => (
                  <span key={`${d.code}:${d.field}`}> · {d.message}</span>
                ))}
                {s.excludedContingencies.map((c) => <span key={c}> · {c}</span>)}
              </li>
            ))}
          </ul>
          <p className="text-muted-foreground">{ladder.methodology}</p>
          {ladder.isComplete && ladder.sources.every((s) => s.perspective === "Borrower") ? (
            <BorrowerCoverage request={{ arrangements: alternatives, asOfDate, bucket }} currencies={ladder.currencyTotals.map((t) => t.currency)} />
          ) : <p>Cash coverage requires a complete ladder with only borrower arrangements.</p>}
        </div>
      ) : null}
    </div>
  );
}
