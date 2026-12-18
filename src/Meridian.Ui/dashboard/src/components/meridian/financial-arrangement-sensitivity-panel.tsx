import { useEffect, useRef, useState } from "react";
import { ExactCurveInputs } from "@/components/meridian/exact-curve-inputs";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import { VALUE_STATE_LABELS } from "@/lib/format";
import {
  previewFinancialArrangementPutScenarios,
  previewFinancialArrangementRateShifts
} from "@/lib/api/financial-arrangement-sensitivity.api";
import type {
  ArrangementPutScenario,
  ArrangementRateShiftPeriod,
  FinancialArrangementPutScenarios,
  FinancialArrangementRateShiftGrid
} from "@/types/financial-arrangement-sensitivity.types";
import type { ArrangementCallScenario, ArrangementRateUnit, FinancialArrangementDefinition } from "@/types/financial-arrangement.types";
import type { ExactCurvePin } from "@/types/security-curves.types";

interface Props {
  definition: FinancialArrangementDefinition;
  discountRateUnit: ArrangementRateUnit;
}

type PutRow = { id: string; base: ArrangementCallScenario | null; put: ArrangementPutScenario | null };
type BoundRow = ArrangementRateShiftPeriod & { shiftBasisPoints: number };

const shiftLabel = (bps: number) => (bps === 0 ? "Base (no shift)" : `${bps > 0 ? "+" : ""}${bps} bp`);

/**
 * Holder put scenarios and the floating-rate shift grid for a calculated arrangement. Both are
 * hypothetical reads over the shared contractual engine: nothing is exercised, hedged, recorded or
 * valued, and the shift grid is a deterministic what-if rather than a risk measure.
 */
