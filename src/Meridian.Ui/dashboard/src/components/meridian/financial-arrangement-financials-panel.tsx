import { saveValuationEvidence } from "@/lib/api/financial-arrangement-valuation-evidence.api";
import { downloadValuation } from "./financial-arrangement-valuation-evidence";
import { useEffect, useRef, useState } from "react";
import { ExactCurveInputs } from "@/components/meridian/exact-curve-inputs";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import { measureFinancialArrangementRisk, previewFinancialArrangementAccounting, valueFinancialArrangement } from "@/lib/api/financial-arrangement-financials.api";
import type { ArrangementAccountingPreview, ArrangementFeeTreatment, ArrangementPortfolioRisk, ArrangementValuation, ArrangementValuationRequest } from "@/types/financial-arrangement-financials.types";
import type { ArrangementDiagnostic, FinancialArrangementDefinition } from "@/types/financial-arrangement.types";
import type { ExactCurvePin } from "@/types/security-curves.types";

const DISCOUNT_ROLE = "Discount";
const KEY_RATES = [1, 2, 3, 5, 7, 10];
// One shared empty list: a new one per render would look like a changed comparison and cancel requests.
const NONE: FinancialArrangementDefinition[] = [];

function Diagnostics({ items }: { items: ArrangementDiagnostic[] }) {
  return items.map((d) => <p key={`${d.code}:${d.field}:${d.message}`} role="status"><span className="font-mono">{d.severity} {d.code}</span>: {d.message}</p>);
}

/**
 * Discounted value, sensitivities and an amortized-cost schedule for a calculated arrangement. All are
 * hypothetical analysis: the curve, credit spread, fee treatment and policy are stated by the analyst,
 * and anything with value that is left out is named beside the number.
 */
