/**
 * Less frequent loan servicing: fees, unapplied cash, collateral, PIK interest, status changes,
 * restructures and write-offs. Each form sends one existing command; the server owns every rule.
 */
import { useEffect, useState, type FormEvent, type ReactNode } from "react";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import {
  addLoanCollateral,
  applyLoanUnappliedCash,
  assessLoanFee,
  changeLoanStatus,
  getLoan,
  refundLoanUnappliedCash,
  removeLoanCollateral,
  restructureLoan,
  revalueLoanCollateral,
  setLoanPik,
  writeOffLoan
} from "@/lib/api/loan-servicing.api";
import { formatEnumLabel } from "@/lib/display-labels";
import { percentToFraction } from "@/screens/loan-facility-setup";
import { loanStatusLabel } from "@/screens/loan-book-screen.view-model";
import { ActionForm, failureText, field, labelClass, useServicingCommand } from "@/screens/loan-servicing-command";
import { adjustmentsFor, isActive, loanMoney, STATUS_TARGETS, todayIso, type LoanAdjustment } from "@/screens/loan-servicing.view-model";
import type { LoanCurrency } from "@/types/direct-lending.types";
import type { LoanContractDetail, LoanServicingState } from "@/types/loan-servicing.types";

const LABELS: Record<LoanAdjustment, string> = {
  fee: "Charge a fee",
  applyCash: "Apply unapplied cash",
  refundCash: "Record a refund of unapplied cash",
  addCollateral: "Add collateral",
  revalueCollateral: "Revalue collateral",
  removeCollateral: "Remove collateral",
  pik: "Change PIK interest",
  status: "Change loan status",
  restructure: "Restructure the loan",
  writeOff: "Write off principal"
};

type SubmitEvent = FormEvent<HTMLFormElement>;
type FormRenderer = (submitLabel: string, note: string, onSubmit: (event: FormEvent<HTMLFormElement>) => void, children: ReactNode) => ReactNode;

const CURRENCY_CODES = ["USD", "EUR", "GBP", "JPY"];

const DateInput = ({ label = "Effective date" }: { label?: string }) => <label className={labelClass}>{label}<Input name="date" type="date" defaultValue={todayIso()} required /></label>;
const ReasonInput = () => <label className={labelClass}>Reason<Input name="reason" required pattern=".*\S.*" /></label>;
const AmountInput = ({ max }: { max?: number }) => <label className={labelClass}>Amount<Input name="amount" type="number" min="0" max={max} step="any" required /></label>;