export function FinancialArrangementSensitivityPanel({ definition, discountRateUnit }: Props) {
  const puttable = (definition.puts?.length ?? 0) > 0;
  const floating = definition.floating != null;
  const [discountRate, setDiscountRate] = useState("");
  const [pins, setPins] = useState<ExactCurvePin[]>([]);
  const [puts, setPuts] = useState<FinancialArrangementPutScenarios | null>(null);
  const [grid, setGrid] = useState<FinancialArrangementRateShiftGrid | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState<"puts" | "shifts" | null>(null);
  const inFlight = useRef<AbortController | null>(null);

  useEffect(() => {
    inFlight.current?.abort();
    setPuts(null);
    setGrid(null);
    setError(null);
    setBusy(null);
  }, [definition]);
  useEffect(() => () => inFlight.current?.abort(), []);

  if (!puttable && !floating) return null;

  async function run(kind: "puts" | "shifts") {
    const rate = discountRate.trim();
    if (kind === "puts" && rate !== "" && !DECIMAL_LITERAL.test(rate)) { setError("Enter the discount rate as a plain decimal number."); return; }
    if (kind === "shifts" && pins.some((pin) => !pin.role.trim() || !pin.curveId || !pin.curveVersionId)) {
      setError("Complete each curve pin: the reference index, curve and exact version.");
      return;
    }
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy(kind);
    setError(null);
    try {
      if (kind === "puts") {
        const result = await previewFinancialArrangementPutScenarios(
          { definition, discountRate: rate || null, discountRateUnit: rate ? discountRateUnit : null },
          { signal: controller.signal });
        if (!controller.signal.aborted) setPuts(result);
      } else {
        const result = await previewFinancialArrangementRateShifts({
          definition,
          curvePins: pins.length > 0 ? pins.map((pin) => ({ benchmarkKey: pin.role.trim(), curveId: pin.curveId, curveVersionId: pin.curveVersionId })) : null
        }, { signal: controller.signal });
        if (!controller.signal.aborted) setGrid(result);
      }
    } catch (reason) {
      if (!controller.signal.aborted)
        setError(describeApiError(reason, kind === "puts" ? "Put scenarios could not be calculated." : "The rate shift grid could not be calculated.").summary);
    } finally {
      if (inFlight.current === controller) setBusy(null);
    }
  }

  const putRows: PutRow[] = puts
    ? [...(puts.toMaturity ? [{ id: "to-maturity", base: puts.toMaturity, put: null }] : []), ...puts.puts.map((put) => ({ id: put.scenarioId, base: null, put }))]
    : [];
  const boundRows: BoundRow[] = grid
    ? grid.scenarios.flatMap((s) => s.periods.filter((p) => p.bound !== "None").map((p) => ({ ...p, shiftBasisPoints: s.shiftBasisPoints })))
    : [];

  return (
    <div className="grid gap-2 border-t border-border/60 pt-3" aria-label="Put and rate sensitivity">
      {puttable ? (
        <div className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 font-medium text-muted-foreground">Put scenario discount rate ({discountRateUnit}, optional)
            <Input aria-label="Put scenario discount rate" value={discountRate} onChange={(e) => {
              inFlight.current?.abort(); inFlight.current = null; setBusy(null); setError(null);
              setDiscountRate(e.target.value); setPuts(null);
            }} />
          </label>
          <Button type="button" size="sm" variant="outline" disabled={busy !== null} aria-busy={busy === "puts"} onClick={() => void run("puts")}>
            {busy === "puts" ? "Projecting…" : "Project hypothetical puts"}
          </Button>
        </div>
      ) : null}
      {floating ? (
        <div className="grid gap-2">
          <ExactCurveInputs roleLabel="Reference index" pins={pins} onChange={(next) => {
            inFlight.current?.abort(); inFlight.current = null; setBusy(null); setError(null);
            setPins(next); setGrid(null);
          }}
            helpText="Pin the governed forward curve for resets on or after the start date. Without it, the grid is refused; zero is never substituted." />
          <Button type="button" size="sm" variant="outline" className="w-fit" disabled={busy !== null} aria-busy={busy === "shifts"} onClick={() => void run("shifts")}>
            {busy === "shifts" ? "Shifting…" : "Shift the projected reference rate"}
          </Button>
        </div>
      ) : null}
      {error ? <StatusBanner tone="danger" role="alert" title="Request refused" detail={error} /> : null}

      {puts ? (
        <div className="grid gap-2" aria-label="Put scenarios">
          {puts.diagnostics.filter((d) => d.severity !== "Info").map((d) => (
            <p key={`${d.code}:${d.message}`} role="status"><span className="font-mono">{d.severity} {d.code}</span>: {d.message}</p>
          ))}
          <DenseDataTable rows={putRows} getRowId={(row) => row.id} caption={null}
            ariaLabel="Put scenario rows" emptyText="No scenario could be calculated: see the diagnostics."
            columns={[
              { id: "scenario", label: "Scenario", render: (row) => row.put
                ? `Hypothetical put ${row.put.exerciseDate} at ${bondDecimalText(row.put.putPricePercentOfPar)}% of par`
                : "To maturity (contractual)" },
              { id: "interest", label: "Interest", align: "right", render: (row) => bondDecimalText((row.put ?? row.base)?.totals.interest) },
              { id: "premium", label: "Redemption premium", align: "right", render: (row) => bondDecimalText((row.put ?? row.base)?.totals.redemptionPremium ?? "0") },
              { id: "total", label: `Total payments (${definition.currency})`, align: "right", render: (row) => bondDecimalText((row.put ?? row.base)?.totals.totalPayments) },
              { id: "delta", label: "Δ vs maturity", align: "right", render: (row) => (row.put ? bondDecimalText(row.put.totalPaymentsDeltaVsMaturity, "n/a") : "baseline") },
              { id: "pv", label: "Discounted value", align: "right", render: (row) => bondDecimalText((row.put ?? row.base)?.presentValue, "n/a") },
              { id: "rate", label: "Effective annual rate", align: "right", render: (row) => bondDecimalText((row.put ?? row.base)?.effectiveAnnualRate, "n/a") }
            ]} />
          <p className="text-muted-foreground">{puts.methodology}</p>
          <p className="font-mono text-muted-foreground">Hypothetical · not option value · not fair value · no redemption is recorded or confirmed</p>
        </div>
      ) : null}

      {grid ? (
        <div className="grid gap-2" aria-label="Rate shift grid">
          <p role="status" className="font-mono">
            {grid.indexName ?? "No index"} · curve-projected periods {grid.curveProjectedPeriods} · observed-fixing periods {grid.observedFixingPeriods}
          </p>
          {grid.diagnostics.map((d) => (
            <p key={`${d.code}:${d.message}`}><span className="font-mono">{d.severity} {d.code}</span>: {d.message}</p>
          ))}
          <DenseDataTable rows={grid.scenarios} getRowId={(row) => row.scenario} caption={null}
            ariaLabel="Rate shift rows" emptyText="No shift could be calculated: see the diagnostics."
            columns={[
              { id: "shift", label: "Reference shift", render: (row) => (
                <div>{shiftLabel(row.shiftBasisPoints)}{!row.calculated && row.diagnostics.map((d) => <p key={`${d.code}:${d.message}`}>{d.message}</p>)}</div>
              ) },
              { id: "interest", label: `Interest (${definition.currency})`, align: "right", render: (row) => bondDecimalText(row.totals?.interest, VALUE_STATE_LABELS.unavailable) },
              { id: "delta", label: "Interest Δ vs base", align: "right", render: (row) => bondDecimalText(row.interestDeltaVsBase, VALUE_STATE_LABELS.unavailable) },
              { id: "bound", label: "Floor/cap effect", align: "right", render: (row) => bondDecimalText(row.boundEffect, VALUE_STATE_LABELS.unavailable) },
              { id: "binding", label: "Periods bound", render: (row) => (row.calculated ? `floor ${row.floorBindingPeriods} · cap ${row.capBindingPeriods}` : "") },
              { id: "total", label: "Total payments", align: "right", render: (row) => bondDecimalText(row.totals?.totalPayments, VALUE_STATE_LABELS.unavailable) }
            ]} />
          {boundRows.length > 0 ? (
            <DenseDataTable rows={boundRows} getRowId={(row) => `${row.shiftBasisPoints}:${row.paymentDate}:${row.accrualStart ?? ""}`} caption={null}
              ariaLabel="Floor and cap attribution" emptyText=""
              columns={[
                { id: "shift", label: "Shift", render: (row) => shiftLabel(row.shiftBasisPoints) },
                { id: "period", label: "Accrual period", render: (row) => `${row.accrualStart ?? ""} to ${row.accrualEnd ?? ""} (paid ${row.paymentDate})` },
                { id: "bound", label: "Bound", render: (row) => <span className="font-mono">{row.bound}</span> },
                { id: "interest", label: "Interest", align: "right", render: (row) => bondDecimalText(row.interest) },
                { id: "free", label: "Without floor/cap", align: "right", render: (row) => bondDecimalText(row.unboundedInterest) },
                { id: "effect", label: "Effect", align: "right", render: (row) => bondDecimalText(row.boundEffect) }
              ]} />
          ) : null}
          <p className="text-muted-foreground">{grid.methodology}</p>
          <p className="font-mono text-muted-foreground">Hypothetical · not a risk measure · not fair value · no hedge or transaction is created</p>
        </div>
      ) : null}
    </div>
  );
}
