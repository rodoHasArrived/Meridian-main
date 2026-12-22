/**
 * Loan servicing commands for one facility: activate, book a drawdown, post a daily accrual and record
 * a borrower payment. A payment is recorded only after its server-calculated allocation is shown, and
 * the allocation is checked again immediately before recording.
 */
import { useState, type FormEvent, type ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { useCommandIdentity } from "@/hooks/use-command-identity";
import { isApiError } from "@/lib/api-errors";
import { activateLoan, bookLoanDrawdown, postLoanAccrual, previewLoanPayment, recordLoanPayment } from "@/lib/api/loan-servicing.api";
import { canActivate, changedBalances, isActive, loanMoney, resolutionLines, sameAllocation, todayIso } from "@/screens/loan-servicing.view-model";
import type { LoanCurrency } from "@/types/direct-lending.types";
import type { LoanPaymentPreview, LoanPaymentRequest, LoanServicingState } from "@/types/loan-servicing.types";

type Action = "activate" | "drawdown" | "accrual" | "payment";

const labelClass = "grid gap-1 text-xs font-medium text-muted-foreground";
const field = (event: FormEvent<HTMLFormElement>, name: string) => String(new FormData(event.currentTarget).get(name) ?? "").trim();

const isRefusal = (reason: unknown) => isApiError(reason) && reason.status < 500;

/** The payment was not sent: its allocation could not be confirmed, or it changed. */
class PaymentNotSent extends Error {}

const failureText = (reason: unknown) => (reason instanceof Error ? reason.message : "Request failed.");

/** Wording depends on whether the command may already be recorded, not only on the last response. */
function commandFailure(reason: unknown, uncertain: boolean): string {
  return uncertain
    ? `${failureText(reason)} The outcome is unknown. Submit the same values again to finish it: a request that was already recorded is not applied twice.`
    : `${failureText(reason)} Nothing was recorded.`;
}

export function LoanServicingActions({ loanId, currency, state, onRecorded }: {
  loanId: string;
  currency: LoanCurrency;
  state: LoanServicingState;
  onRecorded: (message: string) => void;
}) {
  const [action, setAction] = useState<Action | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const { identify, isUncertain, settle, fail } = useCommandIdentity();
  const active = isActive(state.status);

  async function run(work: () => Promise<string>) {
    setBusy(true);
    setError(null);
    try {
      const message = await work();
      settle();
      setAction(null);
      onRecorded(message);
    } catch (reason) {
      setError(reason instanceof PaymentNotSent ? reason.message : commandFailure(reason, fail(isRefusal(reason))));
    } finally {
      setBusy(false);
    }
  }

  function activate(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const date = field(event, "date");
    void run(async () => {
      await activateLoan(loanId, date, identify("activate", date));
      return `Facility activated from ${date}.`;
    });
  }

  function drawdown(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const request = {
      amount: Number(field(event, "amount")),
      tradeDate: field(event, "trade"),
      settleDate: field(event, "settle"),
      externalRef: field(event, "reference") || null
    };
    void run(async () => {
      const next = await bookLoanDrawdown(loanId, request, identify("drawdown", request));
      return `Drawdown of ${loanMoney(request.amount, currency)} booked. Principal outstanding is ${loanMoney(next.balances.principalOutstanding, currency)}.`;
    });
  }

  function accrual(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const date = field(event, "date");
    void run(async () => {
      const entry = await postLoanAccrual(loanId, date, identify("accrual", date));
      return `Accrual for ${entry.accrualDate} posted: interest ${loanMoney(entry.interestAmount, currency)}, commitment fee ${loanMoney(entry.commitmentFeeAmount, currency)}.`;
    });
  }

  const toggle = (next: Action, label: string) => (
    <Button key={next} type="button" size="sm" variant={action === next ? "default" : "outline"} aria-expanded={action === next} disabled={busy}
      onClick={() => { setAction(action === next ? null : next); setError(null); }}>
      {label}
    </Button>
  );

  return (
    <div className="grid gap-3">
      <div className="flex flex-wrap gap-2" role="group" aria-label="Servicing actions">
        {canActivate(state.status) ? toggle("activate", "Activate facility") : null}
        {active ? toggle("payment", "Record payment") : null}
        {active ? toggle("drawdown", "Book drawdown") : null}
        {active ? toggle("accrual", "Post accrual") : null}
        {/* The payment command accepts receipts on impaired loans, where cash still arrives. */}
        {!active && !canActivate(state.status) && state.balances.principalOutstanding > 0 ? toggle("payment", "Record payment") : null}
      </div>
      {action === "activate" ? (
        <ActionForm label="Activate facility" submit="Activate" busy={busy} onSubmit={activate} note="Starts servicing. The activation date cannot be changed afterwards.">
          <label className={labelClass}>Activation date<Input name="date" type="date" defaultValue={todayIso()} required /></label>
        </ActionForm>
      ) : null}
      {action === "drawdown" ? (
        <ActionForm label="Book drawdown" submit="Book drawdown" busy={busy} onSubmit={drawdown} note={`Records a drawdown already agreed with the borrower; it does not send money. ${loanMoney(state.availableToDraw, currency)} is available to draw.`}>
          <label className={labelClass}>Amount<Input name="amount" type="number" min="0" step="any" required /></label>
          <label className={labelClass}>Trade date<Input name="trade" type="date" defaultValue={todayIso()} required /></label>
          <label className={labelClass}>Settlement date<Input name="settle" type="date" defaultValue={todayIso()} required /></label>
          <label className={labelClass}>Bank reference<Input name="reference" /></label>
        </ActionForm>
      ) : null}
      {action === "accrual" ? (
        <ActionForm label="Post accrual" submit="Post accrual" busy={busy} onSubmit={accrual} note={`Posts one day of interest and unused-commitment fee. Last accrual: ${state.lastAccrualDate ?? "none"}.`}>
          <label className={labelClass}>Accrual date<Input name="date" type="date" defaultValue={todayIso()} required /></label>
        </ActionForm>
      ) : null}
      {action === "payment" ? (
        <PaymentForm loanId={loanId} currency={currency} busy={busy}
          onEdit={() => setError(null)}
          onRecord={(request, reviewed, onChanged) => run(async () => {
            // After a lost response the payment itself may be what changed the loan, so finish that
            // command by its id instead of comparing against balances it already moved.
            if (!isUncertain("payment", request)) {
              const current = await previewLoanPayment(loanId, request).catch((reason: unknown) => {
                throw new PaymentNotSent(`${failureText(reason)} The allocation could not be confirmed, so nothing was recorded.`);
              });
              if (!sameAllocation(reviewed, current)) {
                onChanged(current);
                throw new PaymentNotSent("The loan changed after you reviewed this payment. Nothing was recorded. Review the updated allocation, then record it.");
              }
            }
            const next = await recordLoanPayment(loanId, request, identify("payment", request));
            return `Payment of ${loanMoney(request.amount, currency)} recorded. Principal outstanding is ${loanMoney(next.balances.principalOutstanding, currency)}; its allocation is listed under Cash and allocations.`;
          })} />
      ) : null}
      {error ? <StatusBanner tone="danger" role="alert" title="The action did not complete" detail={error} /> : null}
    </div>
  );
}

function ActionForm({ label, submit, note, busy, onSubmit, children }: { label: string; submit: string; note: string; busy: boolean; onSubmit: (event: FormEvent<HTMLFormElement>) => void; children: ReactNode }) {
  return (
    <form aria-label={label} className="grid gap-2 rounded-md border border-border/60 bg-secondary/25 p-3" onSubmit={onSubmit}>
      <p className="text-xs text-muted-foreground">{note}</p>
      <fieldset disabled={busy} className="grid items-end gap-2 sm:grid-cols-5">
        {children}
        <Button type="submit" size="sm" busy={busy} busyLabel="Recording…">{submit}</Button>
      </fieldset>
    </form>
  );
}

function PaymentForm({ loanId, currency, busy, onEdit, onRecord }: {
  loanId: string;
  currency: LoanCurrency;
  busy: boolean;
  onEdit: () => void;
  onRecord: (request: LoanPaymentRequest, reviewed: LoanPaymentPreview, onChanged: (current: LoanPaymentPreview) => void) => Promise<void>;
}) {
  const [reviewed, setReviewed] = useState<{ request: LoanPaymentRequest; preview: LoanPaymentPreview } | null>(null);
  const [previewing, setPreviewing] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function preview(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const request: LoanPaymentRequest = {
      amount: Number(field(event, "amount")),
      effectiveDate: field(event, "date"),
      breakdown: null,
      externalRef: field(event, "reference") || null
    };
    setPreviewing(true);
    setError(null);
    setReviewed(null);
    onEdit();
    try {
      setReviewed({ request, preview: await previewLoanPayment(loanId, request) });
    } catch (reason) {
      setError(failureText(reason));
    } finally {
      setPreviewing(false);
    }
  }

  return (
    <div className="grid gap-2">
      {/* Editing any value withdraws the reviewed allocation, so it can never be recorded for other inputs. */}
      <form aria-label="Record payment" className="grid gap-2 rounded-md border border-border/60 bg-secondary/25 p-3" onChange={() => setReviewed(null)} onSubmit={(event) => void preview(event)}>
        <p className="text-xs text-muted-foreground">Records cash already received from the borrower. The loan's payment order decides where it goes; review that before recording.</p>
        <fieldset disabled={busy || previewing} className="grid items-end gap-2 sm:grid-cols-5">
          <label className={labelClass}>Amount received<Input name="amount" type="number" min="0" step="any" required /></label>
          <label className={labelClass}>Date received<Input name="date" type="date" defaultValue={todayIso()} required /></label>
          <label className={labelClass}>Bank reference<Input name="reference" /></label>
          <Button type="submit" size="sm" variant="outline" busy={previewing} busyLabel="Calculating…">Review allocation</Button>
        </fieldset>
      </form>
      {error ? <StatusBanner tone="danger" role="alert" title="The allocation could not be calculated" detail={`${error} Nothing was recorded.`} /> : null}
      {reviewed ? (
        <section aria-label="Payment allocation" className="grid gap-2 rounded-md border border-border/60 p-3 text-xs">
          <h4 className="text-sm font-semibold text-foreground">Where {loanMoney(reviewed.preview.amount, currency)} would go</h4>
          {reviewed.preview.warnings.map((warning) => <p key={warning.code} role="note" className="text-warning">{warning.message}</p>)}
          <dl className="grid gap-x-6 gap-y-1 sm:grid-cols-2">
            {resolutionLines(reviewed.preview.resolution).map((line) => (
              <div key={line.id} className="flex justify-between gap-3"><dt className="text-muted-foreground">{line.label}</dt><dd className="font-mono tabular-nums text-foreground">{loanMoney(line.amount, currency)}</dd></div>
            ))}
          </dl>
          {reviewed.preview.resolution.excessRuleNote ? <p className="text-muted-foreground">{reviewed.preview.resolution.excessRuleNote}</p> : null}
          {reviewed.preview.resolution.prepaymentPenaltyCharged > 0 ? <p className="text-warning">A prepayment penalty of {loanMoney(reviewed.preview.resolution.prepaymentPenaltyCharged, currency)} would be added to the loan.</p> : null}
          <h4 className="font-semibold text-foreground">Balances after</h4>
          <dl className="grid gap-1">
            {changedBalances(reviewed.preview.balancesBefore, reviewed.preview.balancesAfter).map((balance) => (
              <div key={balance.id} className="flex justify-between gap-3"><dt className="text-muted-foreground">{balance.label}</dt><dd className="font-mono tabular-nums text-foreground">{loanMoney(balance.before, currency)} → {loanMoney(balance.after, currency)}</dd></div>
            ))}
          </dl>
          <Button type="button" size="sm" className="justify-self-start" busy={busy} busyLabel="Recording…"
            onClick={() => void onRecord(reviewed.request, reviewed.preview, (preview) => setReviewed({ request: reviewed.request, preview }))}>
            Record payment
          </Button>
        </section>
      ) : null}
    </div>
  );
}