export function FinancialArrangementFinancialsPanel({ definition, others = NONE }: { definition: FinancialArrangementDefinition; others?: FinancialArrangementDefinition[] }) {
  const [valuationDate, setValuationDate] = useState("");
  const [spread, setSpread] = useState("");
  const [spreadSource, setSpreadSource] = useState("");
  const [pins, setPins] = useState<ExactCurvePin[]>([]);
  const [policy, setPolicy] = useState("");
  const [elections, setElections] = useState<Record<string, ArrangementFeeTreatment | "">>({});
  const [valuation, setValuation] = useState<ArrangementValuation | null>(null);
  const [portfolio, setPortfolio] = useState<ArrangementPortfolioRisk | null>(null);
  const [accounting, setAccounting] = useState<ArrangementAccountingPreview | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState<"value" | "portfolio" | "accounting" | "download" | null>(null);
  const inFlight = useRef<AbortController | null>(null);

  function cancel() {
    inFlight.current?.abort();
    inFlight.current = null;
    setBusy(null);
    setError(null);
  }
  useEffect(() => {
    inFlight.current?.abort();
    setValuation(null); setPortfolio(null); setAccounting(null); setError(null); setBusy(null); setElections({});
  }, [definition]);
  // A combined result belongs to the exact set that was measured, including one still on its way.
  useEffect(() => { inFlight.current?.abort(); inFlight.current = null; setBusy(null); setPortfolio(null); }, [others]);
  useEffect(() => () => inFlight.current?.abort(), []);

  const fees = definition.fees ?? [];
  const editValuation = () => { cancel(); setValuation(null); setPortfolio(null); };
  const editAccounting = () => { cancel(); setAccounting(null); };

  function valuationRequest(target: FinancialArrangementDefinition): ArrangementValuationRequest | string {
    if (!valuationDate) return "Choose a valuation date.";
    if (!DECIMAL_LITERAL.test(spread.trim())) return "State the credit spread in basis points as a plain number, even when it is 0.";
    if (!spreadSource.trim()) return "State where the credit spread comes from.";
    if (pins.some((pin) => !pin.role.trim() || !pin.curveId || !pin.curveVersionId)) return "Complete each curve pin: its role, curve and exact version.";
    const wire = pins.map((pin) => ({ benchmarkKey: pin.role.trim(), curveId: pin.curveId, curveVersionId: pin.curveVersionId }));
    const discount = wire.filter((pin) => pin.benchmarkKey === DISCOUNT_ROLE);
    if (discount.length !== 1) return `Pin exactly one curve with the role ${DISCOUNT_ROLE}.`;
    const forward = wire.filter((pin) => pin.benchmarkKey !== DISCOUNT_ROLE);
    return {
      definition: target, valuationDate, basis: { discountCurve: discount[0], creditSpreadBps: spread.trim(), creditSpreadSource: spreadSource.trim() },
      curvePins: target.floating && forward.length > 0 ? forward : null, keyRateTenorsYears: target.floating ? null : KEY_RATES
    };
  }

  async function run<T>(kind: "value" | "portfolio" | "accounting" | "download", call: (signal: AbortSignal) => Promise<T>, accept: (result: T) => void) {
    cancel();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy(kind);
    try {
      const result = await call(controller.signal);
      if (!controller.signal.aborted) accept(result);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The calculation could not be completed.").summary);
    } finally {
      if (inFlight.current === controller) setBusy(null);
    }
  }

  function value() {
    const request = valuationRequest(definition);
    if (typeof request === "string") { setError(request); return; }
    void run("value", (signal) => valueFinancialArrangement(request, { signal }), setValuation);
  }
  function download() {
    const request = valuationRequest(definition);
    if (typeof request === "string") { setError(request); return; }
    void run("download", (signal) => saveValuationEvidence(request, { signal }), downloadValuation);
  }
  function measureTogether() {
    const requests: ArrangementValuationRequest[] = [];
    for (const target of others) {
      const request = valuationRequest(target);
      if (typeof request === "string") { setError(request); return; }
      requests.push(request);
    }
    void run("portfolio", (signal) => measureFinancialArrangementRisk(requests, { signal }), setPortfolio);
  }
  function account() {
    if (!policy.trim()) { setError("Name the accounting policy and version these elections come from."); return; }
    const feeElections = fees.map((fee) => ({ feeId: fee.feeId, treatment: elections[fee.feeId] || null }));
    const chosen = feeElections.filter((row): row is { feeId: string; treatment: ArrangementFeeTreatment } => row.treatment !== null);
    if (chosen.length !== feeElections.length) { setError("Choose how each fee is recognized. No treatment is assumed."); return; }
    void run("accounting", (signal) => previewFinancialArrangementAccounting({ definition, policyReference: policy.trim(), feeElections: chosen }, { signal }), setAccounting);
  }

  const risk = valuation?.risk;
  return (
    <section className="grid gap-3 border-t border-border/60 pt-3" aria-label="Value, risk and accounting">
      <h4 className="text-sm font-semibold">Value, risk and accounting</h4>
      <div className="flex flex-wrap items-end gap-2">
        <label className="grid gap-1 font-medium text-muted-foreground">Valuation date
          <Input aria-label="Valuation date" type="date" value={valuationDate} onChange={(e) => { editValuation(); setValuationDate(e.target.value); }} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Credit spread (basis points)
          <Input aria-label="Credit spread" value={spread} onChange={(e) => { editValuation(); setSpread(e.target.value); }} />
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Credit spread source
          <Input aria-label="Credit spread source" value={spreadSource} onChange={(e) => { editValuation(); setSpreadSource(e.target.value); }} />
        </label>
      </div>
      <ExactCurveInputs roleLabel="Curve role" pins={pins} onChange={(next) => { editValuation(); setPins(next); }}
        helpText={`Pin one curve with the role ${DISCOUNT_ROLE}.${definition.floating ? ` Also pin a forward curve with the role ${definition.floating.indexName}.` : ""} No curve is chosen for you.`} />
      <div className="flex flex-wrap gap-2">
        <Button type="button" size="sm" variant="outline" disabled={busy !== null} aria-busy={busy === "value"} onClick={value}>{busy === "value" ? "Valuing…" : "Value and measure risk"}</Button>
        {others.length > 0 ? (
          <Button type="button" size="sm" variant="outline" disabled={busy !== null} aria-busy={busy === "portfolio"} onClick={measureTogether}>
            {busy === "portfolio" ? "Measuring…" : `Measure the ${others.length} added to comparison together`}
          </Button>
        ) : null}
      </div>
      {error ? <StatusBanner tone="danger" role="alert" title="Request refused" detail={error} /> : null}

      {valuation ? (
        <div className="grid gap-2" aria-label="Arrangement value">
          <Diagnostics items={valuation.diagnostics} />
          {valuation.isCalculated && risk ? (
            <>
              <Button type="button" className="justify-self-start" size="sm" variant="outline" disabled={busy !== null} aria-busy={busy === "download"} onClick={download}>
                {busy === "download" ? "Verifying…" : "Recalculate and download valuation evidence"}
              </Button>
              <p className="font-mono" aria-label="Discounted value">
                {valuation.isCompleteEstimate ? "Estimated value" : "Partial value"} {bondDecimalText(valuation.value)} {valuation.currency} · accrued {bondDecimalText(valuation.accruedInterest)} ·
                clean {bondDecimalText(valuation.cleanValue)} · {bondDecimalText(valuation.cleanPricePercentOfOutstanding)}% of {bondDecimalText(valuation.outstandingPrincipal)} outstanding ·
                due that day {bondDecimalText(valuation.cashDueOnValuationDate)}
              </p>
              {valuation.excludedValue.length > 0 ? (
                <div><p>Not included in this value:</p><ul className="list-disc pl-4" aria-label="Value not included">{valuation.excludedValue.map((x) => <li key={x}>{x}</li>)}</ul></div>
              ) : null}
              <p className="font-mono" aria-label="Rate and spread risk">
                DV01 {bondDecimalText(risk.dv01)} · spread DV01 {bondDecimalText(risk.spreadDv01)} · duration {bondDecimalText(risk.effectiveDuration)} · convexity {bondDecimalText(risk.convexity)} ·
                value at +100 bp {bondDecimalText(risk.valueUp100)} · at −100 bp {bondDecimalText(risk.valueDown100)}
              </p>
              {risk.keyRates.length > 0 ? (
                <DenseDataTable rows={risk.keyRates} getRowId={(row) => row.tenor} caption={null} ariaLabel="Key-rate sensitivity" emptyText=""
                  columns={[{ id: "tenor", label: "Tenor", render: (row) => `${row.tenor} · ${row.date}` }, { id: "dv01", label: `DV01 (${valuation.currency})`, align: "right", render: (row) => bondDecimalText(row.dv01) }]} />
              ) : null}
              <DenseDataTable rows={valuation.lines} getRowId={(row) => `${row.date}:${row.component}:${row.componentId}`} caption={null} ariaLabel="Discounted cash flows" emptyText="No later cash."
                columns={[
                  { id: "date", label: "Date", render: (row) => row.date },
                  { id: "component", label: "Component", render: (row) => (row.component === "Fee" ? `Fee · ${row.componentId}` : row.component) },
                  { id: "amount", label: "Amount", align: "right", render: (row) => bondDecimalText(row.amount) },
                  { id: "factor", label: "Discount factor", align: "right", render: (row) => bondDecimalText(row.discountFactor) },
                  { id: "pv", label: "Present value", align: "right", render: (row) => bondDecimalText(row.presentValue) }
                ]} />
              <p className="text-muted-foreground">Curve {valuation.discountCurve?.curveKey} v{valuation.discountCurve?.version} as of <LocalDateText value={valuation.discountCurve?.asOf} /> · spread {bondDecimalText(valuation.creditSpreadBps)} bp from {valuation.creditSpreadSource}</p>
            </>
          ) : null}
          <p className="text-muted-foreground">{valuation.methodology}</p>
        </div>
      ) : null}

      {portfolio ? (
        <div className="grid gap-2" aria-label="Combined arrangement risk">
          <Diagnostics items={[...portfolio.diagnostics, ...portfolio.arrangements.filter((a) => !a.isCalculated).flatMap((a) => a.diagnostics)]} />
          {portfolio.arrangements.some((a) => a.excludedValue.length > 0) ? (
            <div><p>These totals are partial. Not included:</p><ul className="list-disc pl-4" aria-label="Combined value not included">
              {portfolio.arrangements.flatMap((a, i) => a.excludedValue.map((x) => <li key={`${i}:${x}`}>{a.name}: {x}</li>))}
            </ul></div>
          ) : null}
          <DenseDataTable rows={portfolio.currencies} getRowId={(row) => row.currency} caption={null} ariaLabel="Risk by currency" emptyText="No arrangement could be valued."
            columns={[
              { id: "currency", label: "Currency", render: (row) => row.currency },
              { id: "value", label: "Net value", align: "right", render: (row) => bondDecimalText(row.netValue) },
              { id: "dv01", label: "Net DV01", align: "right", render: (row) => bondDecimalText(row.netDv01) },
              { id: "spread", label: "Net spread DV01", align: "right", render: (row) => bondDecimalText(row.netSpreadDv01) },
              { id: "lent", label: "Lent", align: "right", render: (row) => bondDecimalText(row.lentOutstanding) },
              { id: "borrowed", label: "Borrowed", align: "right", render: (row) => bondDecimalText(row.borrowedOutstanding) },
              { id: "largest", label: "Largest loan, % of lent", align: "right", render: (row) => bondDecimalText(row.largestLendingSharePercent, "n/a") }
            ]} />
          <DenseDataTable rows={portfolio.currencies.flatMap((c) => [...c.lendingMaturities.map((m) => ({ ...m, side: "Lent", currency: c.currency })), ...c.borrowingMaturities.map((m) => ({ ...m, side: "Borrowed", currency: c.currency }))])}
            getRowId={(row) => `${row.currency}:${row.side}:${row.year}`} caption={null} ariaLabel="Principal maturities by year" emptyText="No principal remains."
            columns={[
              { id: "side", label: "Side", render: (row) => `${row.currency} · ${row.side}` }, { id: "year", label: "Year", render: (row) => String(row.year) },
              { id: "principal", label: "Principal", align: "right", render: (row) => bondDecimalText(row.principal) }, { id: "share", label: "Share (%)", align: "right", render: (row) => bondDecimalText(row.sharePercent) }
            ]} />
        </div>
      ) : null}

      <div className="flex flex-wrap items-end gap-2 border-t border-border/60 pt-3">
        <label className="grid gap-1 font-medium text-muted-foreground">Accounting policy and version
          <Input aria-label="Accounting policy and version" value={policy} onChange={(e) => { editAccounting(); setPolicy(e.target.value); }} />
        </label>
        {fees.map((fee) => (
          <label key={fee.feeId} className="grid gap-1 font-medium text-muted-foreground">Recognize fee {fee.feeId}
            <Select aria-label={`Recognize fee ${fee.feeId}`} value={elections[fee.feeId] ?? ""} onChange={(e) => { editAccounting(); setElections((current) => ({ ...current, [fee.feeId]: e.target.value as ArrangementFeeTreatment | "" })); }}>
              <option value="">Choose…</option><option value="EffectiveInterest">Over the loan’s life, in the yield</option><option value="AsIncurred">When due</option>
            </Select>
          </label>
        ))}
        <Button type="button" size="sm" variant="outline" disabled={busy !== null} aria-busy={busy === "accounting"} onClick={account}>{busy === "accounting" ? "Preparing…" : "Preview amortized cost"}</Button>
      </div>
      {accounting ? (
        <div className="grid gap-2" aria-label="Accounting preview">
          <Diagnostics items={accounting.diagnostics} />
          {accounting.isCalculated ? (
            <>
              <p className="font-mono" aria-label="Amortized cost summary">
                Initial carrying amount {bondDecimalText(accounting.initialCarryingAmount)} · yield (fraction) {bondDecimalText(accounting.nominalAnnualYield)} · effective interest {bondDecimalText(accounting.totalEffectiveInterest)} ·
                amortization {bondDecimalText(accounting.totalAmortization)} · fees as incurred {bondDecimalText(accounting.feesAsIncurred)}
              </p>
              <DenseDataTable rows={accounting.schedule} getRowId={(row) => row.periodEnd} caption={null} ariaLabel="Amortized cost schedule" emptyText="No periods."
                columns={[
                  { id: "period", label: "Period", render: (row) => `${row.periodStart} to ${row.periodEnd}` },
                  { id: "opening", label: "Opening carrying", align: "right", render: (row) => bondDecimalText(row.openingCarryingAmount) },
                  { id: "effective", label: "Effective interest", align: "right", render: (row) => bondDecimalText(row.effectiveInterest) },
                  { id: "contractual", label: "Contractual interest", align: "right", render: (row) => bondDecimalText(row.contractualInterest) },
                  { id: "amortization", label: "Amortization", align: "right", render: (row) => bondDecimalText(row.amortization) },
                  { id: "cash", label: "Cash", align: "right", render: (row) => bondDecimalText(row.cashReceived) },
                  { id: "closing", label: "Closing carrying", align: "right", render: (row) => bondDecimalText(row.closingCarryingAmount) }
                ]} />
              {accounting.entries.length > 0 ? (
                <DenseDataTable rows={accounting.entries.flatMap((entry, e) => entry.lines.map((line, l) => ({ ...line, date: entry.date, description: entry.description, id: `${e}:${l}` })))}
                  getRowId={(row) => row.id} caption={null} ariaLabel="Illustrative entries" emptyText=""
                  columns={[
                    { id: "date", label: "Date", render: (row) => row.date }, { id: "description", label: "Event", render: (row) => row.description },
                    { id: "role", label: "Account role", render: (row) => (row.hasRegisteredRole ? row.accountRole : `${row.accountRole} (no account role yet)`) },
                    { id: "debit", label: "Debit", align: "right", render: (row) => bondDecimalText(row.debit) }, { id: "credit", label: "Credit", align: "right", render: (row) => bondDecimalText(row.credit) }
                  ]} />
              ) : null}
            </>
          ) : null}
          <p>Still needed before anything could be posted:</p>
          <ul className="list-disc pl-4" aria-label="Unresolved accounting matters">{accounting.unresolved.map((x) => <li key={x}>{x}</li>)}</ul>
          <p className="text-muted-foreground">{accounting.methodology}</p>
        </div>
      ) : null}
      <p className="font-mono text-muted-foreground">Hypothetical · not a price or approved mark · not postable · no journal is created</p>
    </section>
  );
}
