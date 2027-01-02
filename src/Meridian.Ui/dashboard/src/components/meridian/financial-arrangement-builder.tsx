import { RepaymentDesignPanel } from "@/components/meridian/repayment-design-panel";
import { type FormEvent, useEffect, useMemo, useRef, useState } from "react";
import { ArrangementCalendarFields, ArrangementCalendarEvidence } from "./financial-arrangement-calendar";
import { ArrangementInterim } from "./financial-arrangement-interim";
import { ArrangementStudyReplay } from "./financial-arrangement-study";
import { ValuationReplay } from "./financial-arrangement-valuation-evidence";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { FinancialArrangementBreakEvenPanel } from "@/components/meridian/financial-arrangement-break-even-panel";
import { ArrangementCommitmentTable, ArrangementDrawFields } from "@/components/meridian/financial-arrangement-delayed-draw";
import {
  ARRANGEMENT_FREQUENCIES,
  calendarInputError,
  type ArrangementDraft,
  type ArrangementInstallmentDraft,
  ignoredTerms,
  initialDraft,
  readArrangementDefinition,
  toArrangementDefinition
} from "@/components/meridian/financial-arrangement-draft";
import { FinancialArrangementContingencyPanel } from "@/components/meridian/financial-arrangement-contingency-panel";
import { FinancialArrangementEvidencePanel } from "@/components/meridian/financial-arrangement-evidence-panel";
import { FinancialArrangementFinancialsPanel } from "@/components/meridian/financial-arrangement-financials-panel";
import { FinancialArrangementObligationPanel } from "@/components/meridian/financial-arrangement-obligation-panel";
import { FinancialArrangementOpenDefinition } from "@/components/meridian/financial-arrangement-open-definition";
import { FinancialArrangementPrepaymentPanel } from "@/components/meridian/financial-arrangement-prepayment-panel";
import { ArrangementFeeRows, feeChargeOptions } from "@/components/meridian/financial-arrangement-fee-rows";
import { ArrangementExerciseRows, ArrangementRateRevisionRows, ArrangementRateRows } from "@/components/meridian/financial-arrangement-rate-rows";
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

export { toArrangementDefinition } from "@/components/meridian/financial-arrangement-draft";
export type { ArrangementDraft, ArrangementInstallmentDraft } from "@/components/meridian/financial-arrangement-draft";

