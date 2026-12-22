/**
 * Sets up a direct-lending facility from Portfolio → Loan book. The facility is created as a draft;
 * activating it and booking the first drawdown happen in its servicing record. The server owns every
 * term rule, so a refused facility keeps the entered values and shows the server's reason.
 */
import { useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { useCommandIdentity } from "@/hooks/use-command-identity";
import { isApiError } from "@/lib/api-errors";
import { createLoan, getLoan } from "@/lib/api/loan-servicing.api";
import { loanCurrencyLabel } from "@/screens/loan-book-screen.view-model";
import { todayIso } from "@/screens/loan-servicing.view-model";
import type { CreateLoanRequest, LoanContractDetail } from "@/types/loan-servicing.types";

const labelClass = "grid gap-1 text-xs font-medium text-muted-foreground";

/** 8.25 → 0.0825 without binary residue. Blank stays absent rather than becoming a zero rate. */
export function percentToFraction(value: string): number | null {
  return value.trim() === "" ? null : Math.round(Number(value) * 1e8) / 1e10;
}

const text = (data: FormData, name: string) => String(data.get(name) ?? "").trim();

export function buildCreateRequest(data: FormData, ids: { loanId: string; borrowerId: string }, floating: boolean, prepaymentAllowed: boolean): CreateLoanRequest {
  const originationDate = text(data, "origination");
  const securityId = text(data, "securityId");
  return {
    loanId: ids.loanId,
    facilityName: text(data, "facility"),
    borrower: { borrowerId: ids.borrowerId, borrowerName: text(data, "borrower"), legalEntityId: null },
    effectiveDate: originationDate,
    terms: {
      originationDate,
      maturityDate: text(data, "maturity"),
      commitmentAmount: Number(text(data, "commitment")),
      baseCurrency: Number(text(data, "currency")),
      rateTypeKind: floating ? 1 : 0,
      fixedAnnualRate: floating ? null : percentToFraction(text(data, "fixedRate")),
      interestIndexName: floating ? text(data, "index").toUpperCase() : null,
      spreadBps: floating ? Number(text(data, "spread") || 0) : null,
      dayCountBasis: Number(text(data, "dayCount")),
      paymentFrequency: Number(text(data, "frequency")),
      amortizationType: Number(text(data, "amortization")),
      commitmentFeeRate: percentToFraction(text(data, "commitmentFee")),
      prepaymentAllowed,
      securityMasterReference: securityId ? {
        securityId,
        symbol: text(data, "symbol"),
        provenance: "Workstation facility setup",
        approvalReference: text(data, "approval"),
        ledgerMappingReference: text(data, "mapping")
      } : null
    }
  };
}

/** Whether a facility read back is the one now entered, so an edited retry is never reported as saved. */
export function matchesRequest(recorded: LoanContractDetail, request: CreateLoanRequest): boolean {
  const terms = recorded.currentTerms;
  const same = (left: unknown, right: unknown) => (left ?? null) === (right ?? null);
  return recorded.facilityName === request.facilityName
    && recorded.borrower.borrowerName === request.borrower.borrowerName
    && recorded.effectiveDate === request.effectiveDate
    && loanCurrencyLabel(terms.baseCurrency) === loanCurrencyLabel(request.terms.baseCurrency)
    && (["originationDate", "maturityDate", "commitmentAmount", "fixedAnnualRate", "interestIndexName", "spreadBps", "commitmentFeeRate", "prepaymentAllowed"] as const)
      .every((key) => same(terms[key], request.terms[key]))
    // Named-enum hosts send text here; a number that differs is a real difference.
    && (["rateTypeKind", "dayCountBasis", "paymentFrequency", "amortizationType"] as const)
      .every((key) => typeof terms[key] !== "number" || terms[key] === request.terms[key]);
}

export function LoanFacilitySetup({ onCreated }: { onCreated: (loan: LoanContractDetail) => void }) {
  const [ids] = useState(() => ({ loanId: crypto.randomUUID(), borrowerId: crypto.randomUUID() }));
  const [floating, setFloating] = useState(false);
  const [prepaymentAllowed, setPrepaymentAllowed] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  /** Found under this form's id after a failure, but with other terms than the ones now entered. */
  const [recordedLoan, setRecordedLoan] = useState<LoanContractDetail | null>(null);
  const { identify, settle, fail } = useCommandIdentity();

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const request = buildCreateRequest(new FormData(event.currentTarget), ids, floating, prepaymentAllowed);
    setBusy(true);
    setError(null);
    try {
      const created = await createLoan(request, identify("create", request));
      settle();
      onCreated(created);
    } catch (reason) {
      const uncertain = fail(isApiError(reason) && reason.status < 500);
      const text = reason instanceof Error ? reason.message : "Request failed.";
      // The facility id is chosen here, so a create whose response was lost can be found by reading it.
      const recorded = await getLoan(ids.loanId).catch(() => null);
      if (recorded && matchesRequest(recorded, request)) onCreated(recorded);
      else if (recorded) {
        setRecordedLoan(recorded);
        setError("An earlier attempt already created this facility with different details. The values now in this form were not saved.");
      } else setError(uncertain ? `${text} The outcome is unknown. Submit the same values again to finish it.` : `${text} The facility was not created.`);
    } finally {
      setBusy(false);
    }
  }

  return (
    <form aria-label="Set up a facility" className="grid gap-3 rounded-md border border-border/60 p-3" onSubmit={(event) => void submit(event)}>
      <div>
        <h3 className="text-sm font-semibold text-foreground">Set up a facility</h3>
        <p className="text-xs text-muted-foreground">Creates a draft. Interest and drawdowns start only after you activate it.</p>
      </div>
      <fieldset disabled={busy} className="grid gap-2 sm:grid-cols-3 lg:grid-cols-4">
        <label className={labelClass}>Facility name<Input name="facility" required /></label>
        <label className={labelClass}>Borrower<Input name="borrower" required /></label>
        <label className={labelClass}>Commitment<Input name="commitment" type="number" min="0" step="any" required /></label>
        <label className={labelClass}>Currency
          <Select name="currency" defaultValue="0"><option value="0">USD</option><option value="1">EUR</option><option value="2">GBP</option><option value="3">JPY</option></Select>
        </label>
        <label className={labelClass}>Origination date<Input name="origination" type="date" defaultValue={todayIso()} required /></label>
        <label className={labelClass}>Maturity date<Input name="maturity" type="date" required /></label>
        <label className={labelClass}>Rate type
          <Select value={floating ? "1" : "0"} onChange={(event) => setFloating(event.target.value === "1")}><option value="0">Fixed</option><option value="1">Floating</option></Select>
        </label>
        {floating ? (
          <>
            <label className={labelClass}>Interest index<Input name="index" defaultValue="SOFR" required /></label>
            <label className={labelClass}>Spread (basis points)<Input name="spread" type="number" step="any" defaultValue="0" required /></label>
          </>
        ) : <label className={labelClass}>Fixed annual rate (%)<Input name="fixedRate" type="number" step="any" required /></label>}
        <label className={labelClass}>Unused commitment fee (% a year)<Input name="commitmentFee" type="number" min="0" step="any" /></label>
        <label className={labelClass}>Day count
          <Select name="dayCount" defaultValue="0"><option value="0">Actual/360</option><option value="1">Actual/365 fixed</option><option value="2">30/360</option><option value="3">Actual/Actual ISDA</option></Select>
        </label>
        <label className={labelClass}>Payment frequency
          <Select name="frequency" defaultValue="1"><option value="0">Monthly</option><option value="1">Quarterly</option><option value="2">Semi-annual</option><option value="3">Annual</option><option value="4">At maturity</option></Select>
        </label>
        <label className={labelClass}>Repayment
          <Select name="amortization" defaultValue="0"><option value="0">Bullet</option><option value="1">Interest only</option><option value="2">Straight line</option></Select>
        </label>
      </fieldset>
      <Checkbox checked={prepaymentAllowed} disabled={busy} onCheckedChange={setPrepaymentAllowed} label="The borrower may prepay principal" />
      <details className="text-xs text-muted-foreground">
        <summary>Security Master reference (some hosts require one)</summary>
        <fieldset disabled={busy} className="mt-2 grid gap-2 sm:grid-cols-4">
          <label className={labelClass}>Security ID<Input name="securityId" pattern="[0-9a-fA-F-]{36}" title="The security's 36-character identifier" /></label>
          <label className={labelClass}>Symbol<Input name="symbol" /></label>
          <label className={labelClass}>Approval reference<Input name="approval" /></label>
          <label className={labelClass}>Ledger mapping reference<Input name="mapping" /></label>
        </fieldset>
      </details>
      {error ? <StatusBanner tone="danger" role="alert" title="The facility could not be set up" detail={error} /> : null}
      {recordedLoan ? <Button type="button" size="sm" variant="outline" className="justify-self-start" onClick={() => onCreated(recordedLoan)}>Open the facility already created</Button> : null}
      <Button type="submit" size="sm" className="justify-self-start" busy={busy} busyLabel="Creating…">Create draft facility</Button>
    </form>
  );
}
