import { useEffect, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import { previewFinancialArrangementPrepaymentScenario } from "@/lib/api/financial-arrangement.api";
import type {
  ArrangementPrepaymentApplication,
  ArrangementRateUnit,
  FinancialArrangementDefinition,
  FinancialArrangementPrepaymentScenario
} from "@/types/financial-arrangement.types";
import type { ArrangementEvidencePrepaymentSelection } from "@/types/financial-arrangement-evidence.types";

interface Props {
  definition: FinancialArrangementDefinition;
  discountRateUnit: ArrangementRateUnit;
  /** Receives the exact inputs of a calculated scenario so evidence can retain it, and null once it is cleared. */
  onRetainableChange?: (selection: ArrangementEvidencePrepaymentSelection | null) => void;
}

const applicationLabel: Record<ArrangementPrepaymentApplication, string> = {
  PreserveInstallments: "Preserve later installments (term can shorten)",
  RecastInstallments: "Recast later installments (maturity unchanged)"
};

/**
 * Hypothetical voluntary prepayment for an arrangement that states a prepayment right: the
 * contractual schedule beside the same arrangement with one stated prepayment on a scheduled payment
 * date. The application election must be chosen; nothing is prepaid, recorded or settled.
 */
export function FinancialArrangementPrepaymentPanel({ definition, discountRateUnit, onRetainableChange }: Props) {
  const [date, setDate] = useState("");
  const [amount, setAmount] = useState("");
  const [application, setApplication] = useState<ArrangementPrepaymentApplication | "">("");
  const [discountRate, setDiscountRate] = useState("");
  const [calculated, setCalculated] = useState<{ scenario: FinancialArrangementPrepaymentScenario; selection: ArrangementEvidencePrepaymentSelection } | null>(null);
  const scenario = calculated?.scenario ?? null;
  const notify = useRef(onRetainableChange);
  notify.current = onRetainableChange;
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const inFlight = useRef<AbortController | null>(null);

  useEffect(() => {
    inFlight.current?.abort();
    setCalculated(null);
    setError(null);
    setBusy(false);
  }, [definition]);
  useEffect(() => () => inFlight.current?.abort(), []);
  // Only a calculated scenario can be retained, and only with the inputs that produced it.
  useEffect(() => {
    notify.current?.(calculated?.scenario.isCalculated ? calculated.selection : null);
  }, [calculated]);

  if (definition.prepayment == null) return null;

  /** Any input edit discards the shown result and any pending request, so an old scenario never reappears under new inputs. */
  function invalidate() {
    inFlight.current?.abort();
    inFlight.current = null;
    setCalculated(null);
    setBusy(false);
  }

  async function run() {
    const trimmedAmount = amount.trim();
    const rate = discountRate.trim();
    if (!date) { setError("Choose a scheduled payment date for the prepayment."); return; }
    if (!DECIMAL_LITERAL.test(trimmedAmount)) { setError("Enter the prepaid principal as a plain decimal number."); return; }
    if (application === "") { setError("Choose how later installments respond; the agreement's election is never assumed."); return; }
    if (rate !== "" && !DECIMAL_LITERAL.test(rate)) { setError("Enter the discount rate as a plain decimal number."); return; }
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy(true);
    setError(null);
    const selection: ArrangementEvidencePrepaymentSelection = {
      prepayments: [{ date, amount: trimmedAmount }],
      application,
      discountRate: rate || null,
      discountRateUnit: rate ? discountRateUnit : null
    };
    try {
      const result = await previewFinancialArrangementPrepaymentScenario({ definition, ...selection }, { signal: controller.signal });
      if (!controller.signal.aborted) setCalculated({ scenario: result, selection });
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The prepayment scenario could not be calculated.").summary);
    } finally {
      if (inFlight.current === controller) setBusy(false);
    }
  }

  const rows = scenario?.contractual && scenario.prepaid
    ? [
      { id: "contractual", label: "Contractual schedule", projection: scenario.contractual, finalDate: scenario.contractualFinalPaymentDate },
      { id: "prepaid", label: `Hypothetical prepayment (${scenario.application ? applicationLabel[scenario.application] : ""})`, projection: scenario.prepaid, finalDate: scenario.prepaidFinalPaymentDate }
    ]
    : [];
  const blocking = scenario?.diagnostics.filter((d) => d.severity === "Error" || d.severity === "Unsupported") ?? [];

  return (
    <div className="grid gap-2 border-t border-border/60 pt-3" aria-label="Voluntary prepayment scenario">
      <div className="flex flex-wrap items-end gap-2">
        <label className="grid gap-1 font-medium text-muted-foreground">Prepayment date (scheduled payment date)
          <Input aria-label="Prepayment date" type="date" value={date} onChange={(e) => { setDate(e.target.value); invalidate(); }} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Prepaid principal ({definition.currency})
          <Input aria-label="Prepaid principal" value={amount} onChange={(e) => { setAmount(e.target.value); invalidate(); }} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Later installments
          <Select aria-label="Prepayment application" value={application}
            onChange={(e) => { setApplication(e.target.value as ArrangementPrepaymentApplication | ""); invalidate(); }}>
            <option value="">Choose the agreement's election…</option>
            <option value="PreserveInstallments">{applicationLabel.PreserveInstallments}</option>
            <option value="RecastInstallments">{applicationLabel.RecastInstallments}</option>
          </Select>
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Discount rate ({discountRateUnit}, optional)
          <Input aria-label="Prepayment discount rate" value={discountRate} onChange={(e) => { setDiscountRate(e.target.value); invalidate(); }} />
        </label>
        <Button type="button" size="sm" variant="outline" disabled={busy} aria-busy={busy} onClick={() => void run()}>
          {busy ? "Projecting…" : "Project hypothetical prepayment"}
        </Button>
      </div>
      {error ? <StatusBanner tone="danger" role="alert" title="Request refused" detail={error} /> : null}

      {scenario ? (
        <div className="grid gap-2" aria-label="Prepayment scenario result">
          {scenario.diagnostics.filter((d) => d.severity !== "Info").map((d) => (
            <p key={`${d.code}:${d.message}`} role="status"><span className="font-mono">{d.severity} {d.code}</span>: {d.message}</p>
          ))}
          {scenario.isCalculated ? (
            <>
              <DenseDataTable rows={rows} getRowId={(row) => row.id} caption={null} ariaLabel="Prepayment scenario rows"
                emptyText="No projection could be calculated: see the diagnostics."
                columns={[
                  { id: "scenario", label: "Projection", render: (row) => row.label },
                  { id: "interest", label: "Interest", align: "right", render: (row) => bondDecimalText(row.projection.totals.interest) },
                  { id: "fees", label: "Fees", align: "right", render: (row) => bondDecimalText(row.projection.totals.fees) },
                  { id: "total", label: `Total payments (${definition.currency})`, align: "right", render: (row) => bondDecimalText(row.projection.totals.totalPayments) },
                  { id: "final", label: "Last payment", render: (row) => row.finalDate ?? "" },
                  { id: "wal", label: "WAL (years)", align: "right", render: (row) => bondDecimalText(row.projection.totals.weightedAverageLifeYears, "n/a") },
                  { id: "pv", label: "Discounted value", align: "right", render: (row) => bondDecimalText(row.projection.presentValue, "n/a") },
                  { id: "rate", label: "Effective annual rate", align: "right", render: (row) => bondDecimalText(row.projection.effectiveAnnualRate, "n/a") }
                ]} />
              <p className="font-mono" aria-label="Prepayment deltas">
                Δ interest {bondDecimalText(scenario.interestDelta)} · Δ fees {bondDecimalText(scenario.feesDelta)} ·
                Δ total payments {bondDecimalText(scenario.totalPaymentsDelta)} · Δ WAL {bondDecimalText(scenario.weightedAverageLifeDeltaYears, "n/a")} years
              </p>
              <ul className="grid gap-1" aria-label="Applied prepayments">
                {scenario.applied.map((a) => (
                  <li key={a.date} className="font-mono">
                    {a.date}: prepaid {bondDecimalText(a.amount)} of {bondDecimalText(a.balanceBefore)} available · balance after {bondDecimalText(a.balanceAfter)} ·
                    early-repayment fee {bondDecimalText(a.fee)}{a.repaysInFull ? " · repays in full" : ""}
                  </li>
                ))}
              </ul>
              <DenseDataTable rows={scenario.deltas} getRowId={(row) => `${row.date}:${row.component}`} caption={null}
                ariaLabel="Prepayment cash deltas" emptyText="No dated cash changes."
                columns={[
                  { id: "date", label: "Date", render: (row) => row.date },
                  { id: "component", label: "Component", render: (row) => row.component },
                  { id: "original", label: "Contractual", align: "right", render: (row) => bondDecimalText(row.original) },
                  { id: "amended", label: "With prepayment", align: "right", render: (row) => bondDecimalText(row.amended) },
                  { id: "delta", label: "Δ", align: "right", render: (row) => bondDecimalText(row.delta) }
                ]} />
            </>
          ) : blocking.length === 0 ? <p role="status">The prepayment scenario was not calculated.</p> : null}
          <p className="text-muted-foreground">{scenario.methodology}</p>
          <p className="font-mono text-muted-foreground">Hypothetical · not a confirmed prepayment · not fair value · nothing is prepaid, recorded or posted</p>
        </div>
      ) : null}
    </div>
  );
}