const optional = (value: string) => (value.trim() === "" ? null : value.trim());
const hasOpeningBalanceFee = (definition: FinancialArrangementDefinition) => definition.fees?.some((fee) => fee.kind === "AnnualOpeningBalance") ?? false;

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
  const [submitted, setSubmitted] = useState<{ definition: FinancialArrangementDefinition; result: FinancialArrangementPreview; asSaved?: boolean } | null>(null);
  const preview = submitted?.result;
  const previewRequest = useMemo<FinancialArrangementPreviewRequest | null>(() =>
    submitted?.result.isCalculated && !hasOpeningBalanceFee(submitted.definition) ? { definition: submitted.definition } : null,
  [submitted]);
  const [alternatives, setAlternatives] = useState<FinancialArrangementDefinition[]>([]);
  const [discountRate, setDiscountRate] = useState("");
  const [comparison, setComparison] = useState<FinancialArrangementComparison | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState<string | null>(null);
  const formRef = useRef<HTMLFormElement | null>(null);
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
  const update = (change: Partial<ArrangementDraft>) => { inFlight.current?.abort(); setBusy(null); setSubmitted(null); setCopied(null); setDraft((current) => ({ ...current, ...change })); };
  const explicitSchedule = draft.repayment === "ExplicitSchedule";
  const installments = draft.installments ?? [];
  const rateRevisions = template?.floatingRate ? [] : draft.rateRevisions ?? [];
  const exerciseRows = [...(template?.allowsCalls ? draft.moreCalls ?? [] : []), ...(template?.allowsPuts ? draft.morePuts ?? [] : [])];
  const termRowsIncomplete = (draft.otherFees ?? []).some((row) => !row.feeId.trim() || !row.amount.trim())
    || rateRevisions.some((row) => !row.date || !row.rate.trim() || !row.reason.trim())
    || exerciseRows.some((row) => !row.date || !row.price.trim());
  const numericInvalid = [draft.principal, draft.fixedRate, draft.spread, draft.floor, draft.cap, draft.spreadStepRate ?? "", draft.fixingRate, draft.upfrontFee, draft.callPrice, draft.putPrice ?? "",
    draft.chargeOpeningBalanceFee ? draft.openingBalanceFeeRate : "", draft.pikSharePercent ?? "", ...(explicitSchedule ? installments.map((row) => row.amount) : []),
    ...(template?.floatingRate ? [...(draft.moreFixings ?? []).map((row) => row.rate), ...(draft.moreSpreadSteps ?? []).map((row) => row.spread)] : []),
    ...(draft.otherFees ?? []).map((row) => row.amount), ...rateRevisions.map((row) => row.rate), ...exerciseRows.map((row) => row.price),
    ...(template?.usesDelayedDraw ? [draft.commitmentFeeRate ?? "", draft.drawFeeRate ?? "", draft.cancellationFeeRate ?? "", ...(draft.draws ?? []).map((row) => row.amount), ...(draft.reductions ?? []).map((row) => row.amount)] : [])]
    .some((value) => value.trim() !== "" && !DECIMAL_LITERAL.test(value.trim()));
  const installmentsIncomplete = explicitSchedule
    && (installments.length === 0 || installments.some((row) => row.paymentDate === "" || row.amount.trim() === ""));
  const drawsIncomplete = Boolean(template?.usesDelayedDraw)
    && (!draft.commitmentTerminationDate || !draft.draws?.length || draft.draws.some((row) => row.date === "" || row.amount.trim() === ""));
  const reductionsIncomplete = Boolean(template?.usesDelayedDraw)
    && (draft.reductions ?? []).some((row) => row.date === "" || row.amount.trim() === "" || row.reason.trim() === "");
  const rateRowsIncomplete = Boolean(template?.floatingRate)
    && ((draft.moreFixings ?? []).some((row) => !row.date || !row.rate.trim() || !row.source.trim())
      || (draft.moreSpreadSteps ?? []).some((row) => !row.date || !row.spread.trim() || !row.reason.trim()));
  const previewUnit = submitted?.definition.rateUnit ?? draft.rateUnit;
  const interestOnlyMissing = draft.repayment === "InterestOnlyThenEqualPrincipal" && !/^[1-9]\d*$/.test(draft.interestOnlyPeriods.trim());
  const updateInstallment = (index: number, change: Partial<ArrangementInstallmentDraft>) =>
    update({ installments: installments.map((row, i) => (i === index ? { ...row, ...change } : row)) });

  async function submit(event: FormEvent) {
    event.preventDefault();
    const calendarError = calendarInputError(draft);
    if (calendarError) { setError(calendarError); return; }
    if (numericInvalid) { setError("Enter plain decimal numbers (for example 6 or 0.06) without exponents."); return; }
    if (installmentsIncomplete) { setError("Give every principal repayment a date and an amount, or choose another repayment structure."); return; }
    if (drawsIncomplete) { setError("Give the commitment a termination date and at least one draw, each with a date and an amount."); return; }
    if (reductionsIncomplete) { setError("Give every commitment reduction a date, an amount and a reason, or remove it."); return; }
    if (rateRowsIncomplete) { setError("Give every added fixing a date, a rate and a source, and every added spread step a date, a spread and a reason."); return; }
    if (interestOnlyMissing) { setError("State how many interest-only periods come before the first equal repayment, as a whole number of at least one."); return; }
    if (termRowsIncomplete) { setError("Complete every added row: a fee needs an identifier and an amount, a rate change a date, a rate and a reason, and a call or put a date and a price."); return; }
    await calculate(toArrangementDefinition(draft, template));
  }

  /** Copies terms already on this page into the form, under the same exact-rebuild rule as a saved file. */
  function editCopy(definition: FinancialArrangementDefinition, kept: string) {
    const opened = readArrangementDefinition(JSON.stringify(definition), templates);
    if (!opened.draft) { setError(`The form cannot hold every term of “${definition.name}”, so it is unchanged. Not editable here: ${opened.unmapped.join(", ")}.`); return; }
    setError(null);
    update(opened.draft);
    setCopied(`Copied the terms of “${definition.name}” into the form. ${kept}`);
    formRef.current?.scrollIntoView?.({ block: "start" });
  }

  async function calculate(definition: FinancialArrangementDefinition, asSaved = false) {
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy("preview");
    setError(null);
    setSubmitted(null);
    try {
      const result = await previewFinancialArrangement({ definition }, { signal: controller.signal });
      if (inFlight.current !== controller || controller.signal.aborted) return;
      const ignored = asSaved ? ignoredTerms(definition, result.definition) : [];
      if (ignored.length > 0) setError(`The server does not know these saved terms, so no result is shown: ${ignored.join(", ")}.`);
      else setSubmitted({ definition, result, asSaved });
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

      <RepaymentDesignPanel />
      <FinancialArrangementOpenDefinition templates={templates} disabled={busy !== null}
        onEdit={(opened) => { setError(null); setDiscountRate(""); setComparison(null); update(opened); }} onPreviewAsSaved={(definition) => void calculate(definition, true)} />

      {copied ? <p role="status" aria-label="Copied terms">{copied}</p> : null}

      <form ref={formRef} className="grid gap-2 md:grid-cols-4" onSubmit={(e) => void submit(e)} aria-label="Arrangement terms">
        <label className="grid gap-1 font-medium text-muted-foreground md:col-span-2">Template
          <Select aria-label="Template" value={draft.templateId} onChange={(e) => {
            const next = templates.find((t) => t.templateId === e.target.value);
            update({ templateId: e.target.value, repayment: next?.repayments[0] ?? "Bullet", chargeOpeningBalanceFee: false,
              otherFees: (draft.otherFees ?? []).filter((fee) => feeChargeOptions(next).some((option) => option.kind === fee.kind && option.basis === fee.basis)) });
          }}>
            {templates.map((t) => <option key={t.templateId} value={t.templateId}>{t.title}</option>)}
          </Select>
        </label>
        {text("Name", "name")}
        {text("Currency", "currency")}
        {text("Start date", "startDate", { type: "date" })}
        {text("Maturity date", "maturityDate", { type: "date" })}
        {text("First regular payment date (optional, short first period)", "firstRegularDate", { type: "date" })}
        {text(template?.usesDelayedDraw ? "Total commitment" : "Principal", "principal", { placeholder: "100000" })}
        <label className="grid gap-1 font-medium text-muted-foreground">Payment frequency
          <Select aria-label="Payment frequency" value={draft.paymentMonths} onChange={(e) => update({ paymentMonths: e.target.value })}>
            {ARRANGEMENT_FREQUENCIES.map(([months, label]) => <option key={months} value={months}>{label}</option>)}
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
        <ArrangementCalendarFields draft={draft} update={update} />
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
            <ArrangementRateRows fixings={draft.moreFixings ?? []} steps={draft.moreSpreadSteps ?? []} onChange={update} />
          </>
        ) : text("Fixed rate", "fixedRate")}
        {template && !template.floatingRate ? (
          <ArrangementRateRevisionRows rows={draft.rateRevisions ?? []} onChange={(rows) => update({ rateRevisions: rows })} />
        ) : null}
        <label className="grid gap-1 font-medium text-muted-foreground">Repayment
          <Select aria-label="Repayment" value={draft.repayment} onChange={(e) => update({ repayment: e.target.value as ArrangementRepaymentKind })}>
            {(template?.repayments ?? []).map((r) => <option key={r} value={r}>{r === "ExplicitSchedule" ? "Explicit principal schedule" : r === "InterestOnlyThenEqualPrincipal" ? "Interest-only, then equal principal" : r}</option>)}
          </Select>
        </label>
        {draft.repayment === "InterestOnlyThenEqualPrincipal" ? text("Interest-only periods", "interestOnlyPeriods") : null}
        {draft.repayment === "InterestOnlyThenEqualPrincipal" && template?.usesDelayedDraw ? (
          <p className="text-muted-foreground md:col-span-4">Equal repayments divide the total drawn. The first one must fall after the commitment terminates.</p>
        ) : null}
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
        {template?.usesDelayedDraw && (
          <ArrangementDrawFields draft={draft} currency={draft.currency} rateUnit={draft.rateUnit} onChange={update} />
        )}
        {text(template?.usesDelayedDraw ? "Upfront fee (rate unit, of commitment)" : "Upfront fee (rate unit, of principal)", "upfrontFee")}
        {template ? (
          <ArrangementFeeRows rows={draft.otherFees ?? []} options={feeChargeOptions(template)} currency={draft.currency} rateUnit={draft.rateUnit}
            onChange={(otherFees) => update({ otherFees })} />
        ) : null}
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
        {template?.allowsCalls || template?.allowsPuts ? (
          <ArrangementExerciseRows calls={template.allowsCalls ? draft.moreCalls ?? [] : undefined} puts={template.allowsPuts ? draft.morePuts ?? [] : undefined} onChange={update} />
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
          {submitted?.asSaved ? <p role="status">Showing the saved definition “{submitted.definition.name}”, not the terms in the form.</p> : null}
          {preview.diagnostics.length > 0 ? (
            <ul className="grid gap-1 rounded-md border border-amber-500/40 bg-amber-500/10 px-3 py-2" aria-label="Arrangement diagnostics">
              {preview.diagnostics.map((d) => (
                <li key={`${d.code}:${d.field}:${d.message}`}><span className="font-mono">{d.severity} {d.code}</span> ({d.field}): {d.message}</li>
              ))}
            </ul>
          ) : null}
          <ArrangementCalendarEvidence preview={preview} />
          {preview.totals ? (
            <p className="font-mono" aria-label="Arrangement totals">
              Interest {bondDecimalText(preview.totals.interest)} · principal {bondDecimalText(preview.totals.principal)} · fees {bondDecimalText(preview.totals.fees)} ·
              net payments {bondDecimalText(preview.totals.totalPayments)} · WAL {bondDecimalText(preview.totals.weightedAverageLifeYears, "n/a")} years
            </p>
          ) : null}
          {submitted && preview.isCalculated ? (
            <a className="w-fit text-primary underline" download="financial-arrangement.json"
              href={`data:application/json;charset=utf-8,${encodeURIComponent(JSON.stringify(submitted.definition, null, 2))}`}>
              Download arrangement definition
            </a>
          ) : null}
          <DenseDataTable rows={preview.cashFlows} getRowId={(row) => `${row.date}:${row.component}:${row.componentId}:${row.feeAccrual?.periodId ?? row.accrualStart ?? ""}`} caption={null}
            ariaLabel="Arrangement contractual cash flows" emptyText="No contractual cash flows: see the diagnostics."
            columns={[
              { id: "date", label: "Date", render: (row) => row.date },
              { id: "accrual", label: "Accrual dates", render: (row) => row.accrualStart && row.accrualEnd ? `${row.accrualStart} to ${row.accrualEnd}` : "" },
              { id: "component", label: "Component", render: (row) => (row.component === "Fee" ? `Fee · ${row.componentId}` : row.component) },
              { id: "amount", label: `Amount (${preview.definition.currency})`, align: "right", render: (row) => bondDecimalText(row.amount) },
              { id: "balance", label: "Closing balance", align: "right", render: (row) => bondDecimalText(row.closingBalance, "") },
              { id: "basis", label: "Basis", render: (row) => row.feeAccrual ? (
                <div>
                  <div>{row.feeAccrual.averageUndrawn != null
                    ? <>Average undrawn {bondDecimalText(row.feeAccrual.averageUndrawn)}</>
                    : <>Opening principal {bondDecimalText(row.openingBalance)}</>} · annual rate {bondDecimalText(row.feeAccrual.annualRate)} ({row.feeAccrual.rateUnit})</div>
                  <div>{row.accrualStart} to {row.accrualEnd} · {row.feeAccrual.dayCount} · year fraction {bondDecimalText(row.feeAccrual.yearFraction)}</div>
                </div>
              ) : row.rateBasis }
            ]} />
          {preview.commitment ? <ArrangementCommitmentTable commitment={preview.commitment} currency={preview.definition.currency} /> : null}
          <ul className="grid gap-1" aria-label="Capability assessment">
            {preview.capabilities.map((c) => (
              <li key={c.capability}><span className={`font-mono ${levelTone[c.level] ?? ""}`}>{c.level}</span> {c.capability}: {c.reason}</li>
            ))}
          </ul>
          {submitted && preview.isCalculated ? (
            <FinancialArrangementContingencyPanel definition={submitted.definition} discountRateUnit={previewUnit} onRetainableCallsChange={setRetainedCalls} />
          ) : null}
          {submitted && preview.isCalculated ? (
            <FinancialArrangementPrepaymentPanel definition={submitted.definition} discountRateUnit={previewUnit} onRetainableChange={setRetainedPrepayment} />
          ) : null}
          {/* Mounted for uncalculated floaters too: a forward curve pinned here can complete what the preview could not. */}
          {submitted ? (
            <FinancialArrangementSensitivityPanel definition={submitted.definition} discountRateUnit={previewUnit} />
          ) : null}
          {submitted && preview.isCalculated ? <ArrangementInterim definition={submitted.definition} /> : null}
          {submitted && preview.isCalculated ? <FinancialArrangementRevisionPanel definition={submitted.definition} /> : null}
          {submitted && preview.isCalculated ? <FinancialArrangementFinancialsPanel definition={submitted.definition} others={alternatives} /> : null}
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
          <div className="flex flex-wrap gap-2">
            {alternatives.map((alternative, index) => (
              <Button key={index} type="button" size="sm" variant="ghost" aria-label={`Edit a copy of arrangement ${index + 1}: ${alternative.name}`}
                onClick={() => editCopy(alternative, "The comparison keeps the original.")}>Edit a copy of {alternative.name}</Button>
            ))}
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
      {submitted?.result.isCalculated && hasOpeningBalanceFee(submitted.definition) && (
        <p role="status">Portable evidence does not yet support annual opening-balance fees. Retain the complete preview.</p>
      )}
      <ArrangementStudyReplay />
      <ValuationReplay />
      <FinancialArrangementEvidencePanel request={previewRequest} scenarios={previewRequest ? evidenceScenarios : null}
        onEditTerms={(definition) => editCopy(definition, "Its as-of date, forward curves and saved scenarios were not copied, and the evidence file is unchanged.")} />
    </section>
  );
}