export function LoanServicingAdjustments({ loanId, currency, state, onRecorded }: {
  loanId: string;
  currency: LoanCurrency;
  state: LoanServicingState;
  onRecorded: (message: string) => void;
}) {
  const [adjustment, setAdjustment] = useState<LoanAdjustment | "">("");
  const { busy, error, setError, run, identify } = useServicingCommand((message) => {
    setAdjustment("");
    onRecorded(message);
  });
  const available = adjustmentsFor(state);
  const money = (value: number) => loanMoney(value, currency);
  const collateral = state.collateral ?? [];

  /** Sends one command under an id tied to its exact inputs. */
  function submit<T>(event: SubmitEvent, request: T, send: (request: T, commandId: string) => Promise<string>) {
    event.preventDefault();
    void run(() => send(request, identify(adjustment, request)));
  }
  const form: FormRenderer = (submitLabel, note, onSubmit, children) => {
    return <ActionForm label={LABELS[adjustment as LoanAdjustment]} submit={submitLabel} note={note} busy={busy} onSubmit={onSubmit}>{children}</ActionForm>;
  };
  const collateralPicker = (
    <label className={labelClass}>Collateral
      <Select name="collateral" required defaultValue={collateral[0]?.collateralId}>
        {collateral.map((item) => <option key={item.collateralId} value={item.collateralId}>{item.description} · {loanMoney(item.estimatedValue, item.currency)}</option>)}
      </Select>
    </label>
  );

  return (
    <div className="grid gap-3">
      <label className="grid max-w-xs gap-1 text-xs font-medium text-muted-foreground">Other servicing actions
        <Select value={adjustment} disabled={busy} onChange={(event) => { setAdjustment(event.target.value as LoanAdjustment | ""); setError(null); }}>
          <option value="">Choose an action</option>
          {available.map((item) => <option key={item} value={item}>{LABELS[item]}</option>)}
        </Select>
      </label>

      {adjustment === "fee" ? form("Charge fee", "Adds an amount the borrower owes. The next payment settles it in the loan's payment order.",
        (event) => submit(event, { feeType: field(event, "type"), amount: Number(field(event, "amount")), effectiveDate: field(event, "date"), note: field(event, "note") || null },
          async (request, id) => { const next = await assessLoanFee(loanId, request, id); return `${request.feeType} of ${money(request.amount)} charged. Unpaid fees are ${money(next.balances.feesAccruedUnpaid)}.`; }),
        <><label className={labelClass}>Fee type<Input name="type" required pattern=".*\S.*" /></label><AmountInput /><DateInput /><label className={labelClass}>Note<Input name="note" /></label></>) : null}

      {adjustment === "applyCash" ? form("Apply cash", `Uses cash already held for the borrower to settle amounts owed. ${money(state.balances.unappliedCash)} is held; anything not owed stays held.`,
        (event) => submit(event, { amount: Number(field(event, "amount")), effectiveDate: field(event, "date"), breakdown: null, externalRef: field(event, "reference") || null },
          async (request, id) => { const next = await applyLoanUnappliedCash(loanId, request, id); return `Unapplied cash applied. ${money(next.balances.unappliedCash)} is still held; principal outstanding is ${money(next.balances.principalOutstanding)}.`; }),
        <><AmountInput max={state.balances.unappliedCash} /><DateInput /><label className={labelClass}>Reference<Input name="reference" /></label></>) : null}

      {adjustment === "refundCash" ? form("Record refund", `Records a refund already sent to the borrower; it does not send money. ${money(state.balances.unappliedCash)} is held.`,
        (event) => submit(event, { amount: Number(field(event, "amount")), effectiveDate: field(event, "date"), externalRef: field(event, "reference") },
          async (request, id) => { const next = await refundLoanUnappliedCash(loanId, request, id); return `Refund of ${money(request.amount)} recorded. ${money(next.balances.unappliedCash)} is still held.`; }),
        <><AmountInput max={state.balances.unappliedCash} /><DateInput /><label className={labelClass}>Bank reference<Input name="reference" required pattern=".*\S.*" /></label></>) : null}

      {adjustment === "addCollateral" ? form("Add collateral", "Records an appraised asset securing the loan. It does not change what is owed.",
        (event) => submit(event, { collateralType: Number(field(event, "type")), description: field(event, "description"), estimatedValue: Number(field(event, "amount")), currency: Number(field(event, "currency")), appraisalDate: field(event, "date") },
          async (request, id) => { await addLoanCollateral(loanId, request, id); return `${request.description} added as collateral at ${loanMoney(request.estimatedValue, request.currency)}.`; }),
        <>
          <label className={labelClass}>Type<Select name="type" defaultValue="0"><option value="0">Real estate</option><option value="1">Equipment</option><option value="2">Inventory</option><option value="3">Accounts receivable</option><option value="4">Financial instrument</option><option value="5">Other</option></Select></label>
          <label className={labelClass}>Description<Input name="description" required pattern=".*\S.*" /></label>
          <label className={labelClass}>Appraised value<Input name="amount" type="number" min="0" step="any" required /></label>
          <label className={labelClass}>Currency<Select name="currency" defaultValue="0">{CURRENCY_CODES.map((code, index) => <option key={code} value={index}>{code}</option>)}</Select></label>
          <DateInput label="Appraisal date" />
        </>) : null}

      {adjustment === "revalueCollateral" ? form("Record value", "Replaces the current value with a new appraisal. Earlier values stay in the loan's history.",
        (event) => submit(event, { collateralId: field(event, "collateral"), newEstimatedValue: Number(field(event, "amount")), newAppraisalDate: field(event, "date") },
          async (request, id) => {
            const next = await revalueLoanCollateral(loanId, request, id);
            // The server ignores an item that is no longer on the loan, so check it is there before saying it changed.
            const item = next.collateral?.find((candidate) => candidate.collateralId === request.collateralId);
            return item ? `${item.description} revalued to ${loanMoney(item.estimatedValue, item.currency)}.` : "That collateral is no longer on the loan, so no value was recorded.";
          }),
        <>{collateralPicker}<label className={labelClass}>New appraised value<Input name="amount" type="number" min="0" step="any" required /></label><DateInput label="Appraisal date" /></>) : null}

      {adjustment === "removeCollateral" ? form("Remove collateral", "Releases the asset from the loan. Its record stays in the loan's history.",
        (event) => submit(event, { collateralId: field(event, "collateral"), reason: field(event, "reason") },
          async (request, id) => { await removeLoanCollateral(loanId, request, id); return "Collateral removed from the loan."; }),
        <>{collateralPicker}<ReasonInput /></>) : null}

      {adjustment === "pik" ? form(state.isPikToggled ? "Turn PIK off" : "Turn PIK on",
        `Applies from the next accrual posted, whatever the effective date. ${state.isPikToggled ? "Interest already added to principal is not reversed." : "Interest is then added to principal instead of being owed in cash."} If the loan has a PIK capitalization policy, its agreed share and dates apply, and a policy that always defers interest ignores this setting.`,
        (event) => submit(event, { enablePik: !state.isPikToggled, effectiveDate: field(event, "date"), reason: field(event, "reason") },
          async (request, id) => { await setLoanPik(loanId, request, id); return `PIK interest turned ${request.enablePik ? "on" : "off"}. This applies from the next accrual posted.`; }),
        <><DateInput /><ReasonInput /></>) : null}

      {adjustment === "status" ? form("Change status", "Accruals, drawdowns and use of held cash need an Active loan. A loan can be closed only when nothing is owed, including PIK interest, and no cash or prepaid interest is held.",
        (event) => submit(event, { newStatus: Number(field(event, "status")), effectiveDate: field(event, "date"), reason: field(event, "reason") },
          async (request, id) => { const next = await changeLoanStatus(loanId, request, id); return `Loan status changed to ${loanStatusLabel(next.status)}.`; }),
        <><label className={labelClass}>New status<Select name="status">{STATUS_TARGETS.filter((status) => loanStatusLabel(status) !== loanStatusLabel(state.status)).map((status) => <option key={status} value={status}>{formatEnumLabel(loanStatusLabel(status))}</option>)}</Select></label><DateInput /><ReasonInput /></>) : null}

      {adjustment === "writeOff" ? form("Write off", `Reduces principal the borrower will not repay. It cannot be undone here. It also lowers the amount drawn, so the same amount becomes available to draw and counts toward any commitment fee. ${money(state.balances.principalOutstanding)} is outstanding.`,
        (event) => submit(event, { amount: Number(field(event, "amount")), effectiveDate: field(event, "date"), reason: field(event, "reason") },
          async (request, id) => { const next = await writeOffLoan(loanId, request, id); return `Write-off recorded. Principal outstanding is ${money(next.balances.principalOutstanding)}.`; }),
        <><AmountInput max={state.balances.principalOutstanding} /><DateInput /><ReasonInput /></>) : null}

      {adjustment === "restructure" ? <RestructureForm loanId={loanId} currency={currency} state={state} busy={busy} run={run} identify={identify} /> : null}
      {state.balances.unappliedCash > 0 && !isActive(state.status) ? <p className="text-sm text-muted-foreground">{money(state.balances.unappliedCash)} is held for the borrower. It can be applied or refunded only while the loan is Active.</p> : null}
      {error ? <StatusBanner tone="danger" role="alert" title="The action did not complete" detail={error} /> : null}
    </div>
  );
}

