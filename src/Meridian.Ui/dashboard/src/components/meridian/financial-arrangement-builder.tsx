import { type FormEvent, useEffect, useMemo, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { FinancialArrangementBreakEvenPanel } from "@/components/meridian/financial-arrangement-break-even-panel";
import { FinancialArrangementContingencyPanel } from "@/components/meridian/financial-arrangement-contingency-panel";
import { FinancialArrangementEvidencePanel } from "@/components/meridian/financial-arrangement-evidence-panel";
import { FinancialArrangementObligationPanel } from "@/components/meridian/financial-arrangement-obligation-panel";
import { FinancialArrangementPrepaymentPanel } from "@/components/meridian/financial-arrangement-prepayment-panel";
import { FinancialArrangementSensitivityPanel } from "@/components/meridian/financial-arrangement-sensitivity-panel";
import { FinancialArrangementRevisionPanel } from "@/components/meridian/financial-arrangement-revision-panel";
import type {
  ArrangementEvidenceCallSelection,
  ArrangementEvidencePrepaymentSelection,
  FinancialArrangementEvidenceScenarioSelection
} from "@/types/financial-arrangement-evidence.types";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import {
  compareFinancialArrangements,
  listFinancialArrangementTemplates,
  previewFinancialArrangement
} from "@/lib/api/financial-arrangement.api";
import {
  ARRANGEMENT_DAY_COUNTS,
  type ArrangementFee,
  type ArrangementFloorCapBasis,
  type ArrangementPerspective,
  type ArrangementRateUnit,
  type ArrangementRepaymentKind,
  type FinancialArrangementComparison,
  type FinancialArrangementDefinition,
  type FinancialArrangementPreview,
  type FinancialArrangementPreviewRequest,
  type FinancialArrangementTemplate
} from "@/types/financial-arrangement.types";

/** One editable explicit principal repayment row; values stay as typed until the server validates them. */
export interface ArrangementInstallmentDraft { paymentDate: string; amount: string }

/** One editable planned draw row; values stay as typed until the server validates them. */
export interface ArrangementDrawDraft { date: string; amount: string }

export interface ArrangementDraft {
  templateId: string;
  name: string;
  currency: string;
  startDate: string;
  maturityDate: string;
  principal: string;
  paymentMonths: string;
  dayCount: string;
  rateUnit: ArrangementRateUnit;
  fixedRate: string;
  indexName: string;
  spread: string;
  floor: string;
  cap: string;
  /** What the floor and cap bound; optional so drafts saved before the choice existed stay assignable (all-in). */
  floorCapBasis?: ArrangementFloorCapBasis;
  fixingDate: string;
  fixingRate: string;
  fixingSource: string;
  repayment: ArrangementRepaymentKind;
  interestOnlyPeriods: string;
  /** Optional so drafts built before explicit schedules existed stay assignable (no rows). */
  installments?: ArrangementInstallmentDraft[];
  upfrontFee: string;
  firstCallDate: string;
  callPrice: string;
  /** Optional so drafts saved before puts existed stay assignable. */
  firstPutDate?: string;
  putPrice?: string;
  /** One optional contractual spread step (for example a margin step-up) from an accrual period start. */
  spreadStepDate?: string;
  spreadStepRate?: string;
  spreadStepReason?: string;
  chargeOpeningBalanceFee: boolean;
  openingBalanceFeeId: string;
  openingBalanceFeeRate: string;
  prepaymentPermitted: boolean;
  prepaymentFeeRate: string;
  /** Optional so drafts saved before payment-in-kind terms existed stay valid. */
  pikSharePercent?: string;
  /** Delayed-draw terms; optional so drafts saved before they existed stay assignable (fully advanced at the start). */
  delayedDraw?: boolean;
  commitmentAmount?: string;
  availabilityEndDate?: string;
  commitmentFeeRate?: string;
  draws?: ArrangementDrawDraft[];
  perspective: ArrangementPerspective;
}

const initialDraft: ArrangementDraft = {
  templateId: "", name: "Hypothetical arrangement", currency: "USD", startDate: "", maturityDate: "", principal: "",
  paymentMonths: "12", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "", indexName: "", spread: "", floor: "", cap: "",
  floorCapBasis: "AllInRate", spreadStepDate: "", spreadStepRate: "", spreadStepReason: "",
  fixingDate: "", fixingRate: "", fixingSource: "", repayment: "Bullet", interestOnlyPeriods: "", installments: [], upfrontFee: "", firstCallDate: "", callPrice: "", firstPutDate: "", putPrice: "",
  chargeOpeningBalanceFee: false, openingBalanceFeeId: "", openingBalanceFeeRate: "",
  prepaymentPermitted: false, prepaymentFeeRate: "", pikSharePercent: "",
  delayedDraw: false, commitmentAmount: "", availabilityEndDate: "", commitmentFeeRate: "", draws: [], perspective: "Lender"
};

const optional = (value: string) => (value.trim() === "" ? null : value.trim());

/** Delayed draws are offered only where the template and the chosen repayment can carry them. */
const acceptsDraws = (draft: ArrangementDraft, template: FinancialArrangementTemplate | undefined) =>
  (template?.allowsDrawdowns ?? false) && draft.repayment !== "EqualPrincipal" && draft.repayment !== "LevelPayment";

/** Builds the portable definition exactly as entered; the server validates every component. */
export function toArrangementDefinition(draft: ArrangementDraft, template: FinancialArrangementTemplate | undefined): FinancialArrangementDefinition {
  const floating = template?.floatingRate ?? false;
  const fees: ArrangementFee[] = [];
  if (optional(draft.upfrontFee)) {
    fees.push({ feeId: "upfront", kind: "Upfront", basis: "PercentOfOriginalPrincipal", amount: draft.upfrontFee.trim() });
  }
  if (draft.chargeOpeningBalanceFee && template?.calculableFees.includes("AnnualOpeningBalance")) {
    fees.push({
      feeId: draft.openingBalanceFeeId.trim(),
      kind: "AnnualOpeningBalance",
      basis: "AnnualRateOnLoanAccrualPeriods",
      amount: draft.openingBalanceFeeRate.trim()
    });
  }
  const delayedDraw = acceptsDraws(draft, template) && (draft.delayedDraw ?? false);
  if (delayedDraw && optional(draft.commitmentFeeRate ?? "")) {
    fees.push({ feeId: "commitment", kind: "Commitment", basis: "AnnualRateOnLoanAccrualPeriods", amount: (draft.commitmentFeeRate ?? "").trim() });
  }
  return {
    templateId: draft.templateId,
    name: draft.name.trim(),
    currency: draft.currency.trim().toUpperCase(),
    startDate: draft.startDate,
    maturityDate: draft.maturityDate,
    principal: draft.principal.trim(),
    paymentMonths: Number.parseInt(draft.paymentMonths, 10),
    dayCount: draft.dayCount,
    rateUnit: draft.rateUnit,
    repayment: {
      kind: draft.repayment,
      interestOnlyPeriods: draft.repayment === "InterestOnlyThenEqualPrincipal" ? Number.parseInt(draft.interestOnlyPeriods, 10) : null,
      // Stated only for explicit schedules, so other definitions keep their portable JSON and hash.
      ...(draft.repayment === "ExplicitSchedule"
        ? { schedule: (draft.installments ?? []).map((row) => ({ paymentDate: row.paymentDate, amount: row.amount.trim() })) }
        : {})
    },
    fixedRate: floating ? null : optional(draft.fixedRate),
    floating: floating
      ? {
        indexName: draft.indexName.trim(),
        spread: draft.spread.trim(),
        floor: optional(draft.floor),
        cap: optional(draft.cap),
        floorCapBasis: draft.floorCapBasis ?? "AllInRate",
        fixings: draft.fixingDate && optional(draft.fixingRate)
          ? [{ resetDate: draft.fixingDate, rate: draft.fixingRate.trim(), source: draft.fixingSource.trim() }]
          : null,
        // Stated only when entered, so definitions without a step keep their portable JSON and hash.
        ...(draft.spreadStepDate && optional(draft.spreadStepRate ?? "")
          ? { spreadSteps: [{ effectiveDate: draft.spreadStepDate, spread: (draft.spreadStepRate ?? "").trim(), reason: (draft.spreadStepReason ?? "").trim() }] }
          : {})
      }
      : null,
    fees: fees.length ? fees : null,
    calls: template?.allowsCalls && draft.firstCallDate && optional(draft.callPrice)
      ? [{ firstCallDate: draft.firstCallDate, cleanPricePercentOfPar: draft.callPrice.trim() }]
      : null,
    // Puts and prepayment are only stated when chosen, so definitions without them keep their portable JSON and hash.
    ...(template?.allowsPuts && draft.firstPutDate && optional(draft.putPrice ?? "")
      ? { puts: [{ firstPutDate: draft.firstPutDate, cleanPricePercentOfPar: (draft.putPrice ?? "").trim() }] }
      : {}),
    ...(template?.allowsPrepayment && draft.prepaymentPermitted
      ? { prepayment: { feeRate: optional(draft.prepaymentFeeRate) } }
      : {}),
    // Likewise only stated when entered: a blank share means all interest is paid in cash.
    ...(template?.allowsCapitalizedInterest && draft.repayment === "Bullet" && optional(draft.pikSharePercent ?? "")
      ? { capitalizedInterest: { capitalizedSharePercent: (draft.pikSharePercent ?? "").trim() } }
      : {}),
    ...(delayedDraw
      ? {
        drawdowns: {
          commitmentAmount: (draft.commitmentAmount ?? "").trim(),
          availabilityEndDate: draft.availabilityEndDate ?? "",
          draws: (draft.draws ?? []).map((row) => ({ date: row.date, amount: row.amount.trim() }))
        }
      }
      : {}),
    perspective: draft.perspective,
    schemaVersion: 1
  };
}

const levelTone: Record<string, string> = {
  Supported: "text-emerald-600", Partial: "text-amber-600", Unsupported: "text-red-600", NotApplicable: "text-muted-foreground"
};

/**
 * Template-bounded financial arrangement builder. Every calculation is hypothetical: nothing is
 * stored, posted, originated or traded, and unsupported components are reported rather than
 * approximated.
 */
export function FinancialArrangementBuilder() {
  const [templates, setTemplates] = useState<FinancialArrangementTemplate[]>([]);
  const [draft, setDraft] = useState<ArrangementDraft>(initialDraft);
  const [submitted, setSubmitted] = useState<{ definition: FinancialArrangementDefinition; result: FinancialArrangementPreview } | null>(null);
  const preview = submitted?.result;
  const previewRequest = useMemo<FinancialArrangementPreviewRequest | null>(() =>
    submitted?.result.isCalculated && !draft.chargeOpeningBalanceFee ? { definition: submitted.definition } : null,
  [submitted, draft.chargeOpeningBalanceFee]);
  const [alternatives, setAlternatives] = useState<FinancialArrangementDefinition[]>([]);
  const [discountRate, setDiscountRate] = useState("");
  const [comparison, setComparison] = useState<FinancialArrangementComparison | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState<"preview" | "compare" | null>(null);
  const inFlight = useRef<AbortController | null>(null);
  const [retainedCalls, setRetainedCalls] = useState<ArrangementEvidenceCallSelection | null>(null);
  const [retainedPrepayment, setRetainedPrepayment] = useState<ArrangementEvidencePrepaymentSelection | null>(null);
  const evidenceScenarios = useMemo<FinancialArrangementEvidenceScenarioSelection | null>(() =>
    retainedCalls || retainedPrepayment ? { calls: retainedCalls, prepayment: retainedPrepayment } : null,
  [retainedCalls, retainedPrepayment]);

  useEffect(() => {
    const controller = new AbortController();
    listFinancialArrangementTemplates({ signal: controller.signal })
      .then((loaded) => {
        setTemplates(loaded);
        if (loaded.length > 0)
          setDraft((current) => (current.templateId ? current : { ...current, templateId: loaded[0].templateId, repayment: loaded[0].repayments[0] }));
      })
      .catch((reason: unknown) => { if (!controller.signal.aborted) setError(describeApiError(reason, "Arrangement templates are unavailable.").summary); });
    return () => controller.abort();
  }, []);

  const template = useMemo(() => templates.find((t) => t.templateId === draft.templateId), [templates, draft.templateId]);
  const update = (change: Partial<ArrangementDraft>) => { inFlight.current?.abort(); setBusy(null); setSubmitted(null); setDraft((current) => ({ ...current, ...change })); };
  const explicitSchedule = draft.repayment === "ExplicitSchedule";
  const installments = draft.installments ?? [];
  const delayedDraw = acceptsDraws(draft, template) && (draft.delayedDraw ?? false);
  const draws = draft.draws ?? [];
  const drawsIncomplete = delayedDraw
    && (!optional(draft.commitmentAmount ?? "") || !draft.availabilityEndDate || draws.some((row) => row.date === "" || row.amount.trim() === ""));
  const updateDraw = (index: number, change: Partial<ArrangementDrawDraft>) =>
    update({ draws: draws.map((row, i) => (i === index ? { ...row, ...change } : row)) });
  const numericInvalid = [draft.principal, draft.fixedRate, draft.spread, draft.floor, draft.cap, draft.spreadStepRate ?? "", draft.fixingRate, draft.upfrontFee, draft.callPrice, draft.putPrice ?? "",
    draft.chargeOpeningBalanceFee ? draft.openingBalanceFeeRate : "", draft.pikSharePercent ?? "", ...(explicitSchedule ? installments.map((row) => row.amount) : []),
    ...(delayedDraw ? [draft.commitmentAmount ?? "", draft.commitmentFeeRate ?? "", ...draws.map((row) => row.amount)] : [])]
    .some((value) => value.trim() !== "" && !DECIMAL_LITERAL.test(value.trim()));
  const installmentsIncomplete = explicitSchedule
    && (installments.length === 0 || installments.some((row) => row.paymentDate === "" || row.amount.trim() === ""));
  const updateInstallment = (index: number, change: Partial<ArrangementInstallmentDraft>) =>
    update({ installments: installments.map((row, i) => (i === index ? { ...row, ...change } : row)) });

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (numericInvalid) { setError("Enter plain decimal numbers (for example 6 or 0.06) without exponents."); return; }
    if (installmentsIncomplete) { setError("Give every principal repayment a date and an amount, or choose another repayment structure."); return; }
    if (drawsIncomplete) { setError("State the total commitment, its availability end date, and a date and amount for every planned draw."); return; }
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy("preview");
    setError(null);
    setSubmitted(null);
    try {
      const definition = toArrangementDefinition(draft, template);
      const result = await previewFinancialArrangement({ definition }, { signal: controller.signal });
      if (inFlight.current === controller && !controller.signal.aborted) setSubmitted({ definition, result });
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The arrangement could not be calculated.").summary);
    } finally {
      if (inFlight.current === controller) setBusy(null);
    }
  }

  async function compare() {
    setBusy("compare");
    setError(null);
    try {
      setComparison(await compareFinancialArrangements({
        alternatives,
        discountRate: optional(discountRate),
        discountRateUnit: optional(discountRate) ? draft.rateUnit : null
      }));
    } catch (reason) {
      setError(describeApiError(reason, "The arrangements could not be compared.").summary);
    } finally {
      setBusy(null);
    }
  }

  const text = (label: string, key: keyof ArrangementDraft, props: { type?: string; placeholder?: string; required?: boolean } = {}) => (
    <label className="grid gap-1 font-medium text-muted-foreground">{label}
      <Input aria-label={label} type={props.type} required={props.required} placeholder={props.placeholder} value={(draft[key] as string | undefined) ?? ""} onChange={(e) => update({ [key]: e.target.value } as Partial<ArrangementDraft>)} />
    </label>
  );

  return (
    <section className="grid gap-3 rounded-lg border border-border/70 bg-background/40 p-4 text-xs" aria-label="Financial arrangement builder">
      <div>
        <h3 className="text-sm font-semibold text-foreground">Financial arrangement builder</h3>
        <p className="text-muted-foreground">
          Describe a hypothetical bond or loan from a supported template and inspect its contractual cash flows. Previewing creates
          no security, loan or financial transaction; unsupported components are refused.
        </p>
      </div>

      <form className="grid gap-2 md:grid-cols-4" onSubmit={(e) => void submit(e)} aria-label="Arrangement terms">
        <label className="grid gap-1 font-medium text-muted-foreground md:col-span-2">Template
          <Select aria-label="Template" value={draft.templateId} onChange={(e) => {
            const next = templates.find((t) => t.templateId === e.target.value);
            update({ templateId: e.target.value, repayment: next?.repayments[0] ?? "Bullet", chargeOpeningBalanceFee: false, delayedDraw: false });
          }}>
            {templates.map((t) => <option key={t.templateId} value={t.templateId}>{t.title}</option>)}
          </Select>
        </label>
        {text("Name", "name")}
        {text("Currency", "currency")}
        {text("Start date", "startDate", { type: "date" })}
        {text("Maturity date", "maturityDate", { type: "date" })}
        {text("Principal", "principal", { placeholder: "100000" })}
        <label className="grid gap-1 font-medium text-muted-foreground">Payment frequency
          <Select aria-label="Payment frequency" value={draft.paymentMonths} onChange={(e) => update({ paymentMonths: e.target.value })}>
            <option value="1">Monthly</option><option value="3">Quarterly</option><option value="6">Semi-annual</option>
            <option value="12">Annual</option><option value="0">Single period</option>
          </Select>
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Day count
          <Select aria-label="Day count" value={draft.dayCount} onChange={(e) => update({ dayCount: e.target.value })}>
            {ARRANGEMENT_DAY_COUNTS.map((d) => <option key={d} value={d}>{d}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Rate unit
          <Select aria-label="Rate unit" value={draft.rateUnit} onChange={(e) => update({ rateUnit: e.target.value as ArrangementRateUnit })}>
            <option value="Percent">Percent</option><option value="Fraction">Fraction</option><option value="BasisPoints">Basis points</option>
          </Select>
        </label>
        {template?.floatingRate ? (
          <>
            {text("Reference index", "indexName")}
            {text("Spread", "spread")}
            <label className="grid gap-1 font-medium text-muted-foreground">Floor and cap bound
              <Select aria-label="Floor and cap bound" value={draft.floorCapBasis ?? "AllInRate"}
                onChange={(e) => update({ floorCapBasis: e.target.value as ArrangementFloorCapBasis })}>
                <option value="AllInRate">All-in rate (reference + spread)</option>
                <option value="ReferenceRate">Reference rate only (before spread)</option>
              </Select>
            </label>
            {text((draft.floorCapBasis ?? "AllInRate") === "ReferenceRate" ? "Reference floor" : "All-in floor", "floor")}
            {text((draft.floorCapBasis ?? "AllInRate") === "ReferenceRate" ? "Reference cap" : "All-in cap", "cap")}
            {text("Spread step date (optional, accrual start)", "spreadStepDate", { type: "date" })}
            {text("Stepped spread", "spreadStepRate")}
            {text("Spread step reason", "spreadStepReason", { placeholder: "e.g. margin step-up clause" })}
            {text("Fixing date", "fixingDate", { type: "date" })}
            {text("Fixing rate", "fixingRate")}
            {text("Fixing source", "fixingSource")}
          </>
        ) : text("Fixed rate", "fixedRate")}
        <label className="grid gap-1 font-medium text-muted-foreground">Repayment
          <Select aria-label="Repayment" value={draft.repayment} onChange={(e) => update({ repayment: e.target.value as ArrangementRepaymentKind })}>
            {(template?.repayments ?? []).map((r) => <option key={r} value={r}>{r === "ExplicitSchedule" ? "Explicit principal schedule" : r}</option>)}
          </Select>
        </label>
        {draft.repayment === "InterestOnlyThenEqualPrincipal" ? text("Interest-only periods", "interestOnlyPeriods") : null}
        {explicitSchedule && (
          <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4" aria-label="Explicit principal repayments">
            <legend>Principal repayments</legend>
            <p className="text-muted-foreground">
              List each scheduled principal repayment in {draft.currency || "the arrangement currency"}. Principal not listed is repaid as a balloon at
              maturity. A repayment between payment dates reduces the balance from that day; the interest accrued on it is paid on the
              next payment date. Repayments above the principal, outside the term or on duplicate dates are refused, never adjusted.
            </p>
            {installments.map((row, index) => (
              <div key={index} className="flex flex-wrap items-end gap-2">
                <label className="grid gap-1 font-medium text-muted-foreground">Repayment {index + 1} date
                  <Input aria-label={`Repayment ${index + 1} date`} type="date" required value={row.paymentDate}
                    onChange={(e) => updateInstallment(index, { paymentDate: e.target.value })} />
                </label>
                <label className="grid gap-1 font-medium text-muted-foreground">Repayment {index + 1} amount
                  <Input aria-label={`Repayment ${index + 1} amount`} required placeholder="20000" value={row.amount}
                    onChange={(e) => updateInstallment(index, { amount: e.target.value })} />
                </label>
                <Button type="button" size="sm" variant="ghost" aria-label={`Remove repayment ${index + 1}`}
                  onClick={() => update({ installments: installments.filter((_, i) => i !== index) })}>Remove</Button>
              </div>
            ))}
            <Button type="button" size="sm" variant="outline" className="w-fit" disabled={installments.length >= 1200}
              onClick={() => update({ installments: [...installments, { paymentDate: "", amount: "" }] })}>Add repayment</Button>
          </fieldset>
        )}
        {text("Upfront fee (rate unit, of principal)", "upfrontFee")}
        {template?.allowsCalls ? (
          <>
            {text("First call date (optional)", "firstCallDate", { type: "date" })}
            {text("Call price (% of par)", "callPrice", { placeholder: "100" })}
          </>
        ) : null}
        {template?.allowsPuts ? (
          <>
            {text("First holder put date (optional)", "firstPutDate", { type: "date" })}
            {text("Put price (% of par)", "putPrice", { placeholder: "100" })}
          </>
        ) : null}
        <label className="grid gap-1 font-medium text-muted-foreground">Perspective
          <Select aria-label="Perspective" value={draft.perspective} onChange={(e) => update({ perspective: e.target.value as ArrangementPerspective })}>
            <option value="Lender">Lender (receive)</option><option value="Borrower">Borrower (pay)</option>
          </Select>
        </label>
        {template?.calculableFees.includes("AnnualOpeningBalance") && (
          <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4 md:grid-cols-2">
            <legend>Recurring fee</legend>
            <label className="flex items-center gap-2 md:col-span-2">
              <input type="checkbox" checked={draft.chargeOpeningBalanceFee}
                onChange={(e) => update({ chargeOpeningBalanceFee: e.target.checked })} />
              Charge an annual rate on opening principal using the loan’s accrual periods, day count and payment dates
            </label>
            {draft.chargeOpeningBalanceFee && <>
              {text("Fee identifier", "openingBalanceFeeId", { required: true })}
              {text(`Annual fee rate (${draft.rateUnit})`, "openingBalanceFeeRate", { required: true })}
            </>}
          </fieldset>
        )}
        {template?.allowsCapitalizedInterest && draft.repayment === "Bullet" && (
          <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4 md:grid-cols-2">
            <legend>Payment-in-kind interest</legend>
            {text("Capitalized share of each period's interest (%, optional)", "pikSharePercent", { placeholder: "50" })}
            <p className="text-muted-foreground">The capitalized share is added to principal and repaid at maturity; it is not cash and is never combined with calls or prepayment.</p>
          </fieldset>
        )}
        {acceptsDraws(draft, template) && (
          <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4" aria-label="Delayed draws">
            <legend>Delayed draws</legend>
            <label className="flex items-center gap-2">
              <input type="checkbox" checked={delayedDraw} onChange={(e) => update({ delayedDraw: e.target.checked })} />
              The lender commits more than the start-date principal, and the borrower may draw the rest later
            </label>
            {delayedDraw && <>
              <p className="text-muted-foreground">
                Planned draws are assumptions, not confirmed funding. Repayment never restores the commitment, and whatever is undrawn lapses
                on the availability end date. Draws are not combined with calls, puts, prepayment, payment-in-kind interest or opening-principal fees.
              </p>
              <div className="grid gap-2 md:grid-cols-3">
                {text("Total commitment (including start-date principal)", "commitmentAmount", { required: true })}
                {text("Availability end date", "availabilityEndDate", { type: "date", required: true })}
                {text(`Annual fee on undrawn commitment (${draft.rateUnit}, optional)`, "commitmentFeeRate")}
              </div>
              {draws.map((row, index) => (
                <div key={index} className="flex flex-wrap items-end gap-2">
                  <label className="grid gap-1 font-medium text-muted-foreground">Draw {index + 1} date
                    <Input aria-label={`Draw ${index + 1} date`} type="date" required value={row.date} onChange={(e) => updateDraw(index, { date: e.target.value })} />
                  </label>
                  <label className="grid gap-1 font-medium text-muted-foreground">Draw {index + 1} amount
                    <Input aria-label={`Draw ${index + 1} amount`} required value={row.amount} onChange={(e) => updateDraw(index, { amount: e.target.value })} />
                  </label>
                  <Button type="button" size="sm" variant="ghost" aria-label={`Remove draw ${index + 1}`}
                    onClick={() => update({ draws: draws.filter((_, i) => i !== index) })}>Remove</Button>
                </div>
              ))}
              <Button type="button" size="sm" variant="outline" className="w-fit" disabled={draws.length >= 1200}
                onClick={() => update({ draws: [...draws, { date: "", amount: "" }] })}>Add planned draw</Button>
            </>}
          </fieldset>
        )}
        {template?.allowsPrepayment && (
          <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4 md:grid-cols-2">
            <legend>Voluntary prepayment</legend>
            <label className="flex items-center gap-2 md:col-span-2">
              <input type="checkbox" checked={draft.prepaymentPermitted}
                onChange={(e) => update({ prepaymentPermitted: e.target.checked })} />
              The borrower may prepay principal on scheduled payment dates (never assumed in the projection)
            </label>
            {draft.prepaymentPermitted && text(`Early-repayment fee on prepaid principal (${draft.rateUnit}, optional)`, "prepaymentFeeRate")}
          </fieldset>
        )}
        <div className="flex flex-wrap gap-2 md:col-span-4">
          <Button type="submit" size="sm" disabled={busy !== null || !template} aria-busy={busy === "preview"}>{busy === "preview" ? "Calculating…" : "Preview cash flows"}</Button>
          <Button type="button" size="sm" variant="outline" disabled={!preview?.isCalculated || alternatives.length >= 10}
            onClick={() => { if (preview) { setAlternatives((list) => [...list, preview.definition]); setComparison(null); } }}>
            Add to comparison ({alternatives.length})
          </Button>
        </div>
      </form>

      {template ? (
        <details className="rounded border border-border/60 p-2">
          <summary>Template limitations</summary>
          <ul className="list-disc pl-4">{template.limitations.map((l) => <li key={l}>{l}</li>)}</ul>
        </details>
      ) : null}

      {error ? <StatusBanner tone="danger" role="alert" title="Arrangement request refused" detail={error} /> : null}

      {preview ? (
        <div className="grid gap-2" aria-label="Arrangement preview">
          {preview.diagnostics.length > 0 ? (
            <ul className="grid gap-1 rounded-md border border-amber-500/40 bg-amber-500/10 px-3 py-2" aria-label="Arrangement diagnostics">
              {preview.diagnostics.map((d) => (
                <li key={`${d.code}:${d.field}:${d.message}`}><span className="font-mono">{d.severity} {d.code}</span> ({d.field}): {d.message}</li>
              ))}
            </ul>
          ) : null}
          {preview.totals ? (
            <p className="font-mono" aria-label="Arrangement totals">
              Interest {bondDecimalText(preview.totals.interest)} · principal {bondDecimalText(preview.totals.principal)} · fees {bondDecimalText(preview.totals.fees)} ·
              net payments {bondDecimalText(preview.totals.totalPayments)} ·{preview.totals.drawdowns ? ` planned draws ${bondDecimalText(preview.totals.drawdowns)} (not payments) ·` : ""} WAL {bondDecimalText(preview.totals.weightedAverageLifeYears, "n/a")} years
            </p>
          ) : null}
          {submitted && preview.isCalculated ? (
            <a className="w-fit text-primary underline" download="financial-arrangement.json"
              href={`data:application/json;charset=utf-8,${encodeURIComponent(JSON.stringify(submitted.definition, null, 2))}`}>
              Download arrangement definition
            </a>
          ) : null}
          <DenseDataTable rows={preview.cashFlows} getRowId={(row) => `${row.date}:${row.component}:${row.componentId}:${row.feeAccrual?.periodId ?? ""}:${row.accrualStart ?? ""}`} caption={null}
            ariaLabel="Arrangement contractual cash flows" emptyText="No contractual cash flows: see the diagnostics."
            columns={[
              { id: "date", label: "Date", render: (row) => row.date },
              { id: "component", label: "Component", render: (row) => (row.component === "Fee" ? `Fee · ${row.componentId}` : row.component) },
              { id: "amount", label: `Amount (${preview.definition.currency})`, align: "right", render: (row) => bondDecimalText(row.amount) },
              { id: "balance", label: "Closing balance", align: "right", render: (row) => bondDecimalText(row.closingBalance, "") },
              { id: "basis", label: "Basis", render: (row) => row.feeAccrual ? (
                <div>
                  <div>{row.feeAccrual.undrawnCommitment == null ? `Opening principal ${bondDecimalText(row.openingBalance)}` : `Undrawn commitment ${bondDecimalText(row.feeAccrual.undrawnCommitment)}`} · annual rate {bondDecimalText(row.feeAccrual.annualRate)} ({row.feeAccrual.rateUnit})</div>
                  <div>{row.accrualStart} to {row.accrualEnd} · {row.feeAccrual.dayCount} · year fraction {bondDecimalText(row.feeAccrual.yearFraction)}</div>
                </div>
              ) : row.rateBasis }
            ]} />
          <ul className="grid gap-1" aria-label="Capability assessment">
            {preview.capabilities.map((c) => (
              <li key={c.capability}><span className={`font-mono ${levelTone[c.level] ?? ""}`}>{c.level}</span> {c.capability}: {c.reason}</li>
            ))}
          </ul>
          {submitted && preview.isCalculated ? (
            <FinancialArrangementContingencyPanel definition={submitted.definition} discountRateUnit={draft.rateUnit} onRetainableCallsChange={setRetainedCalls} />
          ) : null}
          {submitted && preview.isCalculated ? (
            <FinancialArrangementPrepaymentPanel definition={submitted.definition} discountRateUnit={draft.rateUnit} onRetainableChange={setRetainedPrepayment} />
          ) : null}
          {/* Mounted for uncalculated floaters too: a forward curve pinned here can complete what the preview could not. */}
          {submitted ? (
            <FinancialArrangementSensitivityPanel definition={submitted.definition} discountRateUnit={draft.rateUnit} />
          ) : null}
          {submitted && preview.isCalculated ? <FinancialArrangementRevisionPanel definition={submitted.definition} /> : null}
          <p className="break-all font-mono text-muted-foreground" aria-label="Arrangement evidence">
            Hypothetical · not postable · no transaction authority · definition {preview.definitionHash}
            {preview.engineResult ? ` · engine output (principal and interest) ${preview.engineResult.evidence.outputHash}` : ""}
          </p>
        </div>
      ) : null}

      {alternatives.length > 0 ? (
        <div className="grid gap-2 border-t border-border/60 pt-3" aria-label="Arrangement comparison">
          <div className="flex flex-wrap items-end gap-2">
            <span>{alternatives.map((a) => a.name).join(" vs ")}</span>
            <label className="grid gap-1 font-medium text-muted-foreground">Analytical discount rate ({draft.rateUnit}, optional)
              <Input aria-label="Analytical discount rate" value={discountRate} onChange={(e) => { setDiscountRate(e.target.value); setComparison(null); }} />
            </label>
            <Button type="button" size="sm" variant="outline" disabled={alternatives.length < 2 || busy !== null} aria-busy={busy === "compare"} onClick={() => void compare()}>
              {busy === "compare" ? "Comparing…" : "Compare"}
            </Button>
            <Button type="button" size="sm" variant="ghost" onClick={() => { setAlternatives([]); setComparison(null); }}>Clear</Button>
          </div>
          {comparison ? (
            <>
              {comparison.diagnostics.map((d) => <p key={d.code} role="status"><span className="font-mono">{d.code}</span>: {d.message}</p>)}
              <DenseDataTable rows={comparison.rows} getRowId={(row) => `${row.definitionHash}:${row.name}`} caption={null}
                ariaLabel="Arrangement comparison rows" emptyText="Nothing comparable."
                columns={[
                  { id: "name", label: "Arrangement", render: (row) => (
                    <div>{row.name}{!row.calculated && row.diagnostics.map((issue) => (
                      <p key={`${issue.code}:${issue.field}:${issue.message}`}>{issue.message}</p>
                    ))}</div>
                  ) },
                  { id: "total", label: "Total payments", align: "right", render: (row) => bondDecimalText(row.totals?.totalPayments) },
                  { id: "interest", label: "Interest Δ", align: "right", render: (row) => bondDecimalText(row.interestDelta, row === comparison.rows[0] && row.calculated ? "baseline" : "Unavailable") },
                  { id: "fees", label: "Fees Δ", align: "right", render: (row) => bondDecimalText(row.feesDelta, row === comparison.rows[0] && row.calculated ? "baseline" : "Unavailable") },
                  { id: "pv", label: "Discounted value", align: "right", render: (row) => bondDecimalText(row.presentValue, "n/a") },
                  { id: "cost", label: "Effective annual cost", align: "right", render: (row) => bondDecimalText(row.effectiveAnnualCost, "n/a") }
                ]} />
              <p className="text-muted-foreground">{comparison.methodology}</p>
            </>
          ) : null}
          <FinancialArrangementObligationPanel alternatives={alternatives} discountRate={discountRate} rateUnit={draft.rateUnit} />
          <FinancialArrangementBreakEvenPanel alternatives={alternatives} discountRate={discountRate} rateUnit={draft.rateUnit}
            onAddSolved={(definition) => { setAlternatives((list) => (list.length >= 10 ? list : [...list, definition])); setComparison(null); }} />
        </div>
      ) : null}
      {preview?.isCalculated && draft.chargeOpeningBalanceFee && (
        <p role="status">Portable evidence does not yet support annual opening-balance fees. Retain the complete preview.</p>
      )}
      <FinancialArrangementEvidencePanel request={previewRequest} scenarios={previewRequest ? evidenceScenarios : null} />
    </section>
  );
}
