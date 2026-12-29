import { useEffect, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import {
  listFinancialArrangementFixingRequirements,
  previewFinancialArrangementCallScenarios
} from "@/lib/api/financial-arrangement.api";
import type {
  ArrangementCallScenario,
  ArrangementRateUnit,
  FinancialArrangementCallScenarios,
  FinancialArrangementDefinition,
  FinancialArrangementFixingInventory
} from "@/types/financial-arrangement.types";
import type { ArrangementEvidenceCallSelection } from "@/types/financial-arrangement-evidence.types";

const fixingTone: Record<string, string> = {
  Observed: "text-emerald-600", ForwardCurveAvailable: "text-emerald-600", MissingObservation: "text-red-600", ForwardCurveRequired: "text-amber-600"
};

interface Props {
  definition: FinancialArrangementDefinition;
  discountRateUnit: ArrangementRateUnit;
  /** Receives the exact inputs of calculated call scenarios so evidence can retain them, and null once they are cleared. */
  onRetainableCallsChange?: (selection: ArrangementEvidenceCallSelection | null) => void;
}

/**
 * Contingent and observation-dependent economics for a calculated arrangement: the to-maturity case
 * beside each hypothetical call, and the reference-rate observations a floating arrangement needs.
 * Both are hypothetical reads; nothing is exercised, recorded, valued or substituted.
 */
export function FinancialArrangementContingencyPanel({ definition, discountRateUnit, onRetainableCallsChange }: Props) {
  const callable = (definition.calls?.length ?? 0) > 0;
  const floating = definition.floating != null;
  const [discountRate, setDiscountRate] = useState("");
  const [calculatedCalls, setCalculatedCalls] = useState<{ result: FinancialArrangementCallScenarios; selection: ArrangementEvidenceCallSelection } | null>(null);
  const scenarios = calculatedCalls?.result ?? null;
  const notify = useRef(onRetainableCallsChange);
  notify.current = onRetainableCallsChange;
  const [fixings, setFixings] = useState<FinancialArrangementFixingInventory | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState<"calls" | "fixings" | null>(null);
  const inFlight = useRef<AbortController | null>(null);

  useEffect(() => {
    inFlight.current?.abort();
    setCalculatedCalls(null);
    setFixings(null);
    setError(null);
    setBusy(null);
  }, [definition]);
  useEffect(() => () => inFlight.current?.abort(), []);
  // Retainable only when every selected call calculated without a blocking diagnostic.
  useEffect(() => {
    const result = calculatedCalls?.result;
    // A truncated or partly calculated set is never retained: the server would refuse it too.
    const retainable = result?.toMaturity != null && result.calls.length > 0
      && !result.diagnostics.some((d) => d.severity === "Error" || d.severity === "Unsupported"
        || d.code === "CallScenariosTruncated" || d.code === "CallScenarioNotCalculated");
    notify.current?.(retainable ? calculatedCalls!.selection : null);
  }, [calculatedCalls]);

  if (!callable && !floating) return null;

  const discountInvalid = discountRate.trim() !== "" && !DECIMAL_LITERAL.test(discountRate.trim());

  async function run(kind: "calls" | "fixings") {
    if (kind === "calls" && discountInvalid) { setError("Enter the discount rate as a plain decimal number."); return; }
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy(kind);
    setError(null);
    try {
      if (kind === "calls") {
        const rate = discountRate.trim();
        const selection: ArrangementEvidenceCallSelection = { discountRate: rate || null, discountRateUnit: rate ? discountRateUnit : null };
        const result = await previewFinancialArrangementCallScenarios({ definition, ...selection }, { signal: controller.signal });
        if (!controller.signal.aborted) setCalculatedCalls({ result, selection });
      } else {
        const result = await listFinancialArrangementFixingRequirements({ definition }, { signal: controller.signal });
        if (!controller.signal.aborted) setFixings(result);
      }
    } catch (reason) {
      if (!controller.signal.aborted)
        setError(describeApiError(reason, kind === "calls" ? "Call scenarios could not be calculated." : "Fixing requirements could not be listed.").summary);
    } finally {
      if (inFlight.current === controller) setBusy(null);
    }
  }

  const scenarioRows: ArrangementCallScenario[] = scenarios ? [...(scenarios.toMaturity ? [scenarios.toMaturity] : []), ...scenarios.calls] : [];

  return (
    <div className="grid gap-2 border-t border-border/60 pt-3" aria-label="Contingent and observation-dependent economics">
      {callable ? (
        <div className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 font-medium text-muted-foreground">Scenario discount rate ({discountRateUnit}, optional)
            <Input aria-label="Scenario discount rate" value={discountRate} onChange={(e) => {
              setDiscountRate(e.target.value);
              // Cancel a pending call run so an earlier rate's result never appears (or is retained) under the new input.
              // A pending fixings request does not depend on the rate, so it is left to finish.
              if (busy === "calls") {
                inFlight.current?.abort();
                inFlight.current = null;
                setBusy(null);
              }
              setCalculatedCalls(null);
            }} />
          </label>
          <Button type="button" size="sm" variant="outline" disabled={busy !== null} aria-busy={busy === "calls"} onClick={() => void run("calls")}>
            {busy === "calls" ? "Projecting…" : "Project hypothetical calls"}
          </Button>
        </div>
      ) : null}
      {floating ? (
        <Button type="button" size="sm" variant="outline" className="w-fit" disabled={busy !== null} aria-busy={busy === "fixings"} onClick={() => void run("fixings")}>
          {busy === "fixings" ? "Listing…" : "List required fixings"}
        </Button>
      ) : null}
      {error ? <StatusBanner tone="danger" role="alert" title="Request refused" detail={error} /> : null}

      {scenarios ? (
        <div className="grid gap-2" aria-label="Call scenarios">
          {scenarios.diagnostics.filter((d) => d.severity !== "Info").map((d) => (
            <p key={`${d.code}:${d.message}`} role="status"><span className="font-mono">{d.severity} {d.code}</span>: {d.message}</p>
          ))}
          <DenseDataTable rows={scenarioRows} getRowId={(row) => row.scenarioId} caption={null}
            ariaLabel="Call scenario rows" emptyText="No scenario could be calculated: see the diagnostics."
            columns={[
              { id: "scenario", label: "Scenario", render: (row) => (
                <div>
                  {row.exerciseDate ? `Hypothetical call ${row.exerciseDate} at ${bondDecimalText(row.callPricePercentOfPar)}% of par` : "To maturity (contractual)"}
                  {row.scenarioId === scenarios.lowestEffectiveRateScenarioId ? <span className="ml-1 font-mono text-amber-600">lowest rate</span> : null}
                </div>
              ) },
              { id: "interest", label: "Interest", align: "right", render: (row) => bondDecimalText(row.totals.interest) },
              { id: "premium", label: "Call premium", align: "right", render: (row) => bondDecimalText(row.totals.redemptionPremium ?? "0") },
              { id: "total", label: `Total payments (${definition.currency})`, align: "right", render: (row) => bondDecimalText(row.totals.totalPayments) },
              { id: "delta", label: "Δ vs maturity", align: "right", render: (row) => bondDecimalText(row.totalPaymentsDeltaVsMaturity, row.exerciseDate ? "n/a" : "baseline") },
              { id: "pv", label: "Discounted value", align: "right", render: (row) => bondDecimalText(row.presentValue, "n/a") },
              { id: "rate", label: "Effective annual rate", align: "right", render: (row) => bondDecimalText(row.effectiveAnnualRate, "n/a") }
            ]} />
          <p className="text-muted-foreground">{scenarios.methodology}</p>
          <p className="font-mono text-muted-foreground">Hypothetical · not option value · not fair value · no redemption is recorded or confirmed</p>
        </div>
      ) : null}

      {fixings ? (
        <div className="grid gap-2" aria-label="Fixing requirements">
          <p role="status" className="font-mono">
            {fixings.indexName ?? "No index"} · observed {fixings.observedCount} · missing {fixings.missingObservationCount} ·
            curve required {fixings.forwardCurveRequiredCount} · {fixings.complete ? "complete" : "incomplete: the projection is blocked until these are supplied"}
          </p>
          {fixings.diagnostics.map((d) => (
            <p key={`${d.code}:${d.message}`}><span className="font-mono">{d.severity} {d.code}</span>: {d.message}</p>
          ))}
          <DenseDataTable rows={fixings.requirements} getRowId={(row) => `${row.periodId}:${row.resetDate}`} caption={null}
            ariaLabel="Fixing requirement rows" emptyText="No reference-rate observation is required."
            columns={[
              { id: "reset", label: "Reset", render: (row) => row.resetDate },
              { id: "period", label: "Accrual period", render: (row) => `${row.accrualStart} to ${row.accrualEnd}${row.paymentInView ? "" : " (before as-of)"}` },
              { id: "status", label: "Status", render: (row) => <span className={`font-mono ${fixingTone[row.status] ?? ""}`}>{row.status}</span> },
              { id: "observed", label: "Observed", align: "right", render: (row) => row.observedRate == null ? "" : `${bondDecimalText(row.observedRate)} (${row.source})` },
              { id: "allIn", label: "All-in rate (fraction)", align: "right", render: (row) => row.allInRateFraction == null ? "" : `${bondDecimalText(row.allInRateFraction)}${row.boundApplied ? ` · ${row.boundApplied}` : ""}` },
              { id: "reason", label: "Requirement", render: (row) => row.reason }
            ]} />
          <p className="text-muted-foreground">{fixings.methodology}</p>
        </div>
      ) : null}
    </div>
  );
}