const RESTRUCTURE_TYPES = [["0", "Extend maturity"], ["1", "Reduce the interest rate"], ["2", "Reduce principal"]] as const;

/** New terms start from the ones on record, read when the form opens, with only the chosen term changed. */
function RestructureForm({ loanId, currency, state, busy, run, identify }: {
  loanId: string;
  currency: LoanCurrency;
  state: LoanServicingState;
  busy: boolean;
} & Pick<ReturnType<typeof useServicingCommand>, "run" | "identify">) {
  const [type, setType] = useState("0");
  const [loan, setLoan] = useState<LoanContractDetail | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    getLoan(loanId, { signal: controller.signal })
      .then((next) => { if (!controller.signal.aborted) setLoan(next); })
      .catch((reason: unknown) => { if (!controller.signal.aborted) setError(failureText(reason)); });
    return () => controller.abort();
  }, [loanId]);

  if (error) return <StatusBanner tone="danger" role="alert" title="The current terms could not be read" detail={`${error} Nothing was recorded.`} />;
  if (!loan) return <p role="status" className="text-sm text-muted-foreground">Loading the current terms.</p>;
  const terms = loan.currentTerms;
  // A floating loan accrues at its last rate reset, so changing the spread here would not change its rate.
  const fixed = terms.fixedAnnualRate !== null && terms.fixedAnnualRate !== undefined;
  const types = RESTRUCTURE_TYPES.filter(([value]) => fixed || value !== "1");

  return (
    <ActionForm label="Restructure the loan" submit="Restructure" busy={busy}
      note={`Records agreed new terms and puts the loan in Workout. Change its status back to Active to accrue or draw again.${fixed ? "" : " A floating rate changes through a rate reset, not here."}`}
      onSubmit={(event) => {
        event.preventDefault();
        const request = {
          restructuringType: Number(type),
          reason: field(event, "reason"),
          effectiveDate: field(event, "date"),
          newTerms: type === "0" ? { ...terms, maturityDate: field(event, "maturity") }
            : type === "1" ? { ...terms, fixedAnnualRate: percentToFraction(field(event, "rate")) }
            : null,
          haircutAmount: type === "2" ? Number(field(event, "amount")) : null,
          expectedTermsVersion: loan.currentTermsVersion
        };
        void run(async () => {
          await restructureLoan(loanId, request, identify("restructure", request));
          return "Restructure recorded. The loan is now in Workout.";
        });
      }}>
      <label className={labelClass}>Change<Select value={type} onChange={(event) => setType(event.target.value)}>{types.map(([value, label]) => <option key={value} value={value}>{label}</option>)}</Select></label>
      {type === "0" ? <label className={labelClass}>New maturity date<Input name="maturity" type="date" min={terms.maturityDate} defaultValue={terms.maturityDate} required /></label> : null}
      {type === "1" ? <label className={labelClass}>New fixed annual rate (%)<Input name="rate" type="number" step="any" required /></label> : null}
      {type === "2" ? <label className={labelClass}>Principal forgiven ({loanMoney(state.balances.principalOutstanding, currency)} outstanding)<Input name="amount" type="number" min="0" max={state.balances.principalOutstanding} step="any" required /></label> : null}
      <DateInput />
      <ReasonInput />
    </ActionForm>
  );
}
